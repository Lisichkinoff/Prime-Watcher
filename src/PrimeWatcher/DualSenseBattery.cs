using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace PrimeWatcher;

internal sealed record DualSenseBattery(string Path, string Name, bool IsBluetooth)
{
    private const string UsbSony = "VID_054C&PID_";
    private const string BluetoothSony = "VID&0002054C_PID&";

    public static DualSenseBattery? FromPath(string path)
    {
        int index = path.IndexOf(BluetoothSony, StringComparison.OrdinalIgnoreCase);
        bool bluetooth = index >= 0;
        if (!bluetooth)
            index = path.IndexOf(UsbSony, StringComparison.OrdinalIgnoreCase);
        if (index < 0)
            return null;

        var suffix = path.AsSpan(index + (bluetooth ? BluetoothSony.Length : UsbSony.Length));
        if (suffix.Length < 4 || (suffix.Length > 4 && suffix[4] is not ('&' or '#' or '\\')))
            return null;

        var product = suffix[..4];
        if (product.Equals("0CE6", StringComparison.OrdinalIgnoreCase))
            return new(path, "DualSense", bluetooth);
        if (product.Equals("0DF2", StringComparison.OrdinalIgnoreCase))
            return new(path, "DualSense Edge", bluetooth);
        return null;
    }

    public async Task<BatteryReading?> ReadAsync(bool compatibilityMode, CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromMilliseconds(750));
        try
        {
            using var channel = HidChannel.Open(Path);
            if (channel is null)
                return null;

            var report = new byte[channel.InputLength];
            bool requested = false;
            while (true)
            {
                int length = await channel.ReadAsync(report, deadline.Token);
                if (length == 0)
                    return null;
                if (BatteryStatus(report.AsSpan(0, length), IsBluetooth) is byte status)
                    return DecodeReading(status);

                if (IsBluetooth && report[0] == 0x01 && !requested)
                {
                    if (compatibilityMode)
                        return null;
                    // The basic Bluetooth report omits the battery. Reading calibration enables report 0x31.
                    deadline.Token.ThrowIfCancellationRequested();
                    requested = true;
                    channel.RequestFeature(0x05);
                }
            }
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            cancellation.ThrowIfCancellationRequested();
            Trace.WriteLine(ex);
        }
        return null;
    }

    internal static byte? BatteryStatus(ReadOnlySpan<byte> report, bool isBluetooth)
    {
        // Windows can pad a short report to the longest input report in the HID collection.
        if (isBluetooth)
            return report.Length >= 78 && report[0] == 0x31 ? report[54] : null;
        return report.Length >= 64 && report[0] == 0x01 ? report[53] : null;
    }

    internal static BatteryReading? DecodeReading(byte status)
    {
        if (BatteryPercent(status) is not int percent)
            return null;
        ChargingState charging = (status >> 4) switch
        {
            1 => ChargingState.Charging,
            2 => ChargingState.Full,
            _ => ChargingState.Unknown
        };
        return new BatteryReading("", percent, Charging: charging, IsTenPercentRange: percent < 100);
    }

    internal static int? BatteryPercent(byte status)
    {
        // HID levels 0..9 mean 0–9%, 10–19%, …, 90–99%. Use midpoints for the strip, graph and threshold.
        int level = status & 0x0F;
        return (status >> 4) switch
        {
            0 or 1 when level <= 10 => Math.Min(level * 10 + 5, 100),
            2 when level != 0x0C => 100,
            _ => null
        };
    }
}
