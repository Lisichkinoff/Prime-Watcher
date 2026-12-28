using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace PrimeWatcher;

internal sealed class DeviceMonitor : IDisposable
{
    private readonly BatteryHistoryStore historyStore = new(Path.Combine(AppSettings.DirectoryPath, "battery-history.json"));
    private readonly DeviceHistory history;
    private readonly BatteryTimeline timeline;
    private readonly CancellationTokenSource lifetime = new();
    private readonly SemaphoreSlim refresh = new(0, 1);
    private readonly WindowsDevices devices;
    private readonly UsbSession usbSession = new();
    private volatile bool dualSenseCompatibility;
    private int manualRefresh;

    public event Action<IReadOnlyList<DeviceState>, IReadOnlyList<UsbInterfaceDiagnostic>,
        IReadOnlyList<BatteryTimelineSeries>, bool>? Changed;
    public event Action? ManualRefreshFailed;
    public bool StorageError => historyStore.WriteFailed || timeline.WriteFailed;
    public IReadOnlyList<DeviceState> SavedDevices { get; }
    public IReadOnlyList<BatteryTimelineSeries> SavedTimeline => timeline.Snapshot;

    public DeviceMonitor()
    {
        SavedDevices = historyStore.Load();
        history = new DeviceHistory(SavedDevices);
        timeline = new BatteryTimeline(Path.Combine(AppSettings.DirectoryPath, "charge-timeline.json"), DateTimeOffset.UtcNow);
        devices = new WindowsDevices(RequestRefresh);
    }

    public void Start() => _ = Task.Run(RunAsync);

    public void SetDualSenseCompatibility(bool enabled)
    {
        dualSenseCompatibility = enabled;
        RequestRefresh();
    }

    public void RequestManualRefresh()
    {
        Interlocked.Exchange(ref manualRefresh, 1);
        RequestRefresh();
    }

    public void RequestRefresh()
    {
        if (lifetime.IsCancellationRequested)
            return;
        try { refresh.Release(); }
        catch (SemaphoreFullException) { }
    }

    private async Task RunAsync()
    {
        try
        {
            devices.StartWatching();
            var previousPosition = System.Windows.Forms.Cursor.Position;
            while (!lifetime.IsCancellationRequested)
            {
                bool manual = Interlocked.Exchange(ref manualRefresh, 0) != 0;
                try
                {
                    var snapshot = await devices.ScanAsync(lifetime.Token, dualSenseCompatibility, manual);
                    lifetime.Token.ThrowIfCancellationRequested();
                    var now = DateTimeOffset.UtcNow;
                    var position = System.Windows.Forms.Cursor.Position;
                    historyStore.RestoreIfNeeded(history);
                    var current = history.Update(snapshot.Devices, now, mouseStill: position == previousPosition);
                    previousPosition = position;
                    historyStore.Save(current);
                    timeline.Record(current.Where(state => state.Connected).Select(state => state.Device), now);
                    var usb = usbSession.Update(snapshot.UsbInterfaces, current, now);
                    Changed?.Invoke(current, usb, timeline.Snapshot, manual);
                }
                catch (Exception ex) when (!lifetime.IsCancellationRequested)
                {
                    if (manual)
                        ManualRefreshFailed?.Invoke();
                    AppLog.Write("Опрос устройств", ex);
                }

                await refresh.WaitAsync(TimeSpan.FromSeconds(15), lifetime.Token);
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
