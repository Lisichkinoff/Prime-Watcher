using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Windows.Devices.Enumeration;
using Windows.Devices.HumanInterfaceDevice;

namespace PrimeWatcher;

internal sealed record ReceiverSnapshot(IReadOnlyList<DeviceSample> Devices, IReadOnlySet<Guid> HandledContainers,
    IReadOnlyDictionary<string, ReceiverProbe> Probes)
{
    public bool Handles(Guid container, string instance) =>
        container != Guid.Empty && HandledContainers.Contains(container)
        && !instance.Contains("BTH", StringComparison.OrdinalIgnoreCase);
}

internal sealed record ReceiverProbe(string Protocol, string Result);

internal static class ReceiverBatteries
{
    private const string ContainerProperty = "System.Devices.ContainerId";
    private static readonly string[] Properties = [ContainerProperty];
    private static readonly byte[] VgnBatteryQuery =
        [0x08, 0x04, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x49];
    private static readonly Receiver[] Receivers =
    [
        new("HyperX", 0x01C0, 1, 0x03F0, [0x02CC, 0x06BE], ReadHyperXAsync),
        new("ASUS ROG Delta II", 0xFF00, null, 0x0B05, [0x1AFA], ReadAsusDeltaIIAsync),
        new("CompX", 0xFF02, 2, 0x3554, [0xF506],
            (path, id, cancellation) => ReadVgnAsync(path, id, wired: true, cancellation)),
        new("CompX", 0xFF02, 2, 0x3554, [0xF503],
            (path, id, cancellation) => ReadVgnAsync(path, id, wired: false, cancellation)),
        new("VIA", 0xFF60, 0x61, 0x36B0, [0x3002], ReadViaKeyboardAsync),
        new("Logitech HID++", 0xFF00, 1, 0x046D, [0xC52B, 0xC532, 0xC534, 0xC548], ReadLogitechAsync),
        new("Logitech HID++", 0xFF00, 2, 0x046D, [0xC52B, 0xC532, 0xC534, 0xC548], ReadLogitechAsync)
    ];

    public static void Watch(Action<string, string[], DeviceInformationKind> add)
    {
        foreach (Receiver receiver in Receivers)
        foreach (ushort product in receiver.Products)
            add(receiver.Selector(product), Properties, DeviceInformationKind.DeviceInterface);
    }

