using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.Devices.HumanInterfaceDevice;

namespace PrimeWatcher;

internal static partial class ReceiverBatteries
{
    private static readonly ushort[] LogitechReceivers =
        [0xC52B, 0xC532, 0xC534, 0xC539, 0xC53A, 0xC53D, 0xC53F, 0xC541, 0xC545, 0xC547, 0xC548, 0xC54D];
    private static readonly Receiver[] Receivers =
    [
        new("HyperX", 0x01C0, 1, 0x03F0, [0x02CC, 0x06BE], ReadHyperXAsync, "HyperX Cloud III S Wireless", DeviceKind.Headset),
        new("HyperX Cloud III", 0xFF13, 1, 0x03F0, [0x05B7, 0x0C9D, 0x0FCC], ReadCloudIIIAsync, "HyperX Cloud III Wireless", DeviceKind.Headset),
        new("ASUS ROG Delta II", 0xFF00, null, 0x0B05, [0x1AFA], ReadAsusDeltaIIAsync, "ASUS ROG Delta II", DeviceKind.Headset),
        CompX(0xF506, "VGN Dragonfly F1", wired: true),
        CompX(0xF503, "VGN 2.4G Mouse"),
        CompX(0xF58C, "VXE R1 Pro Max", wired: true),
        CompX(0xF58A, "VXE R1 Pro Max"),
        new("VIA", 0xFF60, 0x61, 0x36B0, [0x3002], ReadViaKeyboardAsync, "Клавиатура 2,4 ГГц", DeviceKind.Keyboard, ReportsCharging: false),
        Sonix(0x36B0, 0x3035, "CIDOO QK61"),
        Sonix(0x36B0, 0x3122, "CIDOO QK104 Pro"),
        Sonix(0x342D, 0xE489, "EPOMAKER Galaxy100", interfaceNumber: 2),
        Sonix(0x342D, 0xE479, "EPOMAKER P75"),
        Sonix(0x342D, 0xE485, "Royal Kludge R75"),
        Sonix(0x19F5, 0x3245, "NuPhy Air75 V2"),
        Sonix(0x19F5, 0x32F5, "NuPhy Halo75 V2"),
        // Windows puts HID++ long reports (0x11, 20 bytes) on usage 2.
        new("Logitech HID++", 0xFF00, 2, 0x046D, LogitechReceivers, ReadLogitechAsync),
        new("Logitech HID++", 0xFF00, 1, 0x046D, [0xC52B, 0xC532, 0xC534, 0xC548], ReadLogitechAsync)
    ];

    private static Receiver CompX(ushort product, string model, bool wired = false) =>
        new("CompX", 0xFF02, 2, 0x3554, [product], ReadCompXAsync, model, DeviceKind.Mouse, Wired: wired);

    private static Receiver Sonix(ushort vendor, ushort product, string model, int? interfaceNumber = null) =>
        new("SONiX", 0xFF60, 0x61, vendor, [product], ReadSonixAsync, model, DeviceKind.Keyboard,
            ReportsCharging: false, InterfaceNumber: interfaceNumber);

    internal static Receiver? ProfileFor(UsbHidInterface usb) => Receivers.FirstOrDefault(r => r.Matches(usb));

    internal static string? ProtocolForInterface(UsbHidInterface usb) => ProfileFor(usb)?.Protocol;

    internal static string? CatalogModel(UsbHidInterface usb) => (usb.Vendor, usb.Product) switch
    {
        (0x36B0, 0x30CC) => "CIDOO QK75",
        (0x046D, 0xC547) when IsG705(usb) => "Logitech G705",
        _ => Receivers.FirstOrDefault(r => r.Vendor == usb.Vendor && r.Products.Contains(usb.Product))?.Model
    };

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

    internal sealed record Receiver(string Protocol, ushort Page, ushort? Usage, ushort Vendor, ushort[] Products,
        Func<Receiver, string, string, CancellationToken, Task<DeviceSample[]?>> Read,
        string? Model = null, DeviceKind Kind = DeviceKind.Other, bool Wired = false,
        bool ReportsCharging = true, int? InterfaceNumber = null)
    {
        public Task<DeviceSample[]?> ReadAsync(string path, string id, CancellationToken cancellation) =>
            Read(this, path, id, cancellation);

        public DeviceSample Sample(string id, BatteryReading? reading = null) =>
            new($"windows:{id}:{Kind}", Model!, Kind, Wired ? "USB" : "USB 2,4 ГГц",
                reading is null ? [] : [reading], Wireless: !Wired,
                Receiver: !Wired && reading is null ? ReceiverStatus.ReceiverOnly : ReceiverStatus.None)
            {
                CatalogModel = Model,
                AllowWindowsBatteryFallback = ReportsCharging && (Wired || reading is not null)
            };

        public bool Matches(UsbHidInterface usb) => usb.Vendor == Vendor && Products.Contains(usb.Product)
            && (InterfaceNumber is null || InterfaceNumber == usb.InterfaceNumber)
            && usb.UsagePage == Page && (Usage == null || usb.Usage == Usage);

        public bool MatchesInstance(string instance) =>
            UsbHidInterface.FromInstance("", instance, "", Page, Usage) is { } usb && Matches(usb);

        public string Selector(ushort product)
        {
            if (Usage is ushort usage)
                return HidDevice.GetDeviceSelector(Page, usage, Vendor, product);

            return WindowsDevices.HidInterfaces
                + FormattableString.Invariant($" AND System.DeviceInterface.Hid.UsagePage:={Page} AND System.DeviceInterface.Hid.VendorId:={Vendor} AND System.DeviceInterface.Hid.ProductId:={product}");
        }
    }
}
