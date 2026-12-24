using System;
using System.Collections.Generic;
using System.Linq;

namespace PrimeWatcher;

internal enum DeviceKind { Headset, Mouse, Keyboard, Gamepad, Other }
internal enum BatteryLevel { Empty, Low, Medium, Full }
internal enum ChargingState { Unknown, Charging, Full }
internal enum ReceiverStatus { None, ReceiverOnly, DeviceResponded }

internal sealed record BatteryReading(string Label, int? Percent = null, BatteryLevel? Level = null,
    DateTimeOffset? ObservedAt = null, ChargingState Charging = ChargingState.Unknown, bool IsTenPercentRange = false)
{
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
    public string Charge => FormatCharge(Readings);
    public bool CanAppearOnTaskbar => Kind == DeviceKind.Gamepad || Wireless || Readings.Count > 0;
    public bool HasBatteryReading => Readings.Any(reading => reading.HasLevel || reading.Charging != ChargingState.Unknown);
    // XInput slots can refer to a different controller on the next connection.
    public bool HasStableIdentity => IsStableId(Id);
    public static bool IsStableId(string id) => !id.StartsWith("xinput:", StringComparison.OrdinalIgnoreCase);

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
    public bool ShowInPanel => Device.Kind != DeviceKind.Other && (HasCurrentReading || IsLastReading
        || Connected && Device.Receiver != ReceiverStatus.None);
    public bool IsCharging => HasCurrentReading && Device.Readings.Any(reading => reading.Charging == ChargingState.Charging);
    public IReadOnlyList<BatteryReading> DisplayReadings => HasCurrentReading ? Device.Readings : LastReadings;
    public bool IsLastReading => !HasCurrentReading && LastReadings.Count > 0;
    public bool KeepLastChargeVisible => Device.Wireless && Device.Kind is (DeviceKind.Mouse or DeviceKind.Keyboard)
        && LastReadings.Count > 0;

    public string Detail => Connected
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
    private readonly BatteryFilter filter = new();

    public DeviceHistory(IEnumerable<DeviceState>? saved = null)
    {
        foreach (DeviceState state in saved ?? [])
            states[state.Device.Id] = state;
    }

    public IReadOnlyList<DeviceState> Update(IEnumerable<DeviceSample> samples, DateTimeOffset now, bool mouseStill = false)
    {
        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (DeviceSample sample in samples)
        {
            present.Add(sample.Id);
            states.TryGetValue(sample.Id, out DeviceState? previous);
            var current = filter.Apply(sample, previous, now, mouseStill);
            if (!current.Wireless && previous is { Device.Wireless: true })
                current = current with { Wireless = true };
            var observed = current.Readings.Where(value => value.HasLevel)
                .Select(value => (DateTimeOffset?)(value.ObservedAt ?? now)).Max();
            var lastReadings = sample.HasStableIdentity ? previous?.LastReadings ?? [] : [];
            if (sample.HasStableIdentity && observed.HasValue)
            {
                var savedReadings = lastReadings;
                lastReadings = current.Readings.Select(value => value.HasLevel
                        ? value with { Charging = ChargingState.Unknown, ObservedAt = value.ObservedAt ?? now }
                        : savedReadings.FirstOrDefault(saved => saved.Label == value.Label))
                    .OfType<BatteryReading>().ToArray();
            }
            states[sample.Id] = new DeviceState(current, true, lastReadings,
                observed ?? (sample.HasStableIdentity ? previous?.ObservedAt : null));
        }

        foreach (string id in states.Keys.Where(id => !present.Contains(id)).ToArray())
        {
            if (states[id].Device.HasStableIdentity)
                states[id] = states[id] with { Connected = false };
            else
                states.Remove(id);
        }

        return states.Values.OrderByDescending(value => value.Connected)
            .ThenBy(value => value.Device.Kind).ThenBy(value => value.Device.Name).ToArray();
    }
}
