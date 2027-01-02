using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PrimeWatcher;

internal sealed record UsbHidInterface(string Path, string Name, ushort Vendor, ushort Product,
    int? UsagePage, int? Usage, int? InterfaceNumber)
{
    public static UsbHidInterface? FromInstance(string path, string instance, string name, int? page, int? usage)
    {
        string? hardware = PnpInputs.UsbHardwareId(instance);
        if (hardware is null || hardware.Length < 21 || !hardware.AsSpan(12, 5).Equals("&PID_", StringComparison.OrdinalIgnoreCase)
            || !ushort.TryParse(hardware.AsSpan(8, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ushort vendor)
            || !ushort.TryParse(hardware.AsSpan(17, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ushort product))
            return null;

        // Only the USB hardware component can identify the interface, never the instance suffix.
        int end = hardware.IndexOf('\\', 4);
        if (end < 0)
            end = hardware.Length;
        int index = hardware.IndexOf("&MI_", StringComparison.OrdinalIgnoreCase);
        int? number = index >= 0 && end >= index + 6 && (end == index + 6 || hardware[index + 6] == '&')
            && byte.TryParse(hardware.AsSpan(index + 4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte value)
            ? value : null;
        return new UsbHidInterface(path, name, vendor, product, page, usage, number);
    }
}

internal sealed record UsbInterfaceDiagnostic(string Name, string Vid, string Pid, string? UsagePage, string? Usage,
    string? InterfaceNumber, string? Protocol, string Result)
{
    [JsonIgnore] public string Path { get; init; } = "";
    public string? CatalogModel { get; init; }
    public SessionCounters Session { get; init; } = new();
    public string Label => $"{Vid}:{Pid}";
    public string Detail => string.Join(" · ", new[] { InterfaceNumber is null ? null : $"MI {InterfaceNumber}",
        UsagePage is null ? null : $"HID {UsagePage}/{Usage ?? "—"}", Protocol }
        .Where(value => value is not null));
    public string Status => Result switch
    {
        "ReadingReceived" => "Заряд получен",
        "NoReading" => "Показание заряда не получено",
        "ReadError" => "Ошибка чтения",
        "OpenFailed" => "Не удалось открыть интерфейс HID",
        "InvalidReport" => "Нет подходящего ответа о заряде",
        "NoResponse" => "Приёмник не ответил",
        "Timeout" => "Истекло время опроса HID",
        "NotProbed" => "Этот интерфейс не опрашивался",
        "Deferred" => "Пауза до следующего опроса",
        _ => "Протокол приёмника не определён"
    };

    public static UsbInterfaceDiagnostic Create(UsbHidInterface device, ReceiverProbe? probe)
    {
        string? protocol = probe?.Protocol ?? ReceiverBatteries.ProtocolForInterface(device);
        return new UsbInterfaceDiagnostic(device.Name, $"{device.Vendor:X4}", $"{device.Product:X4}",
            device.UsagePage?.ToString("X4"), device.Usage?.ToString("X4"), device.InterfaceNumber?.ToString("X2"),
            protocol, probe?.Result ?? (protocol is null ? "NoReceiverProtocol" : "NotProbed"))
        {
            Path = device.Path,
            CatalogModel = ReceiverBatteries.CatalogModel(device)
        };
    }
}

// Device counters track accepted observations. HID counters track the receiver's raw replies,
// which may still be rejected by the battery filter. Neither is written to battery history.
internal sealed record SessionCounters(int Requests = 0, int Successes = 0, int Timeouts = 0,
    int Filtered = 0, DateTimeOffset? LastSuccess = null)
{
    public SessionCounters Record(string? result, DateTimeOffset? observation, bool filtered)
    {
        if (result is "NoReceiverProtocol" or "NotProbed")
            return this;
        bool fresh = observation.HasValue && (LastSuccess is null || observation > LastSuccess);
        return new(Requests + 1, Successes + (fresh ? 1 : 0),
            Timeouts + (result is "Timeout" or "NoResponse" ? 1 : 0),
            Filtered + (filtered ? 1 : 0), fresh ? observation : LastSuccess);
    }

    [JsonIgnore] public string Summary => Requests == 0 ? "" :
        $"Опросы за сеанс · успешно {Successes} из {Requests}\nТайм-аутов {Timeouts} · отфильтровано {Filtered}"
        + (LastSuccess is { } time ? $"\nПоследний успех · {time.ToLocalTime():dd.MM HH:mm:ss}" : "");
}

internal sealed class UsbSession
{
    private readonly Dictionary<string, SessionCounters> counters = new(StringComparer.OrdinalIgnoreCase);

    public UsbInterfaceDiagnostic[] Update(IEnumerable<UsbInterfaceDiagnostic> interfaces,
        IEnumerable<DeviceState> devices, DateTimeOffset now)
    {
        var rejected = devices.Where(d => d.Connected && d.Filtered).Select(d => d.Device.ProbePath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return interfaces.Select(usb =>
        {
            if (usb.Result is "NotProbed" or "NoReceiverProtocol" or "Deferred")
                return usb with { Session = counters.GetValueOrDefault(usb.Path) ?? new() };
            var previous = counters.GetValueOrDefault(usb.Path) ?? new();
            var session = previous.Record(usb.Result, usb.Result == "ReadingReceived" ? now : null,
                rejected.Contains(usb.Path));
            counters[usb.Path] = session;
            return usb with { Session = session };
        }).ToArray();
    }
}

internal sealed record DeviceScan(IReadOnlyList<DeviceSample> Devices, IReadOnlyList<UsbInterfaceDiagnostic> UsbInterfaces);

internal static class DeviceDiagnostics
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static string Report(IEnumerable<DeviceState> devices, IReadOnlyList<UsbInterfaceDiagnostic> usbInterfaces)
    {
        string version = typeof(DeviceDiagnostics).Assembly.GetName().Version!.ToString(3);
        // Only use catalogue names. The OS name, custom label, connection key and HID path
        // may contain user names, addresses or serial numbers.
        var entries = devices.Where(d => d.Connected).Select((state, index) =>
        {
            var item = state.Device;
            var readings = BatteryReading.Number(item.Readings).Select((r, i) => r with
            {
                Label = r.Label switch
                {
                    "" or "Кейс" or "Левый" or "Правый" or "Основной" => r.Label,
                    _ => $"Батарея {i + 1}"
                }
            }).ToArray();
            return (object)new
            {
                Version = version,
                Name = item.CatalogModel ?? $"{WindowsDevices.KindName(item.Kind)} {index + 1}",
                Type = item.Kind.ToString(),
                item.Transport,
                Charge = DeviceSample.FormatCharge(readings),
                ReceiverOnly = item.Receiver == ReceiverStatus.ReceiverOnly,
                item.BatterySource,
                item.ProbeResult,
                state.Checking,
                state.Filtered,
                state.Session,
                Batteries = readings.Select(r => new
                {
                    r.Label, r.Ordinal, r.ObservedAt, Source = r.Source ?? item.BatterySource, r.Checking
                })
            };
        });
        var usb = usbInterfaces.Select(item => new
        {
            Version = version,
            Name = item.CatalogModel ?? "USB HID",
            Type = "UsbHidInterface",
            Transport = "USB / HID",
            Charge = item.Status,
            VID = item.Vid,
            PID = item.Pid,
            item.InterfaceNumber,
            item.UsagePage,
            item.Usage,
            item.Protocol,
            item.Result,
            item.Session
        });
        return JsonSerializer.Serialize(entries.Concat(usb), JsonOptions);
    }
}
