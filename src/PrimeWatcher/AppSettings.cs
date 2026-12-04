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
    public bool ShowTaskbarIndicators { get; init; } = true;
    public bool TaskbarShowOverFullscreen { get; init; } = true;
    public bool TaskbarOnlyWithCharge { get; init; }
    public bool TaskbarOnePerKind { get; init; }
    public bool TaskbarShowValues { get; init; } = true;
    public DeviceKind[] TaskbarHiddenKinds { get; init; } = [];
    public string[] TaskbarHiddenDevices { get; init; } = [];
    public int TaskbarLowCharge { get; init; } = 15;
    public Dictionary<string, DeviceSettings> PerDevice { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public IndicatorPosition? TaskbarPosition { get; init; }
    public string? TaskbarMonitor { get; init; }
    public bool DualSenseCompatibilityMode { get; init; }

    public bool IsTaskbarKindEnabled(DeviceKind kind) => kind != DeviceKind.Other && !TaskbarHiddenKinds.Contains(kind);
    public bool IsTaskbarDeviceEnabled(string id) => !TaskbarHiddenDevices.Contains(id, StringComparer.OrdinalIgnoreCase);
    public string DeviceName(DeviceSample device) => PerDevice.GetValueOrDefault(device.Id)?.Name ?? device.Name;
    public int LowChargeFor(DeviceSample device) => PerDevice.GetValueOrDefault(device.Id)?.LowCharge ?? TaskbarLowCharge;

    public AppSettings WithDeviceSettings(string id, DeviceSettings value)
    {
        var updated = new Dictionary<string, DeviceSettings>(PerDevice, StringComparer.OrdinalIgnoreCase);
        if (value is { Name: null, LowCharge: null })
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
                .OrderByDescending(device => string.Equals(device.Device.Id, PinnedDevice, StringComparison.OrdinalIgnoreCase))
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

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsFile) && JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(SettingsFile)) is { } saved)
            {
                var perDevice = new Dictionary<string, DeviceSettings>(StringComparer.OrdinalIgnoreCase);
                foreach (var (id, value) in saved.PerDevice ?? [])
                    if (value is not null)
                        perDevice[id] = value with
                        {
                            Name = string.IsNullOrWhiteSpace(value.Name) ? null : value.Name.Trim(),
                            LowCharge = value.LowCharge is int charge ? Math.Clamp(charge, 0, 100) : null
                        };
                return saved with
                {
                    TaskbarHiddenKinds = saved.TaskbarHiddenKinds ?? [],
                    TaskbarHiddenDevices = saved.TaskbarHiddenDevices ?? [],
                    TaskbarLowCharge = Math.Clamp(saved.TaskbarLowCharge, 0, 100),
                    PerDevice = perDevice
                };
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            Trace.WriteLine(ex);
        }
        return new();
    }

    public void Save()
    {
        Directory.CreateDirectory(DirectoryPath);
        string temporary = SettingsFile + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(this));
        File.Move(temporary, SettingsFile, overwrite: true);
    }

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
internal sealed record DeviceSettings(string? Name, int? LowCharge);
