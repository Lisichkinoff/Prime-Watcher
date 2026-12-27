using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;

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

        int index = hardware.IndexOf("&MI_", StringComparison.OrdinalIgnoreCase);
        int? number = index >= 0 && hardware.Length >= index + 6
            && byte.TryParse(hardware.AsSpan(index + 4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte value)
            ? value : null;
        return new UsbHidInterface(path, name, vendor, product, page, usage, number);
    }
}

internal sealed record UsbInterfaceDiagnostic(string Name, string Vid, string Pid, string? UsagePage, string? Usage,
    string? InterfaceNumber, string? Protocol, string Result)
{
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
        _ => "Протокол приёмника не определён"
    };

    public static UsbInterfaceDiagnostic Create(UsbHidInterface device, ReceiverProbe? probe)
    {
        string? protocol = probe?.Protocol ?? ReceiverBatteries.ProtocolForInterface(device);
        return new UsbInterfaceDiagnostic(device.Name, $"{device.Vendor:X4}", $"{device.Product:X4}",
            device.UsagePage?.ToString("X4"), device.Usage?.ToString("X4"), device.InterfaceNumber?.ToString("X2"),
            protocol, probe?.Result ?? (protocol is null ? "NoReceiverProtocol" : "NotProbed"));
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

    public static string Report(IEnumerable<DeviceSample> devices, IReadOnlyList<UsbInterfaceDiagnostic> usbInterfaces)
    {
        var entries = devices.Select(item => (object)new
        {
            item.Name,
            Type = item.Kind.ToString(),
            item.Transport,
            item.Charge,
            ReceiverOnly = item.Receiver == ReceiverStatus.ReceiverOnly,
            item.BatterySource,
            Checking = item.Readings.Any(r => r.Checking),
            Batteries = BatteryReading.Number(item.Readings).Select(r => new
            {
                r.Label, r.Ordinal, r.ObservedAt, Source = r.Source ?? item.BatterySource, r.Checking
            })
        });
        var usb = usbInterfaces.Select(item => new
        {
            item.Name,
            Type = "UsbHidInterface",
            Transport = "USB / HID",
            Charge = item.Status,
            VID = item.Vid,
            PID = item.Pid,
            item.InterfaceNumber,
            item.UsagePage,
            item.Usage,
            item.Protocol,
            item.Result
        });
        return JsonSerializer.Serialize(entries.Concat(usb), JsonOptions);
    }
}
