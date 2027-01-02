using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace PrimeWatcher;

internal sealed class BatteryHistoryStore(string path)
{
    private readonly BatteryFiles<Entry> files = new(path);
    private readonly Dictionary<string, Entry> latest = new(StringComparer.OrdinalIgnoreCase);
    private string? lastSaved;
    private DateTimeOffset? lastWrite;
    public bool WriteFailed => files.WriteFailed;
    internal int WriteCount { get; private set; }

    public DeviceState[] Load()
    {
        bool initial = latest.Count == 0;
        files.Read(Merge);
        if (initial && files.Ready && !files.NeedsCommit)
            lastSaved = JsonSerializer.Serialize(OrderedEntries(), JsonStorage.Options);
        return latest.Values.Select(entry => new DeviceState(new DeviceSample(entry.Id, entry.Name, entry.Kind,
            entry.Transport, [], entry.Wireless), false, entry.Readings, entry.ObservedAt)).ToArray();
    }

    private Entry[] OrderedEntries() => latest.Values.OrderBy(e => e.Id, StringComparer.OrdinalIgnoreCase).ToArray();

    public void RestoreIfNeeded(DeviceHistory history)
    {
        if (!files.Ready)
            history.Restore(Load());
    }

    private void Merge(IEnumerable<Entry> entries)
    {
        foreach (var entry in entries)
        {
            if (entry is null || string.IsNullOrWhiteSpace(entry.Id) || !DeviceSample.IsStableId(entry.Id)
                || string.IsNullOrWhiteSpace(entry.Name) || entry.Transport is null
                || !Enum.IsDefined(entry.Kind) || entry.Kind == DeviceKind.Other || entry.Readings is not { Length: > 0 }
                || !entry.Readings.All(reading => reading is not null && reading.Label is not null
                    && (!reading.IsTenPercentRange || reading.Percent % 10 == 5)
                    && ((reading.Percent is >= 0 and <= 100 && reading.Level is null)
                        || (reading.Percent is null && reading.Level is BatteryLevel level && Enum.IsDefined(level)))))
                continue;

            latest.TryGetValue(entry.Id, out var previous);
            var merged = BatteryReading.Merge(previous?.Readings ?? [],
                entry.Readings.Select(r => r with { ObservedAt = r.ObservedAt ?? entry.ObservedAt }));
            var newest = previous is not null && previous.ObservedAt > entry.ObservedAt ? previous : entry;
            latest[entry.Id] = newest with { Readings = merged, ObservedAt = merged.Max(r => r.ObservedAt!.Value) };
        }
    }

    public void Save(IReadOnlyList<DeviceState> states, DateTimeOffset? now = null)
    {
        files.Read(Merge);
        // Persist changes immediately. Limit timestamp-only rewrites of the latest
        // readings to once per minute without throttling the in-memory timeline.
        if (now is { } time && lastWrite is { } saved && time >= saved && time - saved < TimeSpan.FromMinutes(1)
            && files.Ready && !files.NeedsCommit && !files.WriteFailed && states.All(Unchanged))
            return;
        Merge(states.Where(state => state.Device.HasStableIdentity && state.Device.Kind != DeviceKind.Other
                && state.ObservedAt.HasValue)
            .Select(state => new Entry(state.Device.Id, state.Device.Name, state.Device.Kind, state.Device.Transport,
                state.Device.Wireless, state.LastReadings.ToArray(), state.ObservedAt!.Value)));
        var entries = OrderedEntries();
        string json = JsonSerializer.Serialize(entries, JsonStorage.Options);
        if (!files.NeedsCommit && (json == lastSaved || lastSaved is null && entries.Length == 0))
            return;

        if (files.Save(entries))
        {
            lastSaved = json;
            WriteCount++;
            lastWrite = now;
        }
    }

    private bool Unchanged(DeviceState state)
    {
        var sample = state.Device;
        if (!sample.HasStableIdentity || sample.Kind == DeviceKind.Other || !state.ObservedAt.HasValue)
            return true;
        if (!latest.TryGetValue(sample.Id, out var previous) || previous.Name != sample.Name
            || previous.Transport != sample.Transport || previous.Kind != sample.Kind || previous.Wireless != sample.Wireless
            || previous.Readings.Length != state.LastReadings.Count)
            return false;
        for (int i = 0; i < previous.Readings.Length; ++i)
        {
            var old = previous.Readings[i];
            var reading = state.LastReadings[i];
            if (old != reading && old != reading with { ObservedAt = old.ObservedAt })
                return false;
        }
        return true;
    }

    private sealed record Entry(string Id, string Name, DeviceKind Kind, string Transport, bool Wireless,
        BatteryReading[] Readings, DateTimeOffset ObservedAt);
}
