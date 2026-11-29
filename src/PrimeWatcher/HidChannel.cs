using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace PrimeWatcher;

internal sealed class HidChannel : IDisposable
{
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint ShareReadWrite = 3;
    private const uint OpenExisting = 3;
    private const uint Overlapped = 0x40000000;

    private readonly string path;
    private readonly FileStream stream;
    private readonly int outputLength;
    private readonly int featureLength;
    public int InputLength { get; }

    private HidChannel(string path, SafeFileHandle handle, HidCaps caps, FileAccess access)
    {
        this.path = path;
        stream = new FileStream(handle, access, bufferSize: 0, isAsync: true);
        InputLength = caps.InputReportByteLength;
        outputLength = caps.OutputReportByteLength;
        featureLength = caps.FeatureReportByteLength;
    }

    public static HidChannel? Open(string path, int? outputLength = null)
    {
        bool canWrite = outputLength.HasValue;
        uint access = canWrite ? GenericRead | GenericWrite : GenericRead;
        SafeFileHandle handle = CreateFile(path, access, ShareReadWrite, IntPtr.Zero, OpenExisting, Overlapped, IntPtr.Zero);
        try
        {
            if (handle.IsInvalid || !HidD_GetPreparsedData(handle, out IntPtr data))
                return null;
            try
            {
                if (HidP_GetCaps(data, out HidCaps caps) != 0x00110000
                    || caps.InputReportByteLength == 0
                    || (canWrite && (caps.InputReportByteLength > 256 || caps.OutputReportByteLength != outputLength)))
                    return null;
                var channel = new HidChannel(path, handle, caps, canWrite ? FileAccess.ReadWrite : FileAccess.Read);
                handle = null!;
                return channel;
            }
            finally
            {
                HidD_FreePreparsedData(data);
            }
        }
        finally
        {
            handle?.Dispose();
        }
    }

    public ValueTask<int> ReadAsync(Memory<byte> report, CancellationToken cancellation) =>
        stream.ReadAsync(report, cancellation);

    public void RequestFeature(byte reportId)
    {
        if (featureLength == 0)
            return;

        // Feature requests are synchronous and use a handle separate from the overlapped input stream.
        using var handle = CreateFile(path, GenericRead, ShareReadWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (!handle.IsInvalid)
        {
            var report = new byte[featureLength];
            report[0] = reportId;
            HidD_GetFeature(handle, report, (uint)report.Length);
        }
    }

    public async Task<byte[]?> ExchangeAsync(byte[] command, Func<byte[], int, bool> matches,
        TimeSpan timeout, CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(timeout);
        var output = new byte[outputLength];
        command.CopyTo(output, 0);
        var input = new byte[InputLength];
        try
        {
            await stream.WriteAsync(output, deadline.Token);
            while (true)
            {
                int length = await ReadAsync(input, deadline.Token);
                if (length == 0)
                    return null;
                if (matches(input, length))
                    return input[..length];
            }
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            return null;
        }
    }

    public void Dispose() => stream.Dispose();

    [StructLayout(LayoutKind.Sequential)]
    private struct HidCaps
    {
        public ushort Usage, UsagePage, InputReportByteLength, OutputReportByteLength, FeatureReportByteLength;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)]
        public ushort[] Reserved;
        public ushort NumberLinkCollectionNodes, NumberInputButtonCaps, NumberInputValueCaps, NumberInputDataIndices;
        public ushort NumberOutputButtonCaps, NumberOutputValueCaps, NumberOutputDataIndices;
        public ushort NumberFeatureButtonCaps, NumberFeatureValueCaps, NumberFeatureDataIndices;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("hid.dll")]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool HidD_GetPreparsedData(SafeFileHandle device, out IntPtr data);

    [DllImport("hid.dll")]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool HidD_FreePreparsedData(IntPtr data);

    [DllImport("hid.dll")]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool HidD_GetFeature(SafeFileHandle device, [In, Out] byte[] report, uint length);

    [DllImport("hid.dll")]
    private static extern int HidP_GetCaps(IntPtr data, out HidCaps caps);
}
