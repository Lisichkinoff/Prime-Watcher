using System;
using System.Collections.Generic;
using System.Linq;

namespace PrimeWatcher;

internal static class BatteryForecast
{
    public const string Learning = "Для прогноза нужна история разряда";

    internal static TimeSpan? Estimate(BatteryTimelineSeries series, BatteryReading current, DateTimeOffset now,
        bool mouse = false)
    {
        if (!Eligible(current, now) || series.Points.Length == 0
            || series.Points[^1] is not { Percent: not null, Charging: false, IsTenPercentRange: false } latest
            || now - latest.At > BatteryTimeline.MaxGap || latest.At > now
            || Math.Abs(latest.Percent.Value - current.Percent!.Value) > 5)
            return null;

        if (mouse)
            return MouseRuntime(series.Points, current.Percent.Value, now);

        // Count only monitored time. Stop a run at a gap, charge, increase or implausible jump.
        // A flat tail after the last drop must not make the prediction grow.
        DateTimeOffset runStart = default;
        BatteryTimelinePoint? previous = null;
        double minutes = 0;
        int drops = 0, consumed = 0;
        foreach (var point in series.Points)
        {
            if (point.Percent is not int level || point.Charging || point.IsTenPercentRange
                || point.At < now - BatteryTimeline.ForecastWindow || point.At > now)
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

    // Mice often report in 5% steps. Measure from one real drop to the next, excluding
    // the partial first step, the unfinished tail and time spent asleep.
    private static TimeSpan? MouseRuntime(BatteryTimelinePoint[] points, int remaining, DateTimeOffset now)
    {
        var steps = new List<(double MinutesPerPoint, int Drop)>();
        BatteryTimelinePoint? previous = null;
        bool anchored = false;
        DateTimeOffset? missingSince = null;
        double minutes = 0;
        foreach (var point in points)
        {
            if (point.At < now - BatteryTimeline.ForecastWindow || point.At > now)
                continue;
            if (!point.HasLevel && !point.Charging)
            {
                missingSince ??= point.At;
                continue;
            }
            if (point.Charging || point.IsTenPercentRange || point.Percent is not int level)
            {
                previous = null;
                continue;
            }
            if (previous?.Percent is int before && point.At > previous.At)
            {
                var elapsed = point.At - previous.At;
                bool gap = elapsed > BatteryTimeline.MaxGap
                    || missingSince.HasValue && point.At - missingSince.Value > TimeSpan.FromMinutes(2);
                int drop = before - level;
                if (!gap)
                    minutes += elapsed.TotalMinutes;
                // Unchanged readings are sampled only every five minutes. The first
                // missing marker ends that observed interval, even before a long sleep.
                else if (missingSince is { } end && end > previous.At && end - previous.At <= BatteryTimeline.SampleInterval)
                    minutes += (end - previous.At).TotalMinutes;
                if (drop != 0)
                {
                    // Same level after a pause preserves earlier measured minutes. A change
                    // during the pause has no known time and cannot anchor the next step.
                    bool valid = !gap && drop is >= 1 and <= 10;
                    if (valid && anchored && minutes >= 5)
                        steps.Add((minutes / drop, drop));
                    anchored = valid;
                    minutes = 0;
                }
            }
            else
            {
                anchored = false;
                minutes = 0;
            }
            previous = point;
            missingSince = null;
        }

        if (steps.Count < 3)
            return null;
        steps.Sort((a, b) => a.MinutesPerPoint.CompareTo(b.MinutesPerPoint));
        int mid = steps.Count / 2;
        double median = (steps[mid].MinutesPerPoint + steps[(steps.Count - 1) / 2].MinutesPerPoint) / 2;
        var consistent = steps.Where(step => step.MinutesPerPoint >= median / 2 && step.MinutesPerPoint <= median * 2).ToArray();
        if (consistent.Length < 3 || consistent.Length * 2 <= steps.Count
            || consistent.Sum(step => step.Drop * step.MinutesPerPoint) < 60)
            return null;
        return TimeSpan.FromMinutes(remaining * median);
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
                if (series is null || Estimate(series, reading, now, state.Device.Kind == DeviceKind.Mouse) is not TimeSpan time)
                {
                    learning = true;
                    continue;
                }
                string label = group.Count() > 1 ? $"{group.Key} {ordinal}".Trim() : group.Key;
                string duration = state.Device.Kind == DeviceKind.Mouse && time.TotalHours >= 6
                    ? $"≈ {Math.Round(time.TotalHours, MidpointRounding.AwayFromZero)} ч работы"
                    : $"≈ {Duration(time)}";
                estimates.Add(label.Length == 0 ? $"Осталось {duration}" : $"{label} {duration}");
            }
        }
        return estimates.Count > 0 ? string.Join(" · ", estimates)
            : learning ? Learning : null;
    }
}
