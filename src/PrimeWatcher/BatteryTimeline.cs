using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PrimeWatcher;

internal sealed record BatteryTimelinePoint(DateTimeOffset At, int? Percent = null, BatteryLevel? Level = null,
    bool Charging = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool IsTenPercentRange = false)
{
    public bool HasLevel => Percent.HasValue || Level.HasValue;
}

internal sealed record BatteryTimelineSeries(string DeviceId, string DeviceName, string Label, int Ordinal,
    BatteryTimelinePoint[] Points);

internal sealed class BatteryTimeline
{
    private static readonly JsonSerializerOptions JsonOptions = new() { IgnoreReadOnlyProperties = true };
    internal static readonly TimeSpan Retention = TimeSpan.FromDays(90);
    internal static readonly TimeSpan ForecastWindow = TimeSpan.FromDays(7);
    internal static readonly TimeSpan MaxGap = TimeSpan.FromMinutes(10);
    internal static readonly TimeSpan SampleInterval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ChangeInterval = TimeSpan.FromMinutes(1);
    private const int MaxPoints = 130_000;

    private readonly string path;
    private readonly Dictionary<(string Id, string Label, int Ordinal), Track> tracks = [];
    private bool dirty;
    private DateTimeOffset retryAfter;
    public IReadOnlyList<BatteryTimelineSeries> Snapshot { get; private set; } = [];

    public BatteryTimeline(string path, DateTimeOffset now)
    {
        this.path = path;
        try
        {
            if (!File.Exists(path))
                return;

            using var input = File.OpenRead(path);
            var saved = JsonSerializer.Deserialize<BatteryTimelineSeries[]>(input, JsonOptions) ?? [];
            foreach (var series in saved)
            {
                if (series is null || string.IsNullOrWhiteSpace(series.DeviceId) || string.IsNullOrWhiteSpace(series.DeviceName)
                    || !DeviceSample.IsStableId(series.DeviceId)
                    || series.Label is null || series.Ordinal < 1 || series.Points is null)
                {
                    dirty = true;
                    continue;
                }

                var points = series.Points.Where(point => point is not null && point.At >= now - Retention
                        && point.At <= now && (point.Percent is null or (>= 0 and <= 100))
                        && (!point.IsTenPercentRange || point.Percent % 10 == 5)
                        && (point.Level is null || Enum.IsDefined(point.Level.Value))
                        && !(point.Percent.HasValue && point.Level.HasValue))
                    .OrderBy(point => point.At).DistinctBy(point => point.At).TakeLast(MaxPoints).ToArray();
                dirty |= points.Length != series.Points.Length;
                if (points.Any(point => point.HasLevel))
                    tracks[Key(series.DeviceId, series.Label, series.Ordinal)] = new Track(series with { Points = points });
                else
                    dirty = true;
            }
            RefreshSnapshot();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            AppLog.Write("Чтение истории заряда", ex);
        }
    }

    public void Record(IEnumerable<DeviceSample> samples, DateTimeOffset now)
    {
        bool changed = false;
        var available = new HashSet<(string Id, string Label, int Ordinal)>();
        foreach (var sample in samples.Where(sample => sample.HasStableIdentity && sample.Kind != DeviceKind.Other))
        {
            foreach (var group in sample.Readings.GroupBy(reading => reading.Label))
            {
                int ordinal = 0;
                foreach (var reading in group)
                {
                    var key = Key(sample.Id, group.Key, ++ordinal);
                    DateTimeOffset at = reading.ObservedAt ?? now;
                    if (!reading.HasLevel || at < now - MaxGap || at > now)
                        continue;

                    available.Add(key);
                    var point = new BatteryTimelinePoint(at, reading.Percent,
                        reading.Percent.HasValue ? null : reading.Level, reading.Charging == ChargingState.Charging,
                        reading.IsTenPercentRange);
                    if (!tracks.TryGetValue(key, out var track))
                    {
                        tracks[key] = new Track(new BatteryTimelineSeries(sample.Id, sample.Name, group.Key, ordinal, [point]));
                        changed = true;
                        continue;
                    }
                    changed |= track.Add(point, sample.Name);
                }
            }
        }

        var expired = new List<(string Id, string Label, int Ordinal)>();
        DateTimeOffset cutoff = now - Retention;
        foreach (var (key, track) in tracks)
        {
            var last = track.Points[^1];
            if (!available.Contains(key) && last.HasLevel && last.At < now)
            {
                track.Points.Add(new BatteryTimelinePoint(now));
                changed = true;
            }
            if (track.Points[0].At < cutoff)
                changed |= track.Points.RemoveAll(point => point.At < cutoff) > 0;
            if (track.Points.Count > MaxPoints)
            {
                track.Points.RemoveRange(0, track.Points.Count - MaxPoints);
                changed = true;
            }
            if (track.Points.Count == 0 || track.Points.Count == 1 && !track.Points[0].HasLevel)
                expired.Add(key);
        }

        foreach (var key in expired)
            changed |= tracks.Remove(key);
        if (changed)
        {
            RefreshSnapshot();
            dirty = true;
        }
        Save(now);
    }

    private void RefreshSnapshot() =>
        Snapshot = tracks.Values.Select(track => track.Series with { Points = track.Points.ToArray() }).ToArray();

    private void Save(DateTimeOffset now)
    {
        if (!dirty || now < retryAfter)
            return;

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string temporary = path + ".tmp";
            using (var output = File.Create(temporary))
                JsonSerializer.Serialize(output, Snapshot, JsonOptions);
            File.Move(temporary, path, overwrite: true);
            dirty = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Write("Сохранение истории заряда", ex);
            retryAfter = now.AddMinutes(1);
        }
    }

    private static (string Id, string Label, int Ordinal) Key(string id, string label, int ordinal) =>
        (id.ToUpperInvariant(), label, ordinal);

    private sealed class Track(BatteryTimelineSeries series)
    {
        public BatteryTimelineSeries Series { get; private set; } = series;
        public List<BatteryTimelinePoint> Points { get; } = [.. series.Points];

        public bool Add(BatteryTimelinePoint point, string name)
        {
            bool renamed = Series.DeviceName != name;
            if (renamed)
                Series = Series with { DeviceName = name };

            var last = Points[^1];
            bool same = point.Percent == last.Percent && point.Level == last.Level && point.Charging == last.Charging;
            TimeSpan interval = !last.HasLevel || point.Charging != last.Charging || point.IsTenPercentRange != last.IsTenPercentRange
                ? TimeSpan.Zero : same ? SampleInterval : ChangeInterval;
            if (point.At <= last.At || point.At - last.At < interval)
                return renamed;

            Points.Add(point);
            return true;
        }
    }
}
