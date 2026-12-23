using System;
using System.Collections.Generic;
using System.Linq;

namespace PrimeWatcher;

internal static class BatteryForecast
{
    public const string Learning = "Для прогноза нужна история разряда";

    internal static TimeSpan? Estimate(BatteryTimelineSeries series, BatteryReading current, DateTimeOffset now)
    {
        if (!Eligible(current, now) || series.Points.Length == 0
            || series.Points[^1] is not { Percent: not null, Charging: false, IsTenPercentRange: false } latest
            || now - latest.At > BatteryTimeline.MaxGap || latest.At > now)
            return null;

        // Count only monitored time. Stop a run at a gap, charge, increase or implausible jump.
        // A flat tail after the last drop must not make the prediction grow while the mouse sleeps.
        DateTimeOffset runStart = default;
        BatteryTimelinePoint? previous = null;
        double minutes = 0;
        int drops = 0, consumed = 0;
        foreach (var point in series.Points)
        {
            if (point.Percent is not int level || point.Charging || point.IsTenPercentRange
                || point.At < now - BatteryTimeline.Retention)
            {
                previous = null;
                continue;
            }
            if (previous?.Percent is not int before || point.At <= previous.At
                || point.At - previous.At > BatteryTimeline.MaxGap || level > before || before - level > 10)
                runStart = point.At;
            else if (before > level)
            {
                minutes += (point.At - runStart).TotalMinutes;
                consumed += before - level;
                drops++;
                runStart = point.At;
            }
            previous = point;
        }
        if (minutes < 30 || consumed < 3 || drops < 2)
            return null;
        return TimeSpan.FromMinutes(minutes * current.Percent!.Value / consumed);
    }

    private static bool Eligible(BatteryReading reading, DateTimeOffset now) =>
        reading is { Percent: > 0 and <= 100, IsTenPercentRange: false, Charging: ChargingState.Unknown }
        && (reading.ObservedAt is not DateTimeOffset at || at <= now && now - at <= BatteryTimeline.MaxGap);

    internal static string Duration(TimeSpan time)
    {
        if (time.TotalMinutes < 10)
            return "менее 10 мин";
        if (time.TotalHours >= 48)
            return $"{Math.Round(time.TotalDays)} дн.";
        if (time.TotalHours >= 6)
            return $"{Math.Round(time.TotalHours, MidpointRounding.AwayFromZero)} ч";
        int minutes = (int)Math.Round(time.TotalMinutes / 10) * 10;
        if (minutes < 60)
            return $"{minutes} мин";
        return minutes % 60 == 0 ? $"{minutes / 60} ч" : $"{minutes / 60} ч {minutes % 60} мин";
    }

    public static string? ForDevice(DeviceState state, IReadOnlyList<BatteryTimelineSeries> timeline, DateTimeOffset now)
    {
        if (!state.HasCurrentReading || !state.Device.HasStableIdentity)
            return null;
        var estimates = new List<string>();
        bool learning = false;
        foreach (var group in state.Device.Readings.GroupBy(reading => reading.Label))
        {
            int ordinal = 0;
            foreach (var reading in group)
            {
                ordinal++;
                if (!Eligible(reading, now))
                    continue;
                var series = timeline.FirstOrDefault(part => part.DeviceId.Equals(state.Device.Id, StringComparison.OrdinalIgnoreCase)
                    && part.Label == group.Key && part.Ordinal == ordinal);
                if (series is null || Estimate(series, reading, now) is not TimeSpan time)
                {
                    learning = true;
                    continue;
                }
                string label = group.Count() > 1 ? $"{group.Key} {ordinal}".Trim() : group.Key;
                estimates.Add(label.Length == 0 ? $"Осталось ≈ {Duration(time)}" : $"{label} ≈ {Duration(time)}");
            }
        }
        return estimates.Count > 0 ? string.Join(" · ", estimates)
            : learning ? Learning : null;
    }
}
