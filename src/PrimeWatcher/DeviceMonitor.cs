using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace PrimeWatcher;

internal sealed class DeviceMonitor : IDisposable
{
    private readonly BatteryHistoryStore historyStore = new(Path.Combine(AppSettings.DirectoryPath, "battery-history.json"));
    private readonly DeviceHistory history;
    private readonly CancellationTokenSource lifetime = new();
    private readonly SemaphoreSlim refresh = new(0, 1);
    private readonly WindowsDevices devices;
    private volatile bool dualSenseCompatibility;

    public event Action<IReadOnlyList<DeviceState>, IReadOnlyList<UsbInterfaceDiagnostic>>? Changed;
    public IReadOnlyList<DeviceState> SavedDevices { get; }

    public DeviceMonitor()
    {
        SavedDevices = historyStore.Load();
        history = new DeviceHistory(SavedDevices);
        devices = new WindowsDevices(RequestRefresh);
    }

    public void Start() => _ = Task.Run(RunAsync);

    public void SetDualSenseCompatibility(bool enabled)
    {
        dualSenseCompatibility = enabled;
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
            while (!lifetime.IsCancellationRequested)
            {
                try
                {
                    var snapshot = await devices.ScanAsync(lifetime.Token, dualSenseCompatibility);
                    var current = history.Update(snapshot.Devices, DateTimeOffset.Now);
                    historyStore.Save(current);
                    Changed?.Invoke(current, snapshot.UsbInterfaces);
                }
                catch (Exception ex) when (!lifetime.IsCancellationRequested)
                {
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
