using System;
using System.Collections.Generic;
using System.Linq;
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
    internal static readonly TimeSpan Retention = TimeSpan.FromDays(90);
    internal static readonly TimeSpan ForecastWindow = TimeSpan.FromDays(7);
    internal static readonly TimeSpan MaxGap = TimeSpan.FromMinutes(10);
    internal static readonly TimeSpan SampleInterval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ChangeInterval = TimeSpan.FromMinutes(1);
    private const int MaxPoints = 130_000;

    private readonly BatteryFiles<BatteryTimelineSeries> files;
    public bool WriteFailed => files.WriteFailed;
    private readonly Dictionary<(string Id, string Label, int Ordinal), Track> tracks = [];
    private bool dirty;
    private DateTimeOffset retryAfter;
    public IReadOnlyList<BatteryTimelineSeries> Snapshot { get; private set; } = [];

    public BatteryTimeline(string path, DateTimeOffset now)
    {
        files = new(path);
        files.Read(series => Merge(series, now));
        RefreshSnapshot();
    }

    private void Merge(BatteryTimelineSeries[] saved, DateTimeOffset now)
    {
        foreach (var series in saved)
        {
            if (series is null || string.IsNullOrWhiteSpace(series.DeviceId) || string.IsNullOrWhiteSpace(series.DeviceName)
                || !DeviceSample.IsStableId(series.DeviceId)
                || series.Label is null || series.Ordinal < 1 || series.Points is null)
            {
                dirty = true;
                continue;
            }

            var key = Key(series.DeviceId, series.Label, series.Ordinal);
            tracks.TryGetValue(key, out var current);
            var points = (current?.Points ?? []).Concat(series.Points)
                .Where(point => point is not null && point.At >= now - Retention
                    && point.At <= now && (point.Percent is null or (>= 0 and <= 100))
                    && (!point.IsTenPercentRange || point.Percent % 10 == 5)
                    && (point.Level is null || Enum.IsDefined(point.Level.Value))
                    && !(point.Percent.HasValue && point.Level.HasValue))
                .OrderBy(point => point.At).DistinctBy(point => point.At).TakeLast(MaxPoints).ToArray();
            dirty |= current is not null || points.Length != series.Points.Length;
            if (points.Any(point => point.HasLevel))
                tracks[key] = new Track((current?.Series ?? series) with { Points = points })
                    { Deferred = current?.Deferred };
            else
                dirty = true;
        }
    }

    public void Record(IEnumerable<DeviceSample> samples, DateTimeOffset now)
    {
        bool changed = false;
        var available = new HashSet<(string Id, string Label, int Ordinal)>();
        foreach (var sample in samples.Where(sample => sample.HasStableIdentity && sample.Kind != DeviceKind.Other))
        {
            foreach (var reading in BatteryReading.Number(sample.Readings))
            {
                var key = Key(sample.Id, reading.Label, reading.Ordinal);
                DateTimeOffset at = reading.ObservedAt ?? now;
                if (!reading.HasLevel || !reading.IsFresh(now))
                    continue;

                available.Add(key);
                if (reading.Checking)
                    continue;
                var point = new BatteryTimelinePoint(at, reading.Percent,
                    reading.Percent.HasValue ? null : reading.Level, reading.Charging == ChargingState.Charging,
                    reading.IsTenPercentRange);
                if (!tracks.TryGetValue(key, out var track))
                {
                    tracks[key] = new Track(new BatteryTimelineSeries(sample.Id, sample.Name, reading.Label, reading.Ordinal, [point]));
                    changed = true;
                    continue;
                }
                changed |= track.Add(point, sample.Name);
            }
        }

        var expired = new List<(string Id, string Label, int Ordinal)>();
        DateTimeOffset cutoff = now - Retention;
        foreach (var (key, track) in tracks)
        {
            var last = track.Points[^1];
            if (!available.Contains(key) && last.HasLevel && last.At < now)
            {
                track.Disconnect(now);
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
        // Do not infer a disconnection for a track we couldn't see during this scan.
        if (!files.Ready)
        {
            files.Read(series => { Merge(series, now); changed = true; });
        }
        if (changed)
        {
            RefreshSnapshot();
            dirty = true;
        }
        Save(now);
    }

    private void RefreshSnapshot() =>
        Snapshot = tracks.Values.Select(track => track.Snapshot()).ToArray();

    private void Save(DateTimeOffset now)
    {
        if ((!dirty && !files.NeedsCommit) || now < retryAfter)
            return;

        if (files.Save(Snapshot.ToArray()))
            dirty = false;
        else
            retryAfter = now.AddMinutes(1);
    }

    private static (string Id, string Label, int Ordinal) Key(string id, string label, int ordinal) =>
        (id.ToUpperInvariant(), label, ordinal);

    private sealed class Track(BatteryTimelineSeries series)
    {
        public BatteryTimelineSeries Series { get; private set; } = series;
        public List<BatteryTimelinePoint> Points { get; } = [.. series.Points];

        public BatteryTimelinePoint? Deferred { get; set; }

        public BatteryTimelineSeries Snapshot()
        {
            // Tracks only append and trim the oldest points. A trim can leave the count unchanged.
            if (Series.Points.Length != Points.Count || !ReferenceEquals(Series.Points[0], Points[0])
                || !ReferenceEquals(Series.Points[^1], Points[^1]))
                Series = Series with { Points = Points.ToArray() };
            return Series;
        }

        public void Disconnect(DateTimeOffset now)
        {
            if (Deferred is { } point && point.At > Points[^1].At && point.At < now)
                Points.Add(point);
            Deferred = null;
            Points.Add(new BatteryTimelinePoint(now));
        }

        public bool Add(BatteryTimelinePoint point, string name)
        {
            bool renamed = Series.DeviceName != name;
            if (renamed)
                Series = Series with { DeviceName = name };

            var last = Points[^1];
            bool same = point.Percent == last.Percent && point.Level == last.Level && point.Charging == last.Charging;
            TimeSpan interval = !last.HasLevel || point.Charging != last.Charging || point.IsTenPercentRange != last.IsTenPercentRange
                ? TimeSpan.Zero : same ? SampleInterval : ChangeInterval;
            if (point.At <= last.At || point.At <= Deferred?.At)
                return renamed;
            if (point.At - last.At < interval)
            {
                if (same)
                    Deferred = null;
                else if (Deferred is null || point.Percent != Deferred.Percent || point.Level != Deferred.Level)
                    Deferred = point;
                return renamed;
            }

            Deferred = null;
            Points.Add(point);
            return true;
        }
    }
}
