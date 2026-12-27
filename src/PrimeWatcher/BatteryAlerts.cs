using System;
using System.Collections.Generic;
using System.Linq;

namespace PrimeWatcher;

internal sealed record BatteryAlert(string Id, string Name, string Message, bool CanSnooze, bool Stable);

internal sealed class BatteryAlerts
{
    private sealed class State
    {
        public int? LastPercent;
        public bool Charging;
        public bool TargetSent;
        public bool TargetPending;
        public int? LowSent;
        public bool HourSent;
        public DateTimeOffset? SnoozeUntil;
    }

    private readonly Dictionary<(string Id, string Label, int Ordinal), State> states = [];

    public void Snooze(string id, DateTimeOffset now)
    {
        foreach (var (key, state) in states)
            if (string.Equals(key.Id, id, StringComparison.OrdinalIgnoreCase))
                state.SnoozeUntil = now.AddHours(1);
    }

    public void Reset() => states.Clear();

    // Return at most one notification per scan. Other devices are checked again on the next scan.
    public BatteryAlert? Check(IReadOnlyList<DeviceState> devices, AppSettings settings,
        IReadOnlyList<BatteryTimelineSeries> timeline, DateTimeOffset now, bool fullscreen)
    {
        if (!settings.NotificationsEnabled)
        {
            Reset();
            return null;
        }
        BatteryAlert? result = null;
        foreach (var key in states.Keys.Where(k => !DeviceSample.IsStableId(k.Id)
            && !devices.Any(d => d.HasCurrentReading && d.Device.Id.Equals(k.Id, StringComparison.OrdinalIgnoreCase))).ToArray())
            states.Remove(key);
        foreach (var device in devices)
        {
            var sample = device.Device;
            if (sample.Kind == DeviceKind.Other)
                continue;
            var options = settings.PerDevice.GetValueOrDefault(sample.Id)?.Alerts ?? new AlertOptions();
            if (!options.Enabled || !device.HasCurrentReading)
            {
                if (!options.Enabled || !sample.HasStableIdentity)
                    foreach (var key in states.Keys.Where(k => k.Id == sample.Id.ToUpperInvariant()).ToArray())
                        states.Remove(key);
                continue;
            }

            foreach (var group in sample.Readings.GroupBy(r => r.Label))
            {
                int ordinal = 0;
                foreach (var reading in group)
                {
                    var key = (sample.Id.ToUpperInvariant(), group.Key, ++ordinal);
                    if (reading.ObservedAt is { } at && (at > now || now - at > BatteryTimeline.MaxGap))
                        continue;
                    if (!states.TryGetValue(key, out var state))
                        states[key] = state = new();
                    bool charging = reading.Charging == ChargingState.Charging;
                    bool full = reading.Charging == ChargingState.Full || reading.Minimum == 100;
                    int? level = full ? 100 : reading.Minimum;
                    bool reached = level >= options.Target;
                    if (level <= options.Target - 3)
                        state.TargetSent = state.TargetPending = false;
                    if (reached && !state.TargetSent && (state.Charging || state.LastPercent < options.Target))
                        state.TargetPending = true;
                    if (!reached)
                        state.TargetPending = false;
                    state.Charging = charging;
                    state.LastPercent = level;

                    int threshold = settings.LowChargeFor(sample);
                    int? low = options.Steps && level is int p
                        ? p <= 5 ? 5 : p <= 10 ? 10 : p <= 20 ? 20 : null
                        : reading.IsLow(threshold) ? threshold : null;
                    if (charging || full || level > (options.Steps ? 20 : threshold) + 3
                        || reading.Level is BatteryLevel.Medium or BatteryLevel.Full)
                        state.LowSent = null;
                    if (charging || full)
                    {
                        state.HourSent = false;
                        state.SnoozeUntil = null;
                    }
                    if (result is not null || settings.QuietFullscreen && fullscreen || state.SnoozeUntil > now)
                        continue;

                    string? message = null;
                    if (options.Charged && state.TargetPending)
                    {
                        message = full ? "Полностью заряжено" : "Достигнут заданный заряд";
                        state.TargetPending = false;
                        state.TargetSent = true;
                    }
                    else if (!charging && !full && reading.HasLevel)
                    {
                        TimeSpan? time = null;
                        if (options.OneHour || options.Low && low.HasValue)
                        {
                            var series = timeline.FirstOrDefault(s => s.DeviceId.Equals(sample.Id, StringComparison.OrdinalIgnoreCase)
                                && s.Label == group.Key && s.Ordinal == ordinal);
                            if (series is not null)
                                time = BatteryForecast.Estimate(series, reading, now, sample.Kind == DeviceKind.Mouse);
                        }
                        if (time > TimeSpan.FromMinutes(75))
                            state.HourSent = false;
                        bool repeat = state.SnoozeUntil.HasValue;
                        state.SnoozeUntil = null;
                        bool hour = options.OneHour && time <= TimeSpan.FromHours(1);
                        if (options.Low && low.HasValue && (repeat || state.LowSent is null || low < state.LowSent))
                        {
                            state.LowSent = low;
                            message = "Низкий заряд";
                            if (time.HasValue)
                                message += $" · осталось ≈ {BatteryForecast.Duration(time.Value)}";
                        }
                        if (hour && (repeat || !state.HourSent))
                        {
                            state.HourSent = true;
                            message ??= "Осталось около часа или меньше";
                        }
                    }
                    if (message is null)
                        continue;
                    string label = group.Count() > 1 ? $"{group.Key} {ordinal}".Trim() : group.Key;
                    string charge = reading.HasLevel ? $" · {reading.Text}" : "";
                    result = new BatteryAlert(sample.Id, settings.DeviceName(sample) +
                        (label.Length == 0 ? "" : $" · {label}"), message + charge, !full && !charging, sample.HasStableIdentity);
                }
            }
        }
        return result;
    }
}
