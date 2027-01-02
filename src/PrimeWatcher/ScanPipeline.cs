using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace PrimeWatcher;

// One inventory per monitor. Windows notifications and manual refresh bypass the
// safety interval, which also bounds recovery from a missed device notification.
internal sealed class DiscoveryCache<T> where T : class
{
    internal static readonly TimeSpan Interval = TimeSpan.FromMinutes(2);
    private T? current;
    private DateTimeOffset discovered;
    public int Discoveries { get; private set; }

    public async Task<T> GetAsync(Func<CancellationToken, Task<T>> discover, DateTimeOffset now,
        bool force, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!force && current is not null && now >= discovered && now - discovered < Interval)
            return current;

        var next = await discover(token);
        token.ThrowIfCancellationRequested();
        current = next;
        discovered = now;
        Discoveries++;
        return next;
    }
}

internal sealed class ReceiverSchedule
{
    private sealed record Sleep(int Misses, DateTimeOffset Retry, ReceiverBatteries.ProbeResult Result);
    private readonly ConcurrentDictionary<string, Sleep> sleeping = new(StringComparer.OrdinalIgnoreCase);
    public bool MouseWaiting => !sleeping.IsEmpty;
    public void Clear() => sleeping.Clear();

    public void Prune(IEnumerable<string> paths)
    {
        if (sleeping.IsEmpty) return;
        var active = paths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var path in sleeping.Keys)
            if (!active.Contains(path)) sleeping.TryRemove(path, out _);
    }

    public async Task<ReceiverBatteries.ProbeResult> ReadAsync(string path, bool mouseMoved,
        Func<Task<ReceiverBatteries.ProbeResult>> read, CancellationToken token, TimeProvider? clock = null)
    {
        clock ??= TimeProvider.System;
        token.ThrowIfCancellationRequested();
        if (sleeping.TryGetValue(path, out var previous) && clock.GetUtcNow() < previous.Retry && !mouseMoved)
            return previous.Result;

        var result = await read();
        token.ThrowIfCancellationRequested();
        // Only defer a silent mouse. Other receivers may wake without a Windows
        // notification or cursor movement, so keep their normal polling interval.
        if (result.Samples is [{ Kind: DeviceKind.Mouse, Receiver: ReceiverStatus.ReceiverOnly, HasBatteryReading: false,
                ProbeResult: "NoReading" or "NoResponse" or "Timeout" } sample])
        {
            int misses = Math.Min(4, (previous?.Misses ?? 0) + 1);
            var delay = TimeSpan.FromSeconds(15 << (misses - 1));
            var deferred = result with
            {
                Samples = [sample with { PollDeferred = true }],
                Probes = result.Probes.ToDictionary(p => p.Key, p => p.Value with { Result = "Deferred" },
                    StringComparer.OrdinalIgnoreCase)
            };
            sleeping[path] = new(misses, clock.GetUtcNow() + delay, deferred);
        }
        else
            sleeping.TryRemove(path, out _);
        return result;
    }
}

internal static class ScanPipeline
{
    // One consumer serializes completion callbacks. All started reads have to
    // finish or relinquish their handle before another scan may use the source.
    internal static async Task<DeviceSample[]> CollectAsync(IReadOnlyList<Task<DeviceSample[]>> sources,
        Action<DeviceSample[]>? progress, CancellationToken token)
    {
        var samples = new List<DeviceSample>();
        var all = Task.WhenAll(sources);
        try
        {
            await foreach (var task in Task.WhenEach(sources))
            {
                token.ThrowIfCancellationRequested();
                var batch = await task;
                var at = DateTimeOffset.UtcNow;
                for (int i = 0; i < batch.Length; ++i)
                {
                    var item = batch[i];
                    if (item.Readings.Any(r => !r.ObservedAt.HasValue))
                        batch[i] = item with { Readings = item.Readings.Select(r =>
                            r.ObservedAt.HasValue ? r : r with { ObservedAt = at }).ToArray() };
                }
                samples.AddRange(batch);
                if (!all.IsCompleted && batch.Any(item => item.Kind != DeviceKind.Other))
                    progress?.Invoke(batch);
            }
            token.ThrowIfCancellationRequested();
            return samples.ToArray();
        }
        finally
        {
            await all;
        }
    }
}
