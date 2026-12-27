using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace PrimeWatcher;

internal sealed record BatteryStatistics(double? DrainPerHour, TimeSpan? SinceCharge,
    DateTimeOffset? LastFull, int Sessions, TimeSpan? AverageCharge)
{
    internal static BatteryStatistics Calculate(IEnumerable<BatteryTimelinePoint> points)
    {
        BatteryTimelinePoint? previous = null;
        DateTimeOffset? started = null, lastFull = null;
        TimeSpan? sinceCharge = null;
        int sessions = 0, finished = 0, consumed = 0, drops = 0;
        TimeSpan charging = default, monitored = default;
        foreach (var point in points)
        {
            if (!point.HasLevel)
            {
                started = null;
                previous = null;
                continue;
            }

            bool continuous = previous is not null && point.At > previous.At
                && point.At - previous.At <= BatteryTimeline.MaxGap;
            if (!continuous)
                started = null;
            if (point.Charging)
            {
                if (!continuous || !previous!.Charging)
                {
                    sessions++;
                    // Both boundaries must be observed to count towards the average.
                    started = continuous ? point.At : null;
                }
                sinceCharge = null;
            }
            else if (continuous && previous!.Charging)
            {
                if (started is { } start)
                {
                    charging += point.At - start;
                    finished++;
                }
                started = null;
                sinceCharge = TimeSpan.Zero;
            }
            else if (continuous && !previous!.Charging)
            {
                var elapsed = point.At - previous.At;
                if (point.Percent is int after && previous.Percent is int before)
                {
                    if (after > before)
                        sinceCharge = null;
                    if (!point.IsTenPercentRange && !previous.IsTenPercentRange && before - after is >= 0 and <= 10)
                    {
                        monitored += elapsed;
                        consumed += before - after;
                        if (before != after)
                            drops++;
                    }
                }
                if (sinceCharge.HasValue)
                    sinceCharge += elapsed;
            }
            if (point.Percent == 100 && (!continuous || previous!.Percent != 100))
            {
                lastFull = point.At;
                if (!point.Charging)
                    sinceCharge = TimeSpan.Zero;
            }
            previous = point;
        }
        double? rate = monitored.TotalMinutes >= 30 && drops >= 2 && consumed >= 3
            ? consumed / monitored.TotalHours : null;
        return new(rate, sinceCharge, lastFull, sessions, finished == 0 ? null : charging / finished);
    }

    private static string Hours(TimeSpan time) => $"{(int)time.TotalHours} ч {time.Minutes:00} мин";

    public IEnumerable<string> Lines()
    {
        if (DrainPerHour is double rate)
        {
            yield return $"Средний расход · {rate:0.##}%/ч";
            yield return $"От 100 до 0% при таком расходе · ≈ {BatteryForecast.Duration(TimeSpan.FromHours(100 / rate))}";
        }
        if (SinceCharge is { } elapsed && elapsed > TimeSpan.Zero)
            yield return $"Под наблюдением после зарядки · {Hours(elapsed)}";
        if (LastFull is { } at)
            yield return $"Полный заряд зафиксирован · {at.ToLocalTime():dd.MM HH:mm}";
        if (Sessions > 0)
            yield return $"Периодов зарядки · {Sessions}";
        if (AverageCharge is { } average)
            yield return $"Средняя длительность зарядки · {Hours(average)}";
    }

    internal static void Export(TextWriter writer, string name, IEnumerable<BatteryTimelineSeries> series,
        DateTimeOffset from, DateTimeOffset to)
    {
        writer.WriteLine("Устройство;Батарея;Номер;Время;Минимум (%);Максимум (%);Уровень;Заряжается");
        foreach (var part in series)
        foreach (var point in part.Points.Where(p => p.At >= from && p.At <= to))
        {
            var reading = new BatteryReading("", point.Percent, point.Level, IsTenPercentRange: point.IsTenPercentRange);
            string level = point.Level.HasValue ? reading.Text : "";
            string charging = !point.HasLevel ? "" : point.Charging ? "Да" : "Нет";
            writer.WriteLine($"{Cell(name)};{Cell(part.Label)};{part.Ordinal};{point.At.ToLocalTime().ToString("O", CultureInfo.InvariantCulture)};" +
                $"{reading.Minimum};{reading.Maximum};{level};{charging}");
        }

        static string Cell(string value)
        {
            if (value.TrimStart().FirstOrDefault() is '=' or '+' or '-' or '@')
                value = "'" + value;
            return "\"" + value.Replace("\"", "\"\"") + "\"";
        }
    }
}
