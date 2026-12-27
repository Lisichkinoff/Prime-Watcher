using System;
using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace PrimeWatcher;

// Synchronous HID feature calls can outlive cancellation. Keep ownership of the handle
// on the worker, and prevent another poll of that path until the worker has exited.
internal static class HidPoll
{
    private static readonly ConcurrentDictionary<string, byte> Active = new(StringComparer.OrdinalIgnoreCase);

    internal static async Task<T?> RunAsync<T>(string path, Func<CancellationToken, Task<T?>> read,
        TimeSpan timeout, CancellationToken cancellation) where T : class
    {
        if (!Active.TryAdd(path, 0))
            throw new TimeoutException("Предыдущий опрос HID ещё не завершён.");

        var task = Task.Run(async () =>
        {
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                deadline.CancelAfter(timeout);
                deadline.Token.ThrowIfCancellationRequested();
                return await read(deadline.Token);
            }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
            {
                throw new TimeoutException("Истекло время опроса HID.");
            }
            finally
            {
                Active.TryRemove(path, out _);
            }
        });
        // A driver may fail after the caller has already timed out.
        _ = task.ContinueWith(t => System.Diagnostics.Trace.WriteLine(t.Exception),
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
        return await task.WaitAsync(timeout, cancellation);
    }
}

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
    private readonly bool allowFeature;
    public int InputLength { get; }
    public bool ReceivedReport { get; private set; }

    private HidChannel(string path, SafeFileHandle handle, HidCaps caps, FileAccess access, bool allowFeature)
    {
        this.path = path;
        stream = new FileStream(handle, access, bufferSize: 0, isAsync: true);
        InputLength = caps.InputReportByteLength;
        outputLength = caps.OutputReportByteLength;
        featureLength = caps.FeatureReportByteLength;
        this.allowFeature = allowFeature;
    }

    public static HidChannel? Open(string path, int? outputLength = null, bool allowFeature = false)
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
                    || (canWrite && (caps.InputReportByteLength > 256 || (caps.OutputReportByteLength != outputLength
                        && !(allowFeature && caps.FeatureReportByteLength == outputLength)))))
                    return null;
                var channel = new HidChannel(path, handle, caps, canWrite ? FileAccess.ReadWrite : FileAccess.Read,
                    allowFeature && caps.FeatureReportByteLength == outputLength);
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
        var output = new byte[allowFeature ? featureLength : outputLength];
        command.CopyTo(output, 0);
        var input = new byte[InputLength];
        try
        {
            await SendAsync(output, deadline.Token);
            while (true)
            {
                int length = await ReadAsync(input, deadline.Token);
                if (length == 0)
                    return null;
                ReceivedReport = true;
                if (matches(input, length))
                    return input[..length];
            }
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            return null;
        }
    }

    private async Task SendAsync(byte[] output, CancellationToken cancellation)
    {
        if (outputLength == output.Length)
        {
            try
            {
                await stream.WriteAsync(output, cancellation);
                return;
            }
            // Some Cloud III receivers expose their read queries only as HID feature reports.
            catch (IOException ex) when (allowFeature && (ex.HResult & 0xFFFF) == 1) { }
        }
        cancellation.ThrowIfCancellationRequested();
        using var handle = CreateFile(path, GenericRead | GenericWrite, ShareReadWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (!allowFeature || handle.IsInvalid || !HidD_SetFeature(handle, output, (uint)output.Length))
            throw new IOException("HID feature request failed.");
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
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool HidD_SetFeature(SafeFileHandle device, [In] byte[] report, uint length);

    [DllImport("hid.dll")]
    private static extern int HidP_GetCaps(IntPtr data, out HidCaps caps);
}
