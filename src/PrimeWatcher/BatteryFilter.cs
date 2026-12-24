using System;
using System.Collections.Generic;
using System.Linq;

namespace PrimeWatcher;

// Each battery gets its own confirmation window. A cached BLE notification is only one observation.
internal sealed class BatteryFilter
{
    private sealed record Candidate(int Percent, DateTimeOffset First, DateTimeOffset Last, int Count, string? Source);
    private readonly Dictionary<(string Id, string Label, int Index), Candidate> pending = [];

    public DeviceSample Apply(DeviceSample sample, DeviceState? previous, DateTimeOffset now, bool mouseStill)
    {
        if (!sample.HasStableIdentity || previous is null || sample.Readings.Count == 0)
            return sample;

        var readings = sample.Readings.ToArray();
        var counts = new Dictionary<string, int>();
        for (int i = 0; i < readings.Length; i++)
        {
            var value = readings[i];
            int index = counts.GetValueOrDefault(value.Label);
            counts[value.Label] = index + 1;
            var key = (sample.Id.ToUpperInvariant(), value.Label, index);
            var saved = previous.LastReadings.Where(r => r.Label == value.Label).ElementAtOrDefault(index);
            var at = value.ObservedAt ?? now;
            // Repeated low replies while idle are not independent confirmations. Leave
            // a gap in history and show the last measurement with its original time.
            if (mouseStill && sample is { Kind: DeviceKind.Mouse, Wireless: true, Readings.Count: 1 }
                && saved is { Percent: int known, ObservedAt: DateTimeOffset observed }
                && (previous.Connected || now - observed <= BatteryTimeline.MaxGap)
                && value.Charging == ChargingState.Unknown
                && (value.Percent < known - 5 || known > 20 && value.Level is BatteryLevel.Low or BatteryLevel.Empty))
            {
                // Keep one candidate so a matching, fresh reply after movement can
                // confirm a real drop. Idle replies alone never confirm each other.
                if (value.Percent is int idleLevel && at > observed && at <= now)
                    pending[key] = new(idleLevel, at, at, 1, sample.BatterySource);
                else
                    pending.Remove(key);
                return sample with { Readings = [], BatterySource = null };
            }
            if (saved is not { Percent: int before, ObservedAt: DateTimeOffset last }
                || value.Percent is not int level || at - last > BatteryTimeline.MaxGap || last > now)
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
                pending.Remove(key);
                continue;
            }

            if (at > last && at <= now)
            {
                if (!pending.TryGetValue(key, out var candidate) || candidate.Source != sample.BatterySource
                    || candidate.First <= last
                    || Math.Abs(candidate.Percent - level) > 1 || at - candidate.Last > TimeSpan.FromMinutes(3))
                    pending[key] = new(level, at, at, 1, sample.BatterySource);
                else if (at > candidate.Last)
                {
                    candidate = candidate with { Last = at, Count = candidate.Count + 1 };
                    pending[key] = candidate;
                    if (candidate.Count >= (rising ? 3 : 2)
                        && at - candidate.First >= TimeSpan.FromSeconds(rising ? 25 : 10))
                    {
                        pending.Remove(key);
                        continue;
                    }
                }
            }
            // Preserve the timestamp so a rejected jump can't extend the discharge history.
            readings[i] = saved with { Charging = value.Charging == ChargingState.Charging
                ? ChargingState.Charging : ChargingState.Unknown };
        }
        return sample with { Readings = readings };
    }
}
