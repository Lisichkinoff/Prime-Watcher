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
    private static readonly ushort[] LogitechReceivers =
        [0xC52B, 0xC532, 0xC534, 0xC539, 0xC53A, 0xC53D, 0xC53F, 0xC541, 0xC545, 0xC547, 0xC548, 0xC54D];
    private static readonly Receiver[] Receivers =
    [
        new("HyperX", 0x01C0, 1, 0x03F0, [0x02CC, 0x06BE], ReadHyperXAsync, "HyperX Cloud III S Wireless", DeviceKind.Headset),
        new("HyperX Cloud III", 0xFF13, 1, 0x03F0, [0x05B7, 0x0C9D, 0x0FCC], ReadCloudIIIAsync, "HyperX Cloud III Wireless", DeviceKind.Headset),
        new("ASUS ROG Delta II", 0xFF00, null, 0x0B05, [0x1AFA], ReadAsusDeltaIIAsync, "ASUS ROG Delta II", DeviceKind.Headset),
        new("CompX", 0xFF02, 2, 0x3554, [0xF506],
            (path, id, cancellation) => ReadVgnAsync(path, id, wired: true, cancellation), "VGN Dragonfly F1", DeviceKind.Mouse, Wired: true),
        new("CompX", 0xFF02, 2, 0x3554, [0xF503],
            (path, id, cancellation) => ReadVgnAsync(path, id, wired: false, cancellation), "VGN 2.4G Mouse", DeviceKind.Mouse),
        new("VIA", 0xFF60, 0x61, 0x36B0, [0x3002], ReadViaKeyboardAsync, "Клавиатура 2,4 ГГц", DeviceKind.Keyboard),
        Sonix(0x36B0, 0x3035, "CIDOO QK61"),
        Sonix(0x36B0, 0x3122, "CIDOO QK104 Pro"),
        Sonix(0x342D, 0xE479, "EPOMAKER P75"),
        Sonix(0x342D, 0xE485, "Royal Kludge R75"),
        Sonix(0x19F5, 0x3245, "NuPhy Air75 V2"),
        Sonix(0x19F5, 0x32F5, "NuPhy Halo75 V2"),
        // Windows puts HID++ long reports (0x11, 20 bytes) on usage 2.
        new("Logitech HID++", 0xFF00, 2, 0x046D, LogitechReceivers, ReadLogitechAsync),
        new("Logitech HID++", 0xFF00, 1, 0x046D, [0xC52B, 0xC532, 0xC534, 0xC548], ReadLogitechAsync)
    ];

    public static async Task<ReceiverSnapshot> ReadAsync(CancellationToken cancellation,
        IEnumerable<(Guid Container, UsbHidInterface Usb)> interfaces)
    {
        // Reuse the HID inventory already collected for diagnostics. Keep receiver order
        // so the long HID++ collection is always tried before the short one.
        var inventory = interfaces.ToArray();
        var endpoints = new List<Endpoint>();
        foreach (var receiver in Receivers)
        foreach (var (container, usb) in inventory)
            if (receiver.Matches(usb))
                endpoints.Add(new Endpoint(receiver, usb.Path, container, IsG705(usb)));

        // Older Windows drivers may omit HID metadata. Use targeted selectors in that case.
        if (inventory.Length == 0 || inventory.Any(item => item.Usb.UsagePage == null || item.Usb.Usage == null))
        {
            var tasks = Receivers.SelectMany(receiver => receiver.Products.Select(product =>
                DiscoverAsync(receiver, product, cancellation)));
            var known = endpoints.Select(item => item.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var endpoint in (await Task.WhenAll(tasks)).SelectMany(items => items))
                if (known.Add(endpoint.Path))
                    endpoints.Add(endpoint);
        }
        var groups = endpoints.GroupBy(item => item.Container == Guid.Empty
            ? item.Path : item.Container.ToString(), StringComparer.OrdinalIgnoreCase);
        ProbeResult[] results = await Task.WhenAll(groups.Select(async group =>
        {
            var probes = new Dictionary<string, ReceiverProbe>(StringComparer.OrdinalIgnoreCase);
            ProbeResult Result(Endpoint endpoint, DeviceSample[] samples)
            {
                var probe = probes[endpoint.Path];
                return new ProbeResult(endpoint.Container, samples.Select(sample => sample with
                {
                    ProbePath = endpoint.Path,
                    ProbeResult = probe.Result,
                    CatalogModel = endpoint.G705 && sample.Kind == DeviceKind.Mouse ? "Logitech G705" : endpoint.Receiver.Model,
                    BatterySource = sample.HasBatteryReading ? probe.Protocol : null
                }).ToArray(), probes);
            }
            foreach (var item in group)
            {
                string protocol = item.Receiver.Protocol;
                try
                {
                    DeviceSample[]? samples = await HidPoll.RunAsync(item.Path, token => item.G705
                        ? ReadLogitechAsync(item.Path, group.Key, token, g705: true)
                        : item.Receiver.Read(item.Path, group.Key, token),
                        TimeSpan.FromSeconds(protocol == "Logitech HID++" ? 6 : 3), cancellation);
                    probes[item.Path] = new ReceiverProbe(protocol,
                        samples?.Any(sample => sample.HasBatteryReading) == true ? "ReadingReceived" : "NoReading");
                    if (item.G705)
                        samples = WithG705(group.Key, samples);
                    if (samples is { Length: > 0 })
                        return Result(item, samples);
                }
                catch (Exception ex) when (!cancellation.IsCancellationRequested)
                {
                    probes[item.Path] = new ReceiverProbe(protocol, ex switch
                    {
                        TimeoutException => "Timeout",
                        ProbeException failure => failure.Result,
                        _ => "ReadError"
                    });
                    Trace.WriteLine(ex);
                    if (item.G705)
                        return Result(item, WithG705(group.Key, null));
                }
            }
            // A dedicated receiver may remain enumerated after the peripheral stops replying.
            // Keep its normal key so history survives. Never guess a shared receiver's slots.
            var dedicated = group.FirstOrDefault(e => e.Receiver.Model is not null);
            if (dedicated is not null)
                return Result(dedicated, [dedicated.Receiver.WithoutReading(group.Key)]);
            return new ProbeResult(Guid.Empty, [], probes);
        }));
        var reportedProbes = new Dictionary<string, ReceiverProbe>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, probe) in results.SelectMany(result => result.Probes))
            reportedProbes.TryAdd(path, probe);
        return new ReceiverSnapshot(results.SelectMany(result => result.Samples).ToArray(),
            results.Select(result => result.Container).Where(id => id != Guid.Empty).ToHashSet(), reportedProbes);
    }

    internal static string? ProtocolForInterface(UsbHidInterface usb) =>
        Receivers.FirstOrDefault(receiver => receiver.Matches(usb))?.Protocol;

    internal static string? CatalogModel(UsbHidInterface usb) => (usb.Vendor, usb.Product) switch
    {
        (0x36B0, 0x30CC) => "CIDOO QK75",
        (0x046D, 0xC547) when IsG705(usb) => "Logitech G705",
        _ => Receivers.FirstOrDefault(r => r.Vendor == usb.Vendor && r.Products.Contains(usb.Product))?.Model
    };

    private static async Task<Endpoint[]> DiscoverAsync(Receiver receiver, ushort product, CancellationToken cancellation)
    {
        var items = await WindowsDevices.FindAsync(receiver.Selector(product), Properties,
            DeviceInformationKind.DeviceInterface, cancellation);
        return items.Select(item => new Endpoint(receiver, item.Id, WindowsDevices.ContainerId(item))).ToArray();
    }

    private static async Task<DeviceSample[]?> ReadCloudIIIAsync(string path, string id, CancellationToken cancellation)
    {
        // The Cloud III and Cloud III S use different HID collections and commands.
        using var channel = HidChannel.Open(path, 62, allowFeature: true);
        if (channel is null || channel.InputLength != 62)
            throw new ProbeException("OpenFailed");
        var level = await channel.ExchangeAsync([0x66, 0x89],
            (data, length) => CloudIIILevel(data.AsSpan(0, length)) != null, TimeSpan.FromMilliseconds(750), cancellation);
        if (level is null)
            throw new ProbeException(channel.ReceivedReport ? "InvalidReport" : "NoResponse");
        var status = await ReadHeadsetChargingAsync(channel, [0x66, 0x8A],
            (data, length) => CloudIIIStatus(data.AsSpan(0, length)) != null, cancellation);
        var reading = HyperXBatteryReading(CloudIIILevel(level), CloudIIIStatus(status))!;
        return [new($"windows:{id}:Headset", "HyperX Cloud III Wireless", DeviceKind.Headset,
            "USB 2,4 ГГц", [reading], Wireless: true)];
    }

    internal static byte? CloudIIILevel(ReadOnlySpan<byte> report) =>
        report.Length == 62 && report[0] == 0x66 && report[1] is 0x89 or 0x0D
        && (report[2] != 0 || report[3] != 0) && report[4] <= 100 ? report[4] : null;

    internal static byte? CloudIIIStatus(ReadOnlySpan<byte> report) =>
        report.Length == 62 && report[0] == 0x66 && report[1] is 0x8A or 0x0C && report[2] <= 2 ? report[2] : null;

    private static async Task<DeviceSample[]?> ReadHyperXAsync(string path, string id, CancellationToken cancellation)
    {
        using var channel = HidChannel.Open(path, 64);
        if (channel is null)
            throw new ProbeException("OpenFailed");
        byte[]? response = await channel.ExchangeAsync([0x0C, 0x02, 0x03, 0x01, 0x00, 0x06],
            (report, length) => length >= 7 && report[0] == 0x0C && report[5] == 0x06,
            TimeSpan.FromMilliseconds(750), cancellation);
        byte[]? status = await ReadHeadsetChargingAsync(channel, [0x0C, 0x02, 0x03, 0x01, 0x00, 0x48],
            (report, length) => length >= 7 && report[0] == 0x0C && report[5] == 0x48, cancellation);
        if (response is null && status is null)
            throw new ProbeException(channel.ReceivedReport ? "InvalidReport" : "NoResponse");
        return HyperXBatteryReading(response?[6], status?[6]) is { } reading
            ? [new($"windows:{id}:Headset", "HyperX Cloud III S Wireless", DeviceKind.Headset, "USB 2,4 ГГц",
                [reading], Wireless: true)]
            : response is null ? null : [];
    }

    private static async Task<DeviceSample[]?> ReadAsusDeltaIIAsync(string path, string id, CancellationToken cancellation)
    {
        using var channel = HidChannel.Open(path, 64);
        if (channel is null)
            throw new ProbeException("OpenFailed");
        // The ROG Delta II receiver echoes the power query and returns the percentage in byte 6.
        byte[]? response = await channel.ExchangeAsync([0xCC, 0x12, 0x07],
            (report, length) => length >= 7 && report[0] == 0xCC && report[1] == 0x12 && report[2] == 0x07,
            TimeSpan.FromMilliseconds(750), cancellation);
        byte[]? status = await ReadHeadsetChargingAsync(channel, [0xCC, 0x12, 0x08],
            (report, length) => length >= 6 && report[0] == 0xCC && report[1] == 0x12 && report[2] == 0x08, cancellation);
        if (response is null && status is null)
            throw new ProbeException(channel.ReceivedReport ? "InvalidReport" : "NoResponse");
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

    private sealed class ProbeException(string result) : IOException
    {
        public string Result => result;
    }

    private static async Task<DeviceSample[]?> ReadVgnAsync(string path, string id, bool wired, CancellationToken cancellation)
    {
        using var channel = HidChannel.Open(path, 17);
        if (channel is null || channel.InputLength != 17)
            throw new ProbeException("OpenFailed");

        byte[]? response = await channel.ExchangeAsync(VgnBatteryQuery, (report, length) =>
            IsVgnBatteryResponse(report.AsSpan(0, length)), TimeSpan.FromMilliseconds(750), cancellation);
        if (response is null)
            throw new ProbeException(channel.ReceivedReport ? "InvalidReport" : "NoResponse");
        return [new($"windows:{id}:Mouse", wired ? "VGN Dragonfly F1" : "VGN 2.4G Mouse", DeviceKind.Mouse,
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

    private static Receiver Sonix(ushort vendor, ushort product, string model) =>
        new("SONiX", 0xFF60, 0x61, vendor, [product],
            (path, id, cancellation) => ReadSonixAsync(path, id, model, cancellation), model, DeviceKind.Keyboard);

    internal static byte[] SonixQuery()
    {
        var query = new byte[33];
        query[1] = 0x20;
        query[2] = 0x01;
        query[^1] = 0x21; // Sum of the 31 data bytes.
        return query;
    }

    internal static byte? SonixLevel(ReadOnlySpan<byte> report)
    {
        // Windows prefixes the 32-byte payload with report ID zero.
        // Zero means the keyboard did not respond, including an echo of the query.
        return report.Length == 33 && report is [0, 0x20, 1, 0, > 0 and <= 100, ..] ? report[4] : null;
    }

    private static async Task<DeviceSample[]?> ReadSonixAsync(string path, string id, string model, CancellationToken cancellation)
    {
        using var channel = HidChannel.Open(path, 33);
        if (channel is null || channel.InputLength != 33)
            throw new ProbeException("OpenFailed");
        var reply = await channel.ExchangeAsync(SonixQuery(),
            (data, length) => SonixLevel(data.AsSpan(0, length)) != null, TimeSpan.FromMilliseconds(750), cancellation);
        if (reply is null)
            throw new ProbeException(channel.ReceivedReport ? "InvalidReport" : "NoResponse");
        return [new($"windows:{id}:Keyboard", model, DeviceKind.Keyboard,
            "USB 2,4 ГГц", [new("", SonixLevel(reply))], Wireless: true)];
    }

    private static async Task<DeviceSample[]?> ReadViaKeyboardAsync(string path, string id, CancellationToken cancellation)
    {
        using var channel = HidChannel.Open(path, 33);
        if (channel is null)
            throw new ProbeException("OpenFailed");
        // VIA custom get, channel 0, value 7. Windows adds a zero report ID.
        byte[]? response = await channel.ExchangeAsync([0, 0x08, 0, 7],
            (report, length) => length == 33 && report[0] == 0 && report[1] == 0x08
                && report[2] == 0 && report[3] == 7 && report[4] <= 100,
            TimeSpan.FromMilliseconds(750), cancellation);
        if (response is null)
            throw new ProbeException(channel.ReceivedReport ? "InvalidReport" : "NoResponse");
        return [new($"windows:{id}:Keyboard", "Клавиатура 2,4 ГГц", DeviceKind.Keyboard, "USB 2,4 ГГц",
                [new("", response[4])], Wireless: true)];
    }

    internal static bool IsG705(UsbHidInterface usb) =>
        usb is { Vendor: 0x046D, Product: 0xC547, UsagePage: 0xFF00, Usage: 2 }
        && usb.Name.Split(' ').Contains("G705", StringComparer.OrdinalIgnoreCase);

    internal static bool IsLogitechReceiver(UsbHidInterface usb) =>
        usb.Vendor == 0x046D && LogitechReceivers.Contains(usb.Product);

    internal static bool IsLogitechReceiverMouse(DeviceKind kind, string instance, bool receiverContainer)
    {
        if (kind != DeviceKind.Mouse || instance.Contains("BTH", StringComparison.OrdinalIgnoreCase))
            return false;
        // The Windows mouse interface may have no container ID. Check the USB identity too.
        const string prefix = "VID_046D&PID_";
        int index = instance.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
        return receiverContainer || index >= 0 && instance.Length >= index + prefix.Length + 4
            && ushort.TryParse(instance.AsSpan(index + prefix.Length, 4), System.Globalization.NumberStyles.HexNumber,
                System.Globalization.CultureInfo.InvariantCulture, out var product) && LogitechReceivers.Contains(product);
    }

    internal static DeviceSample[] WithG705(string id, DeviceSample[]? samples)
    {
        var mouse = samples?.Where(sample => sample.Kind == DeviceKind.Mouse)
            .OrderByDescending(sample => sample.HasBatteryReading).FirstOrDefault();
        var g705 = new DeviceSample($"windows:{id}:Mouse", "Logitech G705", DeviceKind.Mouse,
            "Logitech LIGHTSPEED", mouse?.Readings ?? [], Wireless: true,
            Receiver: mouse is null ? ReceiverStatus.ReceiverOnly : ReceiverStatus.DeviceResponded);
        return [g705, .. (samples ?? []).Where(sample => sample.Kind != DeviceKind.Mouse)];
    }

    private static Task<DeviceSample[]?> ReadLogitechAsync(string path, string id, CancellationToken cancellation) =>
        ReadLogitechAsync(path, id, cancellation, g705: false);

    private static async Task<DeviceSample[]?> ReadLogitechAsync(string path, string id, CancellationToken cancellation, bool g705)
    {
        using var channel = HidChannel.Open(path, 20);
        if (channel is null || channel.InputLength < 20)
            return null;

        return await QueryLogitechAsync(id, g705, (command, matches) =>
            channel.ExchangeAsync(command, matches, TimeSpan.FromMilliseconds(350), cancellation));
    }

    internal static async Task<DeviceSample[]?> QueryLogitechAsync(string id, bool g705,
        Func<byte[], Func<byte[], int, bool>, Task<byte[]?>> exchange)
    {
        var devices = new List<DeviceSample>();
        for (byte slot = 1; slot <= 6; slot++)
        {
            byte device = slot;
            async Task<byte[]?> Request(byte feature, byte function, byte first = 0, byte second = 0)
            {
                const byte clientId = 0x0D;
                byte address = (byte)((function << 4) | clientId);
                byte[]? response = await exchange([0x11, device, feature, address, first, second],
                    (report, length) => length >= 7 && report[0] is 0x10 or 0x11 && report[1] == device
                        && ((report[2] == feature && report[3] == address)
                            || (report[2] is 0x8F or 0xFF && report[3] == feature && report[4] == address)));
                return response is not null && response[2] == feature ? response[4..] : null;
            }

            async Task<byte?> Feature(ushort number) =>
                (await Request(0, 0, (byte)(number >> 8), (byte)number))?[0];

            byte nameFeature = await Feature(0x0005) ?? 0;
            bool knownMouse = g705 && slot == 1;
            if (nameFeature == 0 && !knownMouse)
                continue;
            byte[]? kindResponse = nameFeature == 0 ? null : await Request(nameFeature, 2);
            DeviceKind? kind = kindResponse?[0] switch
            {
                0 or 1 or 2 => DeviceKind.Keyboard,
                3 or 7 or 8 => DeviceKind.Mouse,
                6 => DeviceKind.Headset,
                9 => DeviceKind.Gamepad,
                _ => knownMouse ? DeviceKind.Mouse : null
            };
            if (kind is null)
                continue;

            int nameLength = nameFeature == 0 || (g705 && kind == DeviceKind.Mouse) ? 0
                : Math.Min((await Request(nameFeature, 0))?[0] ?? 0, (byte)80);
            var nameBytes = new List<byte>();
            while (nameBytes.Count < nameLength)
            {
                var chunk = await Request(nameFeature, 1, (byte)nameBytes.Count);
                if (chunk is null)
                    break;
                nameBytes.AddRange(chunk.Take(nameLength - nameBytes.Count));
            }
            string name = Encoding.UTF8.GetString(nameBytes.ToArray()).Trim('\0', ' ');
            bool missingName = name.Length == 0 || nameBytes.Count != nameLength;
            if (missingName)
                name = $"Logitech · {WindowsDevices.KindName(kind.Value)} {slot}";

            bool mouse = kind == DeviceKind.Mouse;
            BatteryReading? reading = null;
            byte? unified = await Feature(0x1004);
            if (unified is > 0)
            {
                byte[]? capabilities = await Request(unified.Value, 0);
                if ((capabilities is not null || !mouse) && await Request(unified.Value, 1) is { } status)
                    reading = UnifiedBattery(status, capabilities, mouse);
            }

            // Feature index zero means unsupported. A lookup timeout does not, and
            // falling back at that point can replace an exact value with a coarse one.
            byte batteryFeature = unified ?? 0;
            if (reading is null && (!mouse || unified == 0)
                && await Feature(0x1000) is byte standard && standard != 0
                && await Request(standard, 0) is { } battery && battery[0] <= 100
                && !(mouse && battery is [0, 0, 0, ..]))
            {
                batteryFeature = standard;
                byte[]? capabilities = mouse ? await Request(standard, 1) : null;
                if (!mouse || capabilities is not null)
                    reading = StandardBattery(battery, capabilities);
            }

            if (mouse && reading is not null)
            {
                bool modern = unified is > 0;
                // Confirm a low percentage on the same slot and feature, including
                // the first scan when no baseline is available to the history filter.
                if (reading.Percent is <= 20)
                {
                    byte[]? check = await Request(batteryFeature, modern ? (byte)1 : (byte)0);
                    if (check is null || check is [0, 0, 0, ..] || check[2] > (modern ? 3 : 4)
                        || Math.Abs(check[0] - reading.Percent.Value) > 1)
                        reading = null;
                }
                if (reading is not null)
                    reading = reading with { Source = modern ? "Logitech HID++ 0x1004" : "Logitech HID++ 0x1000" };
            }

            if (nameFeature == 0 && reading is null)
                continue;
            string slotId = $"receiver:{id}:{slot}";
            string key = missingName ? $"anonymous:{slotId}" : $"{slotId}:{name}";
            devices.Add(new DeviceSample(key, name, kind.Value, "Logitech USB 2,4 ГГц",
                reading is null ? [] : [reading], Wireless: true, Receiver: ReceiverStatus.DeviceResponded)
                { LogitechSlot = slotId, MissingName = missingName });
            if (g705 && kind == DeviceKind.Mouse && reading is not null)
                break;
        }
        return devices.Count == 0 ? null : devices.ToArray();
    }

    private static BatteryReading? UnifiedBattery(byte[] status, byte[]? capabilities, bool mouse)
    {
        if (mouse && (status is [0, 0, 0, ..] || status[2] > 3))
            return null;

        var charging = LogitechCharging(status[2]);
        // The level flags and the state-of-charge field are independent in 0x1004.
        bool percentage = capabilities is null ? !mouse && status[0] > 0 : (capabilities[1] & 2) != 0;
        if (percentage && status[0] <= 100)
            return new("", status[0], Charging: charging);

        BatteryLevel? level = status[1] switch
        {
            8 => BatteryLevel.Full,
            4 => BatteryLevel.Medium,
            1 or 2 => BatteryLevel.Low,
            _ => charging == ChargingState.Full ? BatteryLevel.Full : null
        };
        return level.HasValue || charging != ChargingState.Unknown ? new("", Level: level, Charging: charging) : null;
    }

    private static BatteryReading? StandardBattery(byte[] battery, byte[]? capabilities)
    {
        if (battery[2] > 4)
            return null;
        ChargingState charging = battery[2] == 4 ? ChargingState.Charging : LogitechCharging(battery[2]);
        if (charging == ChargingState.Full)
            return new("", 100, Charging: charging);
        if (charging == ChargingState.Charging && battery[0] == 0)
            return new("", Charging: charging);

        // Battery Status 0x1000 exposes a level count and the mileage flag.
        // On level-only mice, values like 10, 30 and 90 represent bands.
        if (capabilities is not null && (capabilities[0] < 10 || (capabilities[1] & 2) == 0))
            return new("", Level: battery[0] switch
            {
                < 30 => BatteryLevel.Low,
                <= 80 => BatteryLevel.Medium,
                _ => BatteryLevel.Full
            }, Charging: charging);
        return new("", battery[0], Charging: charging);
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
        Func<string, string, CancellationToken, Task<DeviceSample[]?>> Read,
        string? Model = null, DeviceKind Kind = DeviceKind.Other, bool Wired = false)
    {
        public DeviceSample WithoutReading(string id) =>
            new($"windows:{id}:{Kind}", Model!, Kind, Wired ? "USB" : "USB 2,4 ГГц", [], Wireless: !Wired,
                Receiver: Wired ? ReceiverStatus.None : ReceiverStatus.ReceiverOnly);

        public bool Matches(UsbHidInterface usb) => usb.Vendor == Vendor && Products.Contains(usb.Product)
            && usb.UsagePage == Page && (Usage == null || usb.Usage == Usage);

        public string Selector(ushort product)
        {
            if (Usage is ushort usage)
                return HidDevice.GetDeviceSelector(Page, usage, Vendor, product);

            return WindowsDevices.HidInterfaces
                + FormattableString.Invariant($" AND System.DeviceInterface.Hid.UsagePage:={Page} AND System.DeviceInterface.Hid.VendorId:={Vendor} AND System.DeviceInterface.Hid.ProductId:={product}");
        }
    }
    private sealed record Endpoint(Receiver Receiver, string Path, Guid Container, bool G705 = false);
    private sealed record ProbeResult(Guid Container, DeviceSample[] Samples, Dictionary<string, ReceiverProbe> Probes);
}