    public static async Task<ReceiverSnapshot> ReadAsync(CancellationToken cancellation)
    {
        var tasks = Receivers.SelectMany(receiver => receiver.Products.Select(product =>
            DiscoverAsync(receiver, product, cancellation)));
        var endpoints = (await Task.WhenAll(tasks)).SelectMany(items => items).ToArray();
        var groups = endpoints.GroupBy(item => item.Container == Guid.Empty
            ? item.Info.Id : item.Container.ToString(), StringComparer.OrdinalIgnoreCase);
        ProbeResult[] results = await Task.WhenAll(groups.Select(async group =>
        {
            var probes = new Dictionary<string, ReceiverProbe>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in group)
            {
                string protocol = item.Receiver.Protocol;
                try
                {
                    DeviceSample[]? samples = await item.Receiver.Read(item.Info.Id, group.Key, cancellation);
                    probes[item.Info.Id] = new ReceiverProbe(protocol,
                        samples?.Any(sample => sample.HasBatteryReading) == true ? "ReadingReceived" : "NoReading");
                    if (samples is not null)
                        return new ProbeResult(item.Container, samples.Select(sample =>
                            sample.HasBatteryReading ? sample with { BatterySource = protocol } : sample).ToArray(), probes);
                }
                catch (Exception ex) when (!cancellation.IsCancellationRequested)
                {
                    probes[item.Info.Id] = new ReceiverProbe(protocol, "ReadError");
                    Trace.WriteLine(ex);
                }
            }
            return new ProbeResult(Guid.Empty, [], probes);
        }));
        var reportedProbes = new Dictionary<string, ReceiverProbe>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, probe) in results.SelectMany(result => result.Probes))
            reportedProbes.TryAdd(path, probe);
        return new ReceiverSnapshot(results.SelectMany(result => result.Samples).ToArray(),
            results.Select(result => result.Container).Where(id => id != Guid.Empty).ToHashSet(), reportedProbes);
    }

    internal static string? ProtocolFor(ushort vendor, ushort product) =>
        Receivers.FirstOrDefault(receiver => receiver.Vendor == vendor && receiver.Products.Contains(product))?.Protocol;

    private static async Task<Endpoint[]> DiscoverAsync(Receiver receiver, ushort product, CancellationToken cancellation)
    {
        var items = await WindowsDevices.FindAsync(receiver.Selector(product), Properties,
            DeviceInformationKind.DeviceInterface, cancellation);
        return items.Select(item => new Endpoint(receiver, item, WindowsDevices.ContainerId(item))).ToArray();
    }

    private static async Task<DeviceSample[]?> ReadHyperXAsync(string path, string id, CancellationToken cancellation)
    {
        using var channel = HidChannel.Open(path, 64);
        if (channel is null)
            return null;
        byte[]? response = await channel.ExchangeAsync([0x0C, 0x02, 0x03, 0x01, 0x00, 0x06],
            (report, length) => length >= 7 && report[0] == 0x0C && report[5] == 0x06,
            TimeSpan.FromMilliseconds(750), cancellation);
        byte[]? status = await ReadHeadsetChargingAsync(channel, [0x0C, 0x02, 0x03, 0x01, 0x00, 0x48],
            (report, length) => length >= 7 && report[0] == 0x0C && report[5] == 0x48, cancellation);
        return HyperXBatteryReading(response?[6], status?[6]) is { } reading
            ? [new($"windows:{id}:Headset", "HyperX Cloud III S Wireless", DeviceKind.Headset, "USB 2,4 ГГц",
                [reading], Wireless: true)]
            : response is null ? null : [];
    }

    private static async Task<DeviceSample[]?> ReadAsusDeltaIIAsync(string path, string id, CancellationToken cancellation)
    {
        using var channel = HidChannel.Open(path, 64);
        if (channel is null)
            return null;
        // The ROG Delta II receiver echoes the power query and returns the percentage in byte 6.
        byte[]? response = await channel.ExchangeAsync([0xCC, 0x12, 0x07],
            (report, length) => length >= 7 && report[0] == 0xCC && report[1] == 0x12 && report[2] == 0x07,
            TimeSpan.FromMilliseconds(750), cancellation);
        byte[]? status = await ReadHeadsetChargingAsync(channel, [0xCC, 0x12, 0x08],
            (report, length) => length >= 6 && report[0] == 0xCC && report[1] == 0x12 && report[2] == 0x08, cancellation);
        return AsusBatteryReading(response?[6], status?[5]) is { } reading
            ? [new($"windows:{id}:Headset", "ASUS ROG Delta II", DeviceKind.Headset, "USB 2,4 ГГц",
                [reading], Wireless: true)]
            : null;
    }

    private static BatteryReading? HyperXBatteryReading(byte? level, byte? status) => HeadsetBatteryReading(level, status switch
    {
        1 => ChargingState.Charging,
        2 => ChargingState.Full,
        _ => ChargingState.Unknown
    });

    private static BatteryReading? AsusBatteryReading(byte? level, byte? status) =>
        HeadsetBatteryReading(level, status == 1 ? ChargingState.Charging : ChargingState.Unknown);

    private static BatteryReading? HeadsetBatteryReading(byte? level, ChargingState charging) =>
        level is <= 100 ? new BatteryReading("", level, Charging: charging) : charging switch
        {
            ChargingState.Charging => new BatteryReading("", Charging: charging),
            ChargingState.Full => new BatteryReading("", 100, Charging: charging),
            _ => null
        };

    private static async Task<byte[]?> ReadHeadsetChargingAsync(HidChannel channel, byte[] command,
        Func<byte[], int, bool> matches, CancellationToken cancellation)
    {
        try
        {
            return await channel.ExchangeAsync(command, matches, TimeSpan.FromMilliseconds(750), cancellation);
        }
        catch (Exception ex) when (!cancellation.IsCancellationRequested && ex is IOException or UnauthorizedAccessException)
        {
            Trace.WriteLine(ex);
            return null;
        }
    }

    private static async Task<DeviceSample[]?> ReadVgnAsync(string path, string id, bool wired, CancellationToken cancellation)
    {
        using var channel = HidChannel.Open(path, 17);
        if (channel is null || channel.InputLength != 17)
            return null;

        byte[]? response = await channel.ExchangeAsync(VgnBatteryQuery, (report, length) =>
            IsVgnBatteryResponse(report.AsSpan(0, length)), TimeSpan.FromMilliseconds(750), cancellation);
        return response is null ? null
            : [new($"windows:{id}:Mouse", wired ? "VGN Dragonfly F1" : "VGN 2.4G Mouse", DeviceKind.Mouse,
                wired ? "USB" : "USB 2,4 ГГц", [VgnBatteryReading(response)], Wireless: !wired)];
    }

    private static bool IsVgnBatteryResponse(ReadOnlySpan<byte> report)
    {
        if (report.Length != 17 || report[0] != 8 || report[1] != 4 || report[2] != 0
            || report[6] > 100 || report.SequenceEqual(VgnBatteryQuery))
            return false;

        // The CompX checksum covers the full frame, including the report ID.
        int sum = 0;
        foreach (byte value in report)
            sum += value;
        return (sum & 0xFF) == 0x55;
    }

    private static BatteryReading VgnBatteryReading(byte[] report) =>
        new("", report[6], Charging: report[7] == 1 ? ChargingState.Charging : ChargingState.Unknown);

    private static async Task<DeviceSample[]?> ReadViaKeyboardAsync(string path, string id, CancellationToken cancellation)
    {
        using var channel = HidChannel.Open(path, 33);
        if (channel is null)
            return null;
        // VIA custom get, channel 0, value 7. Windows adds a zero report ID.
        byte[]? response = await channel.ExchangeAsync([0, 0x08, 0, 7],
            (report, length) => length == 33 && report[0] == 0 && report[1] == 0x08
                && report[2] == 0 && report[3] == 7 && report[4] <= 100,
            TimeSpan.FromMilliseconds(750), cancellation);
        return response is null ? null
            : [new($"windows:{id}:Keyboard", "Клавиатура 2,4 ГГц", DeviceKind.Keyboard, "USB 2,4 ГГц",
                [new("", response[4])], Wireless: true)];
    }

    private static async Task<DeviceSample[]?> ReadLogitechAsync(string path, string id, CancellationToken cancellation)
    {
        using var channel = HidChannel.Open(path, 20);
        if (channel is null)
            return null;

        var devices = new List<DeviceSample>();
        for (byte slot = 1; slot <= 6; slot++)
        {
            byte device = slot;
            async Task<byte[]?> Request(byte feature, byte function, byte first = 0, byte second = 0)
            {
                const byte clientId = 0x0D;
                byte address = (byte)((function << 4) | clientId);
                byte[]? response = await channel.ExchangeAsync([0x11, device, feature, address, first, second],
                    (report, length) => length >= 7 && report[0] is 0x10 or 0x11 && report[1] == device
                        && ((report[2] == feature && report[3] == address)
                            || (report[2] is 0x8F or 0xFF && report[3] == feature && report[4] == address)),
                    TimeSpan.FromMilliseconds(220), cancellation);
                return response is not null && response[2] == feature ? response[4..] : null;
            }

            async Task<byte> Feature(ushort number) =>
                (await Request(0, 0, (byte)(number >> 8), (byte)number))?[0] ?? 0;

            byte nameFeature = await Feature(0x0005);
            if (nameFeature == 0)
                continue;
            byte[]? kindResponse = await Request(nameFeature, 2);
            DeviceKind? kind = kindResponse?[0] switch
            {
                0 or 1 or 2 => DeviceKind.Keyboard,
                3 or 7 or 8 => DeviceKind.Mouse,
                6 => DeviceKind.Headset,
                9 => DeviceKind.Gamepad,
                _ => null
            };
            if (kind is null)
                continue;

            int nameLength = Math.Min((await Request(nameFeature, 0))?[0] ?? 0, (byte)80);
            var nameBytes = new List<byte>();
            while (nameBytes.Count < nameLength)
            {
                var chunk = await Request(nameFeature, 1, (byte)nameBytes.Count);
                if (chunk is null)
                    break;
                nameBytes.AddRange(chunk.Take(nameLength - nameBytes.Count));
            }
            string name = Encoding.UTF8.GetString(nameBytes.ToArray()).Trim('\0', ' ');
            if (name.Length == 0)
                name = $"Logitech · {WindowsDevices.KindName(kind.Value)} {slot}";

            BatteryReading? reading = null;
            byte unified = await Feature(0x1004);
            if (unified != 0)
            {
                byte[]? capabilities = await Request(unified, 0);
                byte[]? status = await Request(unified, 1);
                if (status is not null && capabilities is not null)
                {
                    ChargingState charging = LogitechCharging(status[2]);
                    if ((capabilities[1] & 2) != 0 && status[0] <= 100)
                        reading = new("", status[0], Charging: charging);
                    else if (status[1] is 1 or 2 or 4 or 8)
                        reading = new("", Level: status[1] switch
                        {
                            8 => BatteryLevel.Full,
                            4 => BatteryLevel.Medium,
                            _ => BatteryLevel.Low
                        }, Charging: charging);
                    else if (charging == ChargingState.Full)
                        reading = new("", Level: BatteryLevel.Full, Charging: charging);
                    else if (charging == ChargingState.Charging)
                        reading = new("", Charging: charging);
                }
            }
            if (reading is null && await Feature(0x1000) is var standard && standard != 0
                && await Request(standard, 0) is { } battery && battery[0] <= 100)
            {
                ChargingState charging = battery[2] == 4 ? ChargingState.Charging : LogitechCharging(battery[2]);
                int? percent = charging switch
                {
                    ChargingState.Full => 100,
                    ChargingState.Charging when battery[0] == 0 => null,
                    _ => battery[0]
                };
                reading = new("", percent, Charging: charging);
            }

            devices.Add(new DeviceSample($"receiver:{id}:{slot}:{name}", name, kind.Value, "Logitech USB 2,4 ГГц",
                reading is null ? [] : [reading], Wireless: true));
        }
        return devices.Count == 0 ? null : devices.ToArray();
    }

    private static ChargingState LogitechCharging(byte status) => status switch
    {
        1 or 2 => ChargingState.Charging,
        3 => ChargingState.Full,
        _ => ChargingState.Unknown
    };

    public static string ExplainGenericDevice(string instance, DeviceKind kind, string name)
    {
        if (instance.Contains("VID_046D&PID_C231", StringComparison.OrdinalIgnoreCase)
            || instance.Contains("VID_046D&PID_C232", StringComparison.OrdinalIgnoreCase))
            return "";
        if (instance.Contains("VID_3554&PID_F503", StringComparison.OrdinalIgnoreCase))
            return kind == DeviceKind.Mouse ? "VGN 2.4G Mouse" : "";
        if (IsViaKeyboardReceiver(instance))
            return kind == DeviceKind.Keyboard ? "Клавиатура 2,4 ГГц" : "";
        if (instance.Contains("VID_36B0&PID_30CC", StringComparison.OrdinalIgnoreCase))
            return kind == DeviceKind.Keyboard ? "CIDOO QK75" : "";
        return name;
    }

    public static bool IsViaKeyboardReceiver(string instance) =>
        instance.Contains("VID_36B0&PID_3002", StringComparison.OrdinalIgnoreCase);

    private sealed record Receiver(string Protocol, ushort Page, ushort? Usage, ushort Vendor, ushort[] Products,
        Func<string, string, CancellationToken, Task<DeviceSample[]?>> Read)
    {
        public string Selector(ushort product)
        {
            if (Usage is ushort usage)
                return HidDevice.GetDeviceSelector(Page, usage, Vendor, product);

            return WindowsDevices.HidInterfaces
                + FormattableString.Invariant($" AND System.DeviceInterface.Hid.UsagePage:={Page} AND System.DeviceInterface.Hid.VendorId:={Vendor} AND System.DeviceInterface.Hid.ProductId:={product}");
        }
    }
    private sealed record Endpoint(Receiver Receiver, DeviceInformation Info, Guid Container);
    private sealed record ProbeResult(Guid Container, DeviceSample[] Samples, Dictionary<string, ReceiverProbe> Probes);
}
