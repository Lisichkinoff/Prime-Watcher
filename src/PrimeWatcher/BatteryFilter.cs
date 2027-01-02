using System;
using System.Collections.Generic;
using System.Linq;

namespace PrimeWatcher;

// Each battery gets its own confirmation window. A cached BLE notification is only one observation.
internal sealed class BatteryFilter
{
    private sealed record Candidate(int Percent, DateTimeOffset First, DateTimeOffset Last, int Count, string? Source);
    private readonly Dictionary<(string Id, string Label, int Index), Candidate> pending = [];

    public BatteryFilter Copy()
    {
        var copy = new BatteryFilter();
        foreach (var (key, value) in pending)
            copy.pending.Add(key, value);
        return copy;
    }

    public DeviceSample Apply(DeviceSample sample, DeviceState? previous, DateTimeOffset now, bool mouseStill)
    {
        if (!sample.HasStableIdentity || previous is null || sample.Readings.Count == 0)
            return sample;

        var readings = sample.Readings.ToArray();
        for (int i = 0; i < readings.Length; i++)
        {
            var value = readings[i];
            var key = (sample.Id.ToUpperInvariant(), value.Label, value.Ordinal);
            var saved = previous.LastReadings.FirstOrDefault(r => r.Label == value.Label && r.Ordinal == value.Ordinal);
            var at = value.ObservedAt ?? now;
            bool logitechMouse = sample.Kind == DeviceKind.Mouse && (sample.LogitechSlot is not null
                || sample.BatterySource?.StartsWith("Logitech HID++", StringComparison.Ordinal) == true
                || sample.Transport == "Logitech LIGHTSPEED");
            bool lowJump = logitechMouse && saved?.Percent is int baseline
                && value.Percent is <= 20 && value.Percent < baseline - 5;
            // A level-only reply is not a new percentage. Keep the recent precise
            // value with its original timestamp until the percentage source returns.
            if (logitechMouse && saved is { Percent: not null } && saved.IsFresh(now) && value.Level.HasValue)
            {
                pending.Remove(key);
                return sample with { Readings = [], BatterySource = null };
            }
            // Repeated low replies while idle are not independent confirmations. Leave
            // a gap in history and show the last measurement with its original time.
            if (mouseStill && sample is { Kind: DeviceKind.Mouse, Wireless: true, Readings.Count: 1 }
                && saved is { Percent: int known, ObservedAt: DateTimeOffset observed }
                && (previous.Connected || now - observed <= BatteryTimeline.MaxGap || lowJump)
                && value.Charging == ChargingState.Unknown
                && (value.Percent < known - 5 || known > 20 && value.Level is BatteryLevel.Low or BatteryLevel.Empty))
            {
                // Logitech receivers can repeat a cached low throughout sleep.
                // Only fresh active scans may count towards confirming that drop.
                if (logitechMouse)
                {
                    if (pending.TryGetValue(key, out var active) && active.Percent != value.Percent)
                        pending.Remove(key);
                }
                else if (value.Percent is int idleLevel && at > observed && at <= now)
                    pending[key] = new(idleLevel, at, at, 1, value.Source);
                else
                    pending.Remove(key);
                return sample with { Readings = [], BatterySource = null };
            }
            if (saved is not { Percent: int before, ObservedAt: DateTimeOffset last }
                || value.Percent is not int level || (!lowJump && at - last > BatteryTimeline.MaxGap) || last > now)
            {
                pending.Remove(key);
                continue;
            }

            int change = level - before;
            bool rising = change > 0 && value.Charging == ChargingState.Unknown;
            bool suspect = Math.Abs(change) > 5 || rising;
            // A HID range and a precise value inside it describe the same charge.
            if (value.Minimum <= saved.Maximum && saved.Minimum <= value.Maximum)
                suspect = false;
            if (at >= last && at <= now && !suspect)
            {
                if (pending.TryGetValue(key, out var dispute) && at <= dispute.Last)
                {
                    readings[i] = saved with { Checking = true };
                    continue;
                }
                pending.Remove(key);
                continue;
            }

            if (at > last && at <= now)
            {
                if (!pending.TryGetValue(key, out var candidate) || candidate.Source != value.Source
                    || candidate.First <= last
                    || Math.Abs(candidate.Percent - level) > 1 || at - candidate.Last > TimeSpan.FromMinutes(3))
                    pending[key] = new(level, at, at, 1, value.Source);
                else if (at > candidate.Last)
                {
                    candidate = candidate with { Last = at, Count = candidate.Count + 1 };
                    pending[key] = candidate;
                    bool extended = rising || lowJump;
                    if (candidate.Count >= (extended ? 3 : 2)
                        && at - candidate.First >= TimeSpan.FromSeconds(extended ? 25 : 10))
                    {
                        pending.Remove(key);
                        continue;
                    }
                }
            }
            // Preserve the timestamp so a rejected jump can't extend the discharge history.
            readings[i] = saved with { Checking = true };
        }
        var sources = readings.Where(r => r.HasLevel || r.Charging != ChargingState.Unknown)
            .Select(r => r.Source).Distinct().ToArray();
        return sample with { Readings = readings, BatterySource = sources.Length == 1 ? sources[0] : null };
    }
}
