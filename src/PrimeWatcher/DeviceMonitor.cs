using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace PrimeWatcher;

internal sealed record MonitorUpdate(IReadOnlyList<DeviceState> Devices, IReadOnlyList<UsbInterfaceDiagnostic> Usb,
    IReadOnlyList<BatteryTimelineSeries> Timeline, bool Manual, bool Complete, CancellationToken Token);

internal interface IDeviceSource : IDisposable
{
    bool MouseWaiting { get; }
    void StartWatching();
    Task<DeviceScan> ScanAsync(CancellationToken cancellation, bool dualSenseCompatibility,
        bool manual, bool rediscover, Action<DeviceSample[]> progress, bool mouseMoved);
}

internal sealed class DeviceMonitor : IDisposable
{
    private readonly BatteryHistoryStore historyStore;
    private DeviceHistory history;
    private readonly BatteryTimeline timeline;
    private readonly CancellationTokenSource lifetime = new();
    private readonly SemaphoreSlim refresh = new(0, 1);
    private readonly IDeviceSource devices;
    private readonly UsbSession usbSession = new();
    private volatile bool dualSenseCompatibility;
    private readonly object sync = new();
    private CancellationTokenSource? active;
    private bool manualRefresh, rediscover = true;

    public event Action<MonitorUpdate>? Changed;
    public event Action? ManualRefreshFailed;
    public bool StorageError => historyStore.WriteFailed || timeline.WriteFailed;
    public IReadOnlyList<DeviceState> SavedDevices { get; }
    public IReadOnlyList<BatteryTimelineSeries> SavedTimeline => timeline.Snapshot;

    public DeviceMonitor() : this(AppSettings.DirectoryPath, (refresh, signal) => new WindowsDevices(refresh, signal)) { }

    internal DeviceMonitor(string directory, Func<Action, Action, IDeviceSource> createSource)
    {
        historyStore = new(Path.Combine(directory, "battery-history.json"));
        SavedDevices = historyStore.Load();
        history = new DeviceHistory(SavedDevices);
        timeline = new BatteryTimeline(Path.Combine(directory, "charge-timeline.json"), DateTimeOffset.UtcNow);
        devices = createSource(RequestRefresh, Signal);
    }

    public void Start() => _ = Task.Run(RunAsync);

    public void SetDualSenseCompatibility(bool enabled)
    {
        dualSenseCompatibility = enabled;
        RequestRefresh();
    }

    public void RequestManualRefresh() => Invalidate(manual: true);
    public void RequestRefresh() => Invalidate(manual: false);

    private void Invalidate(bool manual)
    {
        lock (sync)
        {
            manualRefresh |= manual;
            rediscover = true;
            if (active is not null)
                _ = active.CancelAsync();
            Signal();
        }
    }

    private void Signal()
    {
        if (lifetime.IsCancellationRequested)
            return;
        try { refresh.Release(); }
        catch (SemaphoreFullException) { }
    }

    private async Task WaitAsync(System.Drawing.Point position, bool moved)
    {
        // An idle mouse can wake and fall asleep between the normal 15-second ticks.
        // Look only at the pointer position, and only while a mouse isn't replying.
        if (!devices.MouseWaiting)
        {
            await refresh.WaitAsync(TimeSpan.FromSeconds(15), lifetime.Token);
            return;
        }
        // A second pointing device may be moving while the receiver stays silent.
        // Limit consecutive motion-triggered retries, keeping the first wake fast.
        for (int i = 1; i <= 15; i++)
            if (await refresh.WaitAsync(TimeSpan.FromSeconds(1), lifetime.Token)
                || ((!moved || i >= 4) && System.Windows.Forms.Cursor.Position != position))
                return;
    }

    private async Task RunAsync()
    {
        try
        {
            devices.StartWatching();
            var previousPosition = System.Windows.Forms.Cursor.Position;
            IReadOnlyList<UsbInterfaceDiagnostic> usb = [];
            while (!lifetime.IsCancellationRequested)
            {
                bool manual, force;
                using var cycle = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                lock (sync)
                {
                    refresh.Wait(0);
                    active = cycle;
                    manual = manualRefresh;
                    force = rediscover;
                    manualRefresh = rediscover = false;
                }
                var token = cycle.Token;
                bool published = false, moved = false;
                try
                {
                    historyStore.RestoreIfNeeded(history);
                    var position = System.Windows.Forms.Cursor.Position;
                    moved = position != previousPosition;
                    var scan = new DeviceHistory.Scan(history, !moved);
                    void Progress(DeviceSample[] batch)
                    {
                        token.ThrowIfCancellationRequested();
                        var preview = scan.Publish(batch, DateTimeOffset.UtcNow);
                        published = true;
                        Changed?.Invoke(new(preview, usb, timeline.Snapshot, manual, false, token));
                    }

                    var snapshot = await devices.ScanAsync(token, dualSenseCompatibility, manual, force, Progress,
                        mouseMoved: moved);
                    var now = DateTimeOffset.UtcNow;
                    var current = scan.Complete(snapshot.Devices, now);
                    lock (sync)
                    {
                        token.ThrowIfCancellationRequested();
                        history = scan.History;
                        previousPosition = position;
                        active = null;
                    }
                    usb = usbSession.Update(snapshot.UsbInterfaces, current, now);
                    historyStore.Save(current, now);
                    // Only a completed scan can disconnect a track or create a history gap.
                    timeline.Record(current.Where(state => state.Connected).Select(state => state.Device), now);
                    Changed?.Invoke(new(current, usb, timeline.Snapshot, manual, true, token));
                }
                catch (Exception ex) when (!lifetime.IsCancellationRequested)
                {
                    if (token.IsCancellationRequested)
                    {
                        lock (sync) manualRefresh |= manual;
                    }
                    else
                    {
                        if (published)
                            Changed?.Invoke(new(history.Snapshot(), usb, timeline.Snapshot, false, false, token));
                        if (manual)
                            ManualRefreshFailed?.Invoke();
                        AppLog.Write("Опрос устройств", ex);
                    }
                }
                finally
                {
                    lock (sync) active = null;
                }

                await WaitAsync(previousPosition, moved);
                bool debounce;
                lock (sync) debounce = rediscover && !manualRefresh;
                if (debounce)
                    await Task.Delay(150, lifetime.Token);
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            AppLog.Write("Мониторинг устройств", ex);
        }
        finally
        {
            try { devices.Dispose(); }
            catch (Exception ex) { AppLog.Write("Остановка мониторинга устройств", ex); }
        }
    }

    public void Dispose() => lifetime.Cancel();
}
