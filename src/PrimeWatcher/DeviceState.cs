using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace PrimeWatcher;

internal enum DeviceKind { Headset, Mouse, Keyboard, Gamepad, Other }
internal enum BatteryLevel { Empty, Low, Medium, Full }
internal enum ChargingState { Unknown, Charging, Full }
internal enum ReceiverStatus { None, ReceiverOnly, DeviceResponded }

internal sealed record BatteryReading(string Label, int? Percent = null, BatteryLevel? Level = null,
    DateTimeOffset? ObservedAt = null, ChargingState Charging = ChargingState.Unknown, bool IsTenPercentRange = false)
{
    public string? Source { get; init; }
    public int Ordinal { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ushort? BatteryId { get; init; }
    [JsonIgnore] public bool Checking { get; init; }
    public bool IsFresh(DateTimeOffset now) =>
        ObservedAt is not DateTimeOffset at || at <= now && now - at <= BatteryTimeline.MaxGap;

    public static IEnumerable<BatteryReading> Number(IEnumerable<BatteryReading> readings)
    {
        var counts = new Dictionary<string, int>();
        foreach (var reading in readings)
        {
            int ordinal = reading.Ordinal > 0 ? reading.Ordinal : counts.GetValueOrDefault(reading.Label) + 1;
            counts[reading.Label] = ordinal;
            yield return reading.Ordinal == ordinal ? reading : reading with { Ordinal = ordinal };
        }
    }

    // BLE may enumerate equal-labelled battery services in another order on reconnect.
    // Keep ordinals in the persisted series even when a service provides a hardware ID.
    public static IEnumerable<BatteryReading> Identify(IEnumerable<BatteryReading> readings,
        IReadOnlyList<BatteryReading> saved)
    {
        foreach (var group in Number(readings).GroupBy(r => r.Label))
        {
            var known = saved.Where(r => r.Label == group.Key).ToArray();
            var assigned = new HashSet<int>();
            foreach (var value in group.OrderByDescending(r => r.BatteryId.HasValue))
            {
                var match = value.BatteryId.HasValue ? known.FirstOrDefault(r => r.BatteryId == value.BatteryId) : null;
                int ordinal = match?.Ordinal ?? value.Ordinal;
                while (assigned.Contains(ordinal) || value.BatteryId.HasValue && known.Any(r =>
                    r.Ordinal == ordinal && r.BatteryId.HasValue && r.BatteryId != value.BatteryId))
                    ordinal++;
                assigned.Add(ordinal);
                yield return value with
                {
                    Ordinal = ordinal,
                    BatteryId = value.BatteryId ?? known.FirstOrDefault(r => r.Ordinal == ordinal)?.BatteryId
                };
            }
        }
    }

    public static BatteryReading[] Merge(IEnumerable<BatteryReading> saved, IEnumerable<BatteryReading> incoming) =>
        Number(saved).Concat(Number(incoming)).Where(r => r.HasLevel && !r.Checking)
            .GroupBy(r => (r.Label, r.Ordinal))
            .Select(g => g.OrderBy(r => r.ObservedAt).Last() with { Charging = ChargingState.Unknown })
            .ToArray();

    public bool HasLevel => Percent.HasValue || Level.HasValue;
    public int? Minimum => IsTenPercentRange ? Percent - 5 : Percent;
    public int? Maximum => IsTenPercentRange ? Percent + 4 : Percent;
    public bool IsLow(int threshold) => Minimum is int charge ? charge <= threshold
        : Level is BatteryLevel.Empty or BatteryLevel.Low;
    public string Text => (Percent, Level) switch
    {
        (int, _) when IsTenPercentRange => $"{Minimum}–{Maximum}%",
        (int percent, _) => $"{percent}%",
        (_, BatteryLevel.Empty) => "Разряжен",
        (_, BatteryLevel.Low) => "Низкий заряд",
        (_, BatteryLevel.Medium) => "Средний заряд",
        (_, BatteryLevel.Full) => "Полный заряд",
        _ => "Заряд недоступен"
    };
}

internal sealed record DeviceSample(string Id, string Name, DeviceKind Kind, string Transport,
    IReadOnlyList<BatteryReading> Readings, bool Wireless = false, string? BatterySource = null,
    ReceiverStatus Receiver = ReceiverStatus.None)
{
    public string? LogitechSlot { get; init; }
    public string? CatalogModel { get; init; }
    [JsonIgnore] public string? ProbePath { get; init; }
    [JsonIgnore] public bool AllowWindowsBatteryFallback { get; init; }
    [JsonIgnore] public bool PollDeferred { get; init; }
    public string? ProbeResult { get; init; }
    public bool MissingName { get; init; }
    public string Charge => FormatCharge(Readings);
    public bool CanAppearOnTaskbar => Kind == DeviceKind.Gamepad || Wireless || Readings.Count > 0;
    public bool HasBatteryReading => Readings.Any(reading => reading.HasLevel || reading.Charging != ChargingState.Unknown);
    // XInput slots can refer to a different controller on the next connection.
    public bool HasStableIdentity => IsStableId(Id);
    public static bool IsStableId(string id) => !id.StartsWith("xinput:", StringComparison.OrdinalIgnoreCase)
        && !id.StartsWith("anonymous:", StringComparison.OrdinalIgnoreCase);

    public static string FormatCharge(IReadOnlyList<BatteryReading> readings) => readings.Count == 0
        ? "Заряд недоступен"
        : string.Join(" · ", readings.Select(value =>
        {
            string label = value.Label.Length == 0 ? value.Text : $"{value.Label} {value.Text}";
            return value.Charging switch
            {
                ChargingState.Charging => value.HasLevel ? $"{label} ⚡ Заряжается"
                    : $"{value.Label} ⚡ Заряжается".TrimStart(),
                ChargingState.Full when value.Percent.HasValue => $"{label} (полностью заряжено)",
                _ => label
            };
        }));
}

internal sealed record DeviceState(DeviceSample Device, bool Connected,
    IReadOnlyList<BatteryReading> LastReadings, DateTimeOffset? ObservedAt)
{
    public bool HasCurrentReading => Connected && Device.HasBatteryReading;
    public SessionCounters Session { get; init; } = new();
    public bool Filtered { get; init; }
    public bool Polling { get; init; }
    public bool WithoutReading => Connected && !HasCurrentReading && !IsLastReading;
    public bool ShowInPanel => Device.Kind != DeviceKind.Other && (HasCurrentReading || IsLastReading
        || Connected && (Device.Wireless || Device.CatalogModel is not null || Device.Receiver != ReceiverStatus.None));
    public bool Checking => Connected && Device.Readings.Any(r => r.Checking);
    public BatteryReading? PrimaryReading =>
        DisplayReadings.FirstOrDefault(value => value.Label is "" or "Основной" && value.Percent.HasValue)
        ?? DisplayReadings.Where(value => value.Percent.HasValue).MinBy(value => value.Percent)
        ?? DisplayReadings.FirstOrDefault(value => value.Level.HasValue)
        ?? DisplayReadings.FirstOrDefault(value => value.Charging != ChargingState.Unknown);
    public bool IsCharging => HasCurrentReading && PrimaryReading?.Charging == ChargingState.Charging;
    public IReadOnlyList<BatteryReading> DisplayReadings => HasCurrentReading ? Device.Readings : LastReadings;
    public bool IsLastReading => !HasCurrentReading && LastReadings.Count > 0;
    // A sleeping mouse may stop answering before the next scan. Keep only the
    // display value from this receiver connection, never a new battery sample.
    public bool MouseLevelConfirmed { get; init; }
    public bool CanShowIndicator => Connected && Device.Kind != DeviceKind.Other && Device.CanAppearOnTaskbar
        && Device.ProbeResult != "NoReceiverProtocol"
        && (Device.Receiver != ReceiverStatus.ReceiverOnly || MouseLevelConfirmed && IsLastReading
            && Device.ProbeResult is "NoResponse" or "NoReading" or "Timeout");

    public string Detail => Checking ? $"{Device.Transport} · Перепроверяем заряд" : Connected
        ? IsLastReading && ObservedAt is DateTimeOffset observed
            ? $"{Device.Transport} · Последний замер {observed.ToLocalTime():dd.MM.yyyy HH:mm}"
            : Device.Receiver == ReceiverStatus.ReceiverOnly ? $"Обнаружен приёмник · {Device.Transport}" : $"Подключено · {Device.Transport}"
        : ObservedAt is DateTimeOffset time
            ? $"Отключено · {time.ToLocalTime():dd.MM.yyyy HH:mm}"
            : "Отключено";

    public string Charge => IsLastReading
        ? $"Последний заряд · {DeviceSample.FormatCharge(LastReadings)}"
        : DeviceSample.FormatCharge(DisplayReadings);
}

internal sealed class DeviceHistory
{
    private readonly Dictionary<string, DeviceState> states = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> connections = new(StringComparer.OrdinalIgnoreCase);
    private readonly BatteryFilter filter = new();

    public DeviceHistory(IEnumerable<DeviceState>? saved = null)
    {
        Restore(saved ?? []);
    }

    private DeviceHistory(DeviceHistory original)
    {
        states = new(original.states, StringComparer.OrdinalIgnoreCase);
        connections = new(original.connections, StringComparer.OrdinalIgnoreCase);
        filter = original.filter.Copy();
    }

    // Work on a private copy until the inventory generation has been confirmed.
    // An interrupted poll cannot advance the filter or consume an XInput identity.
    internal sealed class Scan(DeviceHistory original, bool mouseStill)
    {
        internal DeviceHistory History { get; } = new(original);
        private readonly HashSet<string> present = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<DeviceSample> processed = new(ReferenceEqualityComparer.Instance);

        public IReadOnlyList<DeviceState> Publish(DeviceSample[] batch, DateTimeOffset now)
        {
            History.Apply(batch, now, mouseStill, present);
            processed.UnionWith(batch);
            return History.Ordered().Select(state => state.Connected && !present.Contains(state.Device.Id)
                ? state with { Polling = true } : state).ToArray();
        }

        public IReadOnlyList<DeviceState> Complete(IReadOnlyList<DeviceSample> samples, DateTimeOffset now)
        {
            History.Apply(samples, now, mouseStill, present, processed);
            return History.Finish(present, samples);
        }
    }

    public void Restore(IEnumerable<DeviceState> saved)
    {
        foreach (var state in saved)
        {
            if (!states.TryGetValue(state.Device.Id, out var current))
                states[state.Device.Id] = state;
            else
            {
                var merged = BatteryReading.Merge(state.LastReadings, current.LastReadings);
                states[state.Device.Id] = current with { LastReadings = merged, ObservedAt = merged.Max(r => r.ObservedAt) };
            }
        }
    }

    private DeviceSample ResolveName(DeviceSample sample)
    {
        if (!sample.MissingName || sample.LogitechSlot is null)
            return sample;
        // A slot is only a hint within one uninterrupted connection. Keep the existing
        // named key (including pre-upgrade history) until we receive a different name.
        var prior = states.Values.FirstOrDefault(s => s.Connected && !s.Device.MissingName
            && s.Device.LogitechSlot == sample.LogitechSlot && s.Device.Kind == sample.Kind);
        return prior is null ? sample : sample with { Id = prior.Device.Id, Name = prior.Device.Name, MissingName = false };
    }

    public IReadOnlyList<DeviceState> Update(IEnumerable<DeviceSample> samples, DateTimeOffset now, bool mouseStill = false)
    {
        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var snapshot = samples as IReadOnlyList<DeviceSample> ?? samples.ToArray();
        Apply(snapshot, now, mouseStill, present);
        return Finish(present, snapshot);
    }

    private void Apply(IReadOnlyList<DeviceSample> snapshot, DateTimeOffset now, bool mouseStill,
        HashSet<string> present, HashSet<DeviceSample>? processed = null)
    {
        foreach (var raw in snapshot)
        {
            if (processed?.Contains(raw) == true)
                continue;
            var sample = ResolveName(raw);
            if (!sample.HasStableIdentity)
            {
                if (!connections.TryGetValue(sample.Id, out var connection))
                    connections[sample.Id] = connection = $"{sample.Id}@{Guid.NewGuid():N}";
                sample = sample with { Id = connection };
            }
            states.TryGetValue(sample.Id, out DeviceState? previous);
            sample = sample with
            {
                Readings = BatteryReading.Identify(sample.Readings, previous?.LastReadings ?? []).Select(r =>
                    r with { ObservedAt = r.ObservedAt ?? now, Source = r.Source ?? sample.BatterySource }).ToArray()
            };
            present.Add(sample.Id);
            var current = filter.Apply(sample, previous, now, mouseStill);
            bool filtered = current.Readings.Any(r => r.Checking) || sample.HasBatteryReading && !current.HasBatteryReading;
            if (!current.Wireless && previous is { Device.Wireless: true })
                current = current with { Wireless = true };
            var saved = sample.HasStableIdentity
                ? BatteryReading.Merge(previous?.LastReadings ?? [], current.Readings.Where(r => r.ObservedAt <= now))
                : [];
            if (current.Readings.Any(r => !r.IsFresh(now)))
            {
                current = current with
                {
                    Readings = current.Readings.Select(r => r.IsFresh(now) ? r
                        : new BatteryReading(r.Label) { Ordinal = r.Ordinal }).ToArray()
                };
            }
            var observed = sample.HasStableIdentity ? saved.Max(r => r.ObservedAt)
                : current.Readings.Where(r => r.HasLevel).Max(r => r.ObservedAt);
            var session = previous?.Session ?? new SessionCounters();
            var accepted = current.Readings.Where(r => !r.Checking && (r.HasLevel || r.Charging != ChargingState.Unknown))
                .Max(r => r.ObservedAt);
            states[sample.Id] = new DeviceState(current, true, saved, observed)
            {
                Filtered = filtered,
                MouseLevelConfirmed = HasMouseLevel(current, previous),
                Session = sample.PollDeferred ? session : session.Record(sample.ProbeResult, accepted, filtered)
            };
        }
    }

    private IReadOnlyList<DeviceState> Finish(HashSet<string> present, IReadOnlyList<DeviceSample> snapshot)
    {
        // A live cable profile takes over from its silent receiver even if it
        // completed later. Do not combine their identities or histories.
        foreach (var sample in snapshot)
            if (sample is { Receiver: ReceiverStatus.ReceiverOnly, Kind: DeviceKind.Mouse, CatalogModel: { } model }
                && states.TryGetValue(sample.Id, out var state) && state.MouseLevelConfirmed
                && snapshot.Any(d => d is { Kind: DeviceKind.Mouse, Wireless: false, HasBatteryReading: true }
                    && d.CatalogModel == model))
                states[sample.Id] = state with { MouseLevelConfirmed = false };

        foreach (string id in states.Keys.Where(id => !present.Contains(id)).ToArray())
        {
            if (states[id].Device.HasStableIdentity)
                states[id] = states[id] with { Connected = false, MouseLevelConfirmed = false };
            else
                states.Remove(id);
        }

        foreach (var key in connections.Keys.Where(key => !present.Contains(connections[key])).ToArray())
            connections.Remove(key);

        return Ordered().ToArray();
    }

    private IEnumerable<DeviceState> Ordered() => states.Values.OrderByDescending(value => value.Connected)
        .ThenBy(value => value.Device.Kind).ThenBy(value => value.Device.Name);
    internal DeviceState[] Snapshot() => Ordered().ToArray();

    private static bool HasMouseLevel(DeviceSample current, DeviceState? previous)
    {
        if (current is not { Kind: DeviceKind.Mouse, Wireless: true, HasStableIdentity: true })
            return false;
        if (current.Readings.Any(r => r.HasLevel && !r.Checking))
            return true;
        return previous is { Connected: true, MouseLevelConfirmed: true }
            && string.Equals(current.ProbePath, previous.Device.ProbePath, StringComparison.OrdinalIgnoreCase);
    }
}
