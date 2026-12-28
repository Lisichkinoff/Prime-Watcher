using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.Win32;

namespace PrimeWatcher;

internal sealed record AppSettings(bool AutoStart = true, bool TrayGuideSeen = false, string? PinnedDevice = null)
{
    public PanelTheme Theme { get; init; } = PanelTheme.Dark;
    public bool ShowTaskbarIndicators { get; init; } = true;
    public bool TaskbarShowOverFullscreen { get; init; } = true;
    public bool TaskbarOnlyWithCharge { get; init; }
    public bool TaskbarOnePerKind { get; init; }
    public bool TaskbarShowValues { get; init; } = true;
    public DeviceKind[] TaskbarHiddenKinds { get; init; } = [];
    public string[] TaskbarHiddenDevices { get; init; } = [];
    public string[] TaskbarDeviceOrder { get; init; } = [];
    public int TaskbarLowCharge { get; init; } = 15;
    public IndicatorOptions Indicators { get; init; } = new();
    public Dictionary<string, DeviceSettings> PerDevice { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public IndicatorPosition? TaskbarPosition { get; init; }
    public string? TaskbarMonitor { get; init; }
    public bool DualSenseCompatibilityMode { get; init; }
    public bool NotificationsEnabled { get; init; } = true;
    public bool QuietFullscreen { get; init; } = true;
    public bool UpdateNotifications { get; init; } = true;

    public bool IsTaskbarKindEnabled(DeviceKind kind) => kind != DeviceKind.Other && !TaskbarHiddenKinds.Contains(kind);
    public bool IsTaskbarDeviceEnabled(string id) => !TaskbarHiddenDevices.Contains(id, StringComparer.OrdinalIgnoreCase);
    public string DeviceName(DeviceSample device) => PerDevice.GetValueOrDefault(device.Id)?.Name ?? device.Name;
    public int LowChargeFor(DeviceSample device) => PerDevice.GetValueOrDefault(device.Id)?.LowCharge ?? TaskbarLowCharge;

    public int TaskbarOrderIndex(string id)
    {
        int index = Array.FindIndex(TaskbarDeviceOrder, ordered => string.Equals(ordered, id, StringComparison.OrdinalIgnoreCase));
        return index < 0 ? int.MaxValue : index;
    }

    public AppSettings MoveTaskbarDevice(IReadOnlyList<string> devices, string id, int direction)
    {
        var visible = devices.ToList();
        int index = visible.FindIndex(device => string.Equals(device, id, StringComparison.OrdinalIgnoreCase));
        int next = index + direction;
        if (index < 0 || next < 0 || next >= visible.Count)
            return this;

        var order = TaskbarDeviceOrder.Concat(visible).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        int first = order.FindIndex(device => string.Equals(device, visible[index], StringComparison.OrdinalIgnoreCase));
        int second = order.FindIndex(device => string.Equals(device, visible[next], StringComparison.OrdinalIgnoreCase));
        (order[first], order[second]) = (order[second], order[first]);
        return this with { TaskbarDeviceOrder = order.ToArray() };
    }

    public AppSettings WithDeviceSettings(string id, DeviceSettings value)
    {
        var updated = new Dictionary<string, DeviceSettings>(PerDevice, StringComparer.OrdinalIgnoreCase);
        if (value == new DeviceSettings(null, null))
            updated.Remove(id);
        else
            updated[id] = value;
        return this with { PerDevice = updated };
    }

    public IEnumerable<DeviceState> GetTaskbarDevices(IEnumerable<DeviceState> devices)
    {
        var candidates = devices.Where(device => (device.Connected && device.Device.CanAppearOnTaskbar
                || device.KeepLastChargeVisible)
            && IsTaskbarKindEnabled(device.Device.Kind) && IsTaskbarDeviceEnabled(device.Device.Id)
            && (!TaskbarOnlyWithCharge || device.DisplayReadings.Count > 0));
        return TaskbarOnePerKind ? candidates.GroupBy(device => device.Device.Kind).Select(group => group
                .OrderBy(device => TaskbarOrderIndex(device.Device.Id))
                .ThenByDescending(device => string.Equals(device.Device.Id, PinnedDevice, StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(device => device.HasCurrentReading)
                .ThenByDescending(device => device.IsCharging)
                .ThenByDescending(device => device.DisplayReadings.Count > 0)
                .ThenByDescending(device => device.Connected).First())
            : candidates;
    }

    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "PrimeWatcher";
    internal static readonly string DirectoryPath =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PrimeWatcherSettings");
    private static readonly string SettingsFile = Path.Combine(DirectoryPath, "settings.json");

    public static bool ReadCompatibilityMode()
    {
        try { return JsonStorage.Read<AppSettings>(SettingsFile)?.DualSenseCompatibilityMode == true; }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            Trace.WriteLine(ex);
            return false;
        }
    }

    internal static AppSettings? TryLoad(out bool damaged, string? path = null)
    {
        damaged = false;
        try
        {
            var saved = JsonStorage.Load<AppSettings>(path ?? SettingsFile, out damaged);
            return saved?.Normalize() ?? new(AutoStart: !damaged);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            Trace.WriteLine(ex);
            return null;
        }
    }

    public AppSettings ForConnections(IReadOnlyList<DeviceState> devices)
    {
        bool Keep(string id) => DeviceSample.IsStableId(id) || devices.Any(d => d.Connected
            && string.Equals(d.Device.Id, id, StringComparison.OrdinalIgnoreCase));
        if ((PinnedDevice is null || Keep(PinnedDevice)) && TaskbarHiddenDevices.All(Keep))
            return this;
        return this with
        {
            PinnedDevice = PinnedDevice is { } id && Keep(id) ? id : null,
            TaskbarHiddenDevices = TaskbarHiddenDevices.Where(Keep).ToArray()
        };
    }

    internal AppSettings Normalize()
    {
        var perDevice = new Dictionary<string, DeviceSettings>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, value) in PerDevice ?? [])
            if (value is not null && DeviceSample.IsStableId(id))
                perDevice[id] = value with
                {
                    Name = string.IsNullOrWhiteSpace(value.Name) ? null : value.Name.Trim(),
                    LowCharge = value.LowCharge is int charge ? Math.Clamp(charge, 0, 100) : null,
                    Alerts = value.Alerts is { } alerts ? alerts with
                    {
                        Target = alerts.Target is 80 or 90 or 100 ? alerts.Target : 100
                    } : null
                };
        return this with
        {
            Theme = Enum.IsDefined(Theme) ? Theme : PanelTheme.Dark,
            TaskbarHiddenKinds = TaskbarHiddenKinds ?? [],
            PinnedDevice = PinnedDevice is { } pin && DeviceSample.IsStableId(pin) ? pin : null,
            TaskbarHiddenDevices = (TaskbarHiddenDevices ?? []).Where(id => !string.IsNullOrWhiteSpace(id)
                && DeviceSample.IsStableId(id)).ToArray(),
            TaskbarDeviceOrder = (TaskbarDeviceOrder ?? []).Where(id => !string.IsNullOrWhiteSpace(id) && DeviceSample.IsStableId(id))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            TaskbarLowCharge = Math.Clamp(TaskbarLowCharge, 0, 100),
            Indicators = (Indicators ?? new()).Normalize(),
            PerDevice = perDevice
        };
    }

    public void Save(bool backup = true, string? path = null) =>
        JsonStorage.Write(path ?? SettingsFile, Normalize(), backup);

    public static void RegisterAutoStart(bool enabled)
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
        if (!enabled)
        {
            key?.DeleteValue(RunValue, throwOnMissingValue: false);
            return;
        }

        string executable = Environment.ProcessPath ?? throw new InvalidOperationException("Application path is unavailable.");
        using RegistryKey target = Registry.CurrentUser.CreateSubKey(RunKey);
        target.SetValue(RunValue, $"\"{executable}\"");
    }
}

// Positions saved before monitor selection was added use absolute screen coordinates.
internal sealed record IndicatorPosition(int X, int Y, string? Monitor = null);
internal sealed record DeviceSettings(string? Name, int? LowCharge, AlertOptions? Alerts = null, bool Hidden = false);
internal sealed record AlertOptions(bool Enabled = true, bool Low = true, bool Steps = false,
    bool OneHour = false, bool Charged = true, int Target = 100);
