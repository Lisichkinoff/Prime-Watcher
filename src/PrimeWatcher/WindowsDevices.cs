using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.Devices.Bluetooth;
using Windows.Devices.Enumeration;
using Windows.Devices.HumanInterfaceDevice;
using Windows.Media.Devices;

namespace PrimeWatcher;

internal sealed class WindowsDevices(Action requestRefresh, Action? readingChanged = null) : IDeviceSource
{
    internal const string HidInterfaces = "System.Devices.InterfaceClassGuid:=\"{4D1E55B2-F16F-11CF-88CB-001111000030}\""
        + " AND System.Devices.InterfaceEnabled:=System.StructuredQueryType.Boolean#True";
    private const string BatteryProperty = "System.Devices.BatteryLife";
    private const string ChargingProperty = "System.Devices.ChargingState";
    private const string ContainerProperty = "System.Devices.ContainerId";
    private const string EndpointContainerProperty = "System.Devices.Aep.ContainerId";
    private const string AddressProperty = "System.Devices.Aep.DeviceAddress";
    private const string AppearanceProperty = "System.Devices.Aep.Bluetooth.Le.Appearance";
    private const string MajorClassProperty = "System.Devices.Aep.Bluetooth.Cod.Major";
    private const string MinorClassProperty = "System.Devices.Aep.Bluetooth.Cod.Minor";
    private const string BusNameProperty = "System.Devices.BusReportedDeviceDesc";
    internal const string InstanceProperty = "System.Devices.DeviceInstanceId";
    private const string HidUsagePage = "System.DeviceInterface.Hid.UsagePage";
    private const string HidUsageId = "System.DeviceInterface.Hid.UsageId";
    private static readonly string[] WirelessNames = ["wireless", "bluetooth", "2.4g", "2.4 g", "2,4 г", "usb receiver", "беспровод"];
    private static readonly string[] HeadsetNames = ["headset", "headphone", "earbud", "наушник", "гарнитур"];
    private static readonly string[] InterfaceProperties = [ContainerProperty, BatteryProperty, BusNameProperty, InstanceProperty];
    private static readonly string[] EndpointProperties =
        [EndpointContainerProperty, ContainerProperty, AddressProperty, AppearanceProperty,
            MajorClassProperty, MinorClassProperty, BatteryProperty];

    private readonly string classic = BluetoothDevice.GetDeviceSelectorFromConnectionStatus(BluetoothConnectionStatus.Connected);
    private readonly string ble = BluetoothLEDevice.GetDeviceSelectorFromConnectionStatus(BluetoothConnectionStatus.Connected);
    private readonly string[] audioSelectors = [MediaDevice.GetAudioRenderSelector(), MediaDevice.GetAudioCaptureSelector()];
    private readonly string[] gamepadSelectors =
    [
        HidDevice.GetDeviceSelector(1, 5),
        HidDevice.GetDeviceSelector(1, 4)
    ];
    private readonly List<DeviceWatcher> watchers = [];
    private readonly Dictionary<string, BluetoothBattery> batteries = new(StringComparer.OrdinalIgnoreCase);

    public void StartWatching()
    {
        Watch(classic, EndpointProperties, DeviceInformationKind.AssociationEndpoint);
        Watch(ble, EndpointProperties, DeviceInformationKind.AssociationEndpoint);
        foreach (string selector in audioSelectors)
            Watch(selector, InterfaceProperties, DeviceInformationKind.DeviceInterface);
        Watch(HidInterfaces, InterfaceProperties, DeviceInformationKind.DeviceInterface);
        foreach (string selector in gamepadSelectors)
            Watch(selector, InterfaceProperties, DeviceInformationKind.DeviceInterface);
    }

    private void Watch(string selector, string[] properties, DeviceInformationKind kind)
    {
        try
        {
            var watcher = DeviceInformation.CreateWatcher(selector, properties, kind);
            // Initial enumeration is already covered by the first discovery.
            watcher.Added += (sender, _) =>
            {
                if (sender.Status == DeviceWatcherStatus.EnumerationCompleted)
                    requestRefresh();
            };
            watcher.Removed += (_, _) => requestRefresh();
            watcher.Updated += (_, _) => requestRefresh();
            watcher.Start();
            watchers.Add(watcher);
        }
        catch (Exception ex)
        {
            Trace.WriteLine(ex);
        }
    }

    private sealed record Inventory(InterfaceDevice[] Interfaces, InterfaceDevice[] Inputs,
        DeviceInformation[] Classic, DeviceInformation[] Ble,
        IGrouping<string, ReceiverBatteries.Endpoint>[] Receivers);

    private readonly DiscoveryCache<Inventory> inventory = new();
    private readonly ReceiverSchedule schedule = new();
    internal int DiscoveryCount => inventory.Discoveries;
    public bool MouseWaiting => schedule.MouseWaiting;

    private async Task<Inventory> DiscoverAsync(CancellationToken cancellation)
    {
        var interfaceTasks = gamepadSelectors.Select(selector => ReadInterfacesAsync(DeviceKind.Gamepad, selector, cancellation))
            .Concat(audioSelectors.Select(selector => ReadInterfacesAsync(null, selector, cancellation)))
            .Append(ReadInterfacesAsync(DeviceKind.Other, HidInterfaces, cancellation)).ToArray();
        Task<DeviceInformation[]> classicTask = FindWithChargingAsync(classic, EndpointProperties, DeviceInformationKind.AssociationEndpoint, cancellation);
        Task<DeviceInformation[]> bleTask = FindWithChargingAsync(ble, EndpointProperties, DeviceInformationKind.AssociationEndpoint, cancellation);

        var allInterfaces = (await Task.WhenAll(interfaceTasks)).SelectMany(items => items).ToArray();
        var receivers = await ReceiverBatteries.DiscoverGroupsAsync(allInterfaces
            .Where(item => item.Usb is not null).Select(item => (item.Container, item.Usb!)), cancellation);
        return new(allInterfaces, ReadInputs(), await classicTask, await bleTask, receivers);
    }

    private static InterfaceDevice[] ReadInputs() => PnpInputs.Read().Select(item => new InterfaceDevice(
        item.Kind, item.Container, item.Instance, item.Name, item.Percent, Charging: item.Charging)).ToArray();

    // Cached discovery describes endpoints, not battery measurements. Re-read volatile
    // properties on their original interface rather than re-dating a cached value.
    private static async Task<InterfaceDevice> RefreshPropertiesAsync(InterfaceDevice item, CancellationToken token)
    {
        if (item.Percent is null && item.Charging is null)
            return item;
        var info = await ReadPropertiesAsync(item.InterfaceId!, DeviceInformationKind.DeviceInterface, token);
        return item with { Percent = ReadPercent(info), Charging = ReadCharging(info) };
    }

    public async Task<DeviceScan> ScanAsync(CancellationToken cancellation, bool dualSenseCompatibility,
        bool manual = false, bool rediscover = false, Action<DeviceSample[]>? progress = null, bool mouseMoved = false)
    {
        bool force = manual || rediscover;
        int before = inventory.Discoveries;
        var found = await inventory.GetAsync(DiscoverAsync, DateTimeOffset.UtcNow, force, cancellation);
        if (force)
            schedule.Clear();
        bool cached = before == inventory.Discoveries;
        var inputs = cached && found.Inputs.Any(d => d.Percent.HasValue || d.Charging.HasValue) ? ReadInputs() : found.Inputs;
        var refreshed = cached ? await Task.WhenAll(found.Interfaces.Select(item => RefreshPropertiesAsync(item, cancellation)))
            : found.Interfaces;
        var allInterfaces = refreshed.Concat(inputs).ToArray();
        Task<DeviceInformation[]> CurrentEndpoints(DeviceInformation[] known, string selector) =>
            cached && known.Length > 0 ? FindWithChargingAsync(selector, EndpointProperties, DeviceInformationKind.AssociationEndpoint, cancellation)
                : Task.FromResult(known);
        var classicTask = CurrentEndpoints(found.Classic, classic);
        var leTask = CurrentEndpoints(found.Ble, ble);
        var classicEndpoints = await classicTask;
        var leEndpoints = await leTask;
        var knownContainers = allInterfaces.Where(item => item.Kind != DeviceKind.Other && item.Container != Guid.Empty)
            .Select(item => item.Container).ToHashSet();
        var interfaces = allInterfaces.Where(item => item.Kind != DeviceKind.Other || !knownContainers.Contains(item.Container)).ToArray();
        var xinput = XInput.Read().ToArray();
        var sources = new List<Task<DeviceSample[]>>();
        var controllers = new List<Task<DeviceSample[]>>();
        void Schedule(Task<DeviceSample[]> task, bool alias)
        {
            if (alias && xinput.Length > 0) controllers.Add(task);
            else sources.Add(task);
        }
        var consumed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var activeBatteries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // A dual-mode Bluetooth peripheral can appear as both a Classic and a LE endpoint.
        var endpoints = classicEndpoints.Select(item => (Info: item, IsLe: false, Container: ContainerId(item)))
            .Concat(leEndpoints.Select(item => (Info: item, IsLe: true, Container: ContainerId(item)))).ToArray();
        var containerGroups = endpoints.Where(item => item.Container != Guid.Empty).GroupBy(item => item.Container)
            .ToDictionary(group => group.Key, group => GroupId(group.First().Info));
        var groups = endpoints.GroupBy(item => containerGroups.GetValueOrDefault(item.Container) ?? GroupId(item.Info),
            StringComparer.OrdinalIgnoreCase);
        foreach (var group in groups)
        {
            var nodes = group.ToArray();
            Guid[] ids = nodes.Select(node => node.Container).Where(id => id != Guid.Empty).Distinct().ToArray();
            var related = allInterfaces.Where(item => ids.Contains(item.Container)).ToArray();
            DualSenseBattery? dualSense = related.FirstOrDefault(item => item.DualSense?.IsBluetooth == true)?.DualSense;
            DeviceKind kind = dualSense is not null ? DeviceKind.Gamepad
                : nodes.Select(node => BluetoothKind(node.Info)).FirstOrDefault(value => value.HasValue)
                ?? related.Where(item => item.Kind != DeviceKind.Other).Select(item => (DeviceKind?)item.Kind).FirstOrDefault()
                ?? DeviceKind.Other;

            foreach (InterfaceDevice item in related)
                consumed.Add(item.Key);
            bool xinputAlias = kind == DeviceKind.Gamepad && (related.Any(item => item.IsXInput)
                || nodes.Any(node => node.Info.Name.StartsWith("Xbox ", StringComparison.OrdinalIgnoreCase)));
            var leNode = nodes.FirstOrDefault(node => node.IsLe).Info;
            BluetoothBattery? reader = null;
            if (leNode is not null)
            {
                activeBatteries.Add(leNode.Id);
                if (!batteries.TryGetValue(leNode.Id, out reader))
                    batteries[leNode.Id] = reader = new BluetoothBattery(leNode.Id, readingChanged ?? requestRefresh, requestRefresh);
            }

            async Task<DeviceSample[]> ReadBluetoothAsync()
            {
                var readings = reader is null ? [] : await reader.ReadAsync(cancellation, force);
                string? source = readings.Count > 0 ? "Bluetooth LE Battery Service" : null;
                if (readings.Count == 0 || (readings.Count == 1
                    && (readings[0].Charging == ChargingState.Unknown || !readings[0].HasLevel)))
                {
                    var windows = nodes.Select(node => ReadWindowsBattery(node.Info)).Concat(related.Select(item => item.WindowsBattery));
                    var battery = CombineWindowsReadings(windows);
                    if (ids.Length > 0 && (battery?.Percent is null || battery.Charging == ChargingState.Unknown))
                        battery = CombineWindowsReadings(windows.Append(ReadWindowsBattery(await GetContainerAsync(ids[0], cancellation))));
                    (readings, source) = AddBatteryFallback(readings, source, battery, "Windows device property");
                }
                if (dualSense is not null)
                    (readings, source) = await CompleteDualSenseAsync(dualSense, readings, source, dualSenseCompatibility, cancellation);
                string name = dualSense?.Name
                    ?? nodes.Select(node => node.Info.Name).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))
                    ?? KindName(kind);
                return [new DeviceSample(group.Key, name, kind, "Bluetooth", readings, Wireless: true, BatterySource: source)];
            }
            Schedule(ReadBluetoothAsync(), xinputAlias);
        }
        foreach (string id in batteries.Keys.Where(id => !activeBatteries.Contains(id)).ToArray())
        {
            batteries[id].Dispose();
            batteries.Remove(id);
        }

        var logitechReceivers = allInterfaces.Where(item => item.Container != Guid.Empty
                && item.Usb is { } usb && ReceiverBatteries.IsLogitechReceiver(usb))
            .Select(item => item.Container).ToHashSet();
        var remaining = interfaces.Where(item => !consumed.Contains(item.Key))
            .GroupBy(item => item.Key, StringComparer.OrdinalIgnoreCase)
            .Where(group => !group.Any(item => ReceiverBatteries.IsLogitechReceiverMouse(item.Kind, item.Instance,
                logitechReceivers.Contains(item.Container))))
            .Select(group => group.OrderByDescending(item => item.DualSense is not null)
                .ThenByDescending(item => item.Percent.HasValue)
                .ThenByDescending(item => item.Wireless || LooksWireless(item.Name)).ToArray()).ToList();

        // Resolve Windows fallbacks within the owning receiver, before publishing it.
        // Never use a cached container battery for a silent radio.
        async Task<DeviceSample[]> ReadInterfaceAsync(InterfaceDevice[] group, DeviceSample? receiver = null)
        {
            var chosen = group[0];
            var container = chosen.Container == Guid.Empty ? null : await GetContainerAsync(chosen.Container, cancellation);
            var battery = CombineWindowsReadings(group.Select(item => item.WindowsBattery).Append(ReadWindowsBattery(container)));
            if (receiver is not null)
            {
                var (merged, mergedSource) = AddBatteryFallback(receiver.Readings, receiver.BatterySource,
                    battery, "Windows device property");
                return [receiver with { Readings = merged, BatterySource = mergedSource }];
            }

            string? name = chosen.DualSense?.Name ?? chosen.Name ?? ReadString(container, BusNameProperty) ?? container?.Name;
            if (string.IsNullOrWhiteSpace(name))
                name = KindName(chosen.Kind);
            name = ReceiverBatteries.ExplainGenericDevice(chosen.Instance, chosen.Kind, name);
            if (name.Length == 0)
                return [];

            IReadOnlyList<BatteryReading> readings = battery is null ? [] : [battery];
            string? source = battery is null ? null : "Windows device property";
            if (chosen.DualSense is { } dualSense)
                (readings, source) = await CompleteDualSenseAsync(dualSense, readings, source, dualSenseCompatibility, cancellation);
            bool bluetooth = chosen.DualSense?.IsBluetooth == true
                || group.Any(item => item.Instance.Contains("BTH", StringComparison.OrdinalIgnoreCase));
            bool wireless = bluetooth || readings.Count > 0 || LooksWireless(name) || LooksWireless(container?.Name)
                || group.Any(item => item.Wireless || LooksWireless(item.Name));
            string transport = bluetooth ? "Bluetooth" : chosen.DualSense is not null ? "USB"
                : ReceiverBatteries.IsViaKeyboardReceiver(chosen.Instance) || IsRogDeltaII(name) ? "USB 2,4 ГГц" : "HID / Windows";
            bool qk75 = chosen.Kind == DeviceKind.Keyboard && group.Any(item =>
                item.Instance.Contains("VID_36B0&PID_30CC", StringComparison.OrdinalIgnoreCase));
            bool unsupportedUsb = !bluetooth && chosen.DualSense is null && !chosen.IsXInput && wireless
                && chosen.Kind != DeviceKind.Other && readings.Count == 0 && chosen.Container != Guid.Empty
                && allInterfaces.Any(item => item.Container == chosen.Container && item.Usb is not null)
                && !allInterfaces.Any(item => item.Container == chosen.Container && item.Usb is { } hid
                    && ReceiverBatteries.ProtocolForInterface(hid) is not null);
            var sample = new DeviceSample(chosen.Key, name, chosen.Kind, transport, readings, wireless, source)
            {
                CatalogModel = qk75 ? "CIDOO QK75" : chosen.DualSense?.Name,
                ProbeResult = (qk75 || unsupportedUsb) && readings.Count == 0 ? "NoReceiverProtocol" : null
            };
            return [sample];
        }

        var receivers = new List<Task<ReceiverBatteries.ProbeResult>>();
        schedule.Prune(found.Receivers.Select(g => g.First().Path));
        foreach (var group in found.Receivers)
        {
            var endpoint = group.First();
            var related = remaining.Where(items => endpoint.Container != Guid.Empty
                && items[0].Container == endpoint.Container
                && !items[0].Instance.Contains("BTH", StringComparison.OrdinalIgnoreCase)).ToArray();
            foreach (var items in related)
                remaining.Remove(items);

            var probe = schedule.ReadAsync(endpoint.Path, mouseMoved,
                () => ReceiverBatteries.ReadGroupAsync(group, cancellation), cancellation);
            receivers.Add(probe);
            async Task<DeviceSample[]> ReadReceiverAsync()
            {
                var result = await probe;
                if (result.Container == Guid.Empty && related.Length > 0)
                    return (await Task.WhenAll(related.Select(items => ReadInterfaceAsync(items)))).SelectMany(x => x).ToArray();
                var samples = result.Samples;
                for (int i = 0; i < samples.Length; i++)
                {
                    var sample = samples[i];
                    if (sample.AllowWindowsBatteryFallback
                        && (sample.Readings.Count == 0 || sample.Readings is [{ Charging: ChargingState.Unknown }])
                        && related.FirstOrDefault(items => items[0].Key == sample.Id) is { } matches)
                        samples[i] = (await ReadInterfaceAsync(matches, sample))[0];
                }
                return samples;
            }
            sources.Add(ReadReceiverAsync());
        }
        foreach (var items in remaining)
            Schedule(ReadInterfaceAsync(items), items[0].IsXInput);
        if (xinput.Length > 0)
        {
            async Task<DeviceSample[]> ReadControllersAsync()
            {
                var named = (await Task.WhenAll(controllers)).SelectMany(x => x).ToArray();
                return ResolveControllers(named, xinput).ToArray();
            }
            sources.Add(ReadControllersAsync());
        }

        var samples = await ScanPipeline.CollectAsync(sources, progress, cancellation);
        var probes = new Dictionary<string, ReceiverProbe>(StringComparer.OrdinalIgnoreCase);
        foreach (var task in receivers)
            foreach (var (path, probe) in (await task).Probes)
                probes.TryAdd(path, probe);
        var usb = allInterfaces.Select(item => item.Usb).OfType<UsbHidInterface>()
            .Select(item => UsbInterfaceDiagnostic.Create(item, probes.GetValueOrDefault(item.Path)))
            .Distinct().OrderBy(item => item.Vid).ThenBy(item => item.Pid)
            .ThenBy(item => item.InterfaceNumber).ThenBy(item => item.UsagePage).ThenBy(item => item.Usage).ToArray();
        return new DeviceScan(samples, usb);
    }

    internal static IEnumerable<DeviceSample> ResolveControllers(IReadOnlyList<DeviceSample> named, DeviceSample[] slots)
    {
        if (slots.Length == 0)
            return named;
        // Only one candidate and one active slot can be matched unambiguously.
        if (named.Count == 1 && slots.Length == 1)
        {
            DeviceSample controller = named[0];
            var (readings, source) = AddBatteryFallback(controller.Readings, controller.BatterySource,
                slots[0].Readings.FirstOrDefault(), "XInput");
            return [controller with { Readings = readings, BatterySource = source }];
        }
        if (named.Count == 0 || !named.Any(d => d.HasBatteryReading))
            return slots;
        if (named.All(d => d.HasBatteryReading) && named.Count == slots.Length)
            return named;
        return named.Where(d => d.HasBatteryReading).Concat(slots.Where(d => d.HasBatteryReading));
    }

    private static async Task<InterfaceDevice[]> ReadInterfacesAsync(DeviceKind? kind, string selector, CancellationToken cancellation)
    {
        string[] properties = kind switch
        {
            null => [.. InterfaceProperties, AudioFormFactor],
            DeviceKind.Other => [.. InterfaceProperties, HidUsagePage, HidUsageId],
            _ => InterfaceProperties
        };
        var items = await FindWithChargingAsync(selector, properties, DeviceInformationKind.DeviceInterface, cancellation);
        if (items.Length == 0 && kind is DeviceKind.Other or DeviceKind.Gamepad)
        {
            // Some Windows installations reject the battery or driver-name property on HID interfaces.
            string[] basic = kind == DeviceKind.Other
                ? [ContainerProperty, InstanceProperty, HidUsagePage, HidUsageId]
                : [ContainerProperty, InstanceProperty];
            items = await FindAsync(selector, basic, DeviceInformationKind.DeviceInterface, cancellation);
        }
        return items.Select(info =>
        {
            string? instance = ReadString(info, InstanceProperty);
            string name = ReadString(info, BusNameProperty) ?? info.Name;
            var usb = kind == DeviceKind.Other && instance is not null
                ? UsbHidInterface.FromInstance(info.Id, instance, name, Number(info, HidUsagePage), Number(info, HidUsageId))
                : null;
            return new InterfaceDevice(kind ?? AudioKind(info), ContainerId(info), instance ?? info.Id,
                name, ReadPercent(info), LooksWireless(info.Name),
                kind == DeviceKind.Gamepad ? DualSenseBattery.FromPath(info.Id) : null, usb, ReadCharging(info), info.Id);
        }).ToArray();
    }

    // PKEY_AudioEndpoint_FormFactor: Headphones = 3, Headset = 5.
    private const string AudioFormFactor = "{1DA5D803-D492-4EDD-8C23-E0C0FFEE7F0E} 0";

    private static DeviceKind AudioKind(DeviceInformation info) =>
        Number(info, AudioFormFactor) is 3 or 5 || LooksLikeHeadset(info.Name) ? DeviceKind.Headset : DeviceKind.Other;

    private static bool LooksLikeHeadset(string name) => IsRogDeltaII(name) ||
        HeadsetNames.Any(word => name.Contains(word, StringComparison.OrdinalIgnoreCase));

    private static bool LooksWireless(string? name) => name is not null &&
        (IsRogDeltaII(name) || name.Equals("CIDOO QK75", StringComparison.OrdinalIgnoreCase)
            || WirelessNames.Any(word => name.Contains(word, StringComparison.OrdinalIgnoreCase)));

    private static bool IsRogDeltaII(string name) => name.Contains("ROG Delta II", StringComparison.OrdinalIgnoreCase);

    private static Task<DeviceInformation?> GetContainerAsync(Guid id, CancellationToken cancellation) =>
        ReadPropertiesAsync(id.ToString("B"), DeviceInformationKind.DeviceContainer, cancellation);

    private static async Task<DeviceInformation?> ReadPropertiesAsync(string id, DeviceInformationKind kind,
        CancellationToken cancellation, bool readCharging = true)
    {
        try
        {
            string[] properties = readCharging ? [BatteryProperty, BusNameProperty, ChargingProperty] : [BatteryProperty, BusNameProperty];
            return await DeviceInformation.CreateFromIdAsync(id, properties, kind).AsTask(cancellation);
        }
        catch (Exception ex) when (!cancellation.IsCancellationRequested)
        {
            Trace.WriteLine(ex);
            return readCharging ? await ReadPropertiesAsync(id, kind, cancellation, readCharging: false) : null;
        }
    }

    private static Task<DeviceInformation[]> FindWithChargingAsync(string selector, string[] properties,
        DeviceInformationKind kind, CancellationToken cancellation) =>
        FindAsync(selector, [..properties, ChargingProperty], kind, cancellation, properties);

    internal static async Task<DeviceInformation[]> FindAsync(string selector, string[] properties,
        DeviceInformationKind kind, CancellationToken cancellation, string[]? fallbackProperties = null)
    {
        try
        {
            return (await DeviceInformation.FindAllAsync(selector, properties, kind).AsTask(cancellation)).ToArray();
        }
        catch (Exception ex) when (!cancellation.IsCancellationRequested)
        {
            Trace.WriteLine(ex);
            return fallbackProperties is null ? [] : await FindAsync(selector, fallbackProperties, kind, cancellation);
        }
    }

    private static DeviceKind? BluetoothKind(DeviceInformation info)
    {
        int appearance = Number(info, AppearanceProperty) ?? 0;
        int major = Number(info, MajorClassProperty) ?? 0;
        int minor = Number(info, MinorClassProperty) ?? 0;
        if (appearance is 0x03C1 || (major == 5 && (minor & 0x10) != 0))
            return DeviceKind.Keyboard;
        if (appearance is 0x03C2 || (major == 5 && (minor & 0x20) != 0))
            return DeviceKind.Mouse;
        if (appearance is 0x03C3 or 0x03C4 || (major == 5 && (minor & 0x0F) is 1 or 2))
            return DeviceKind.Gamepad;
        if (appearance is >= 0x0940 and <= 0x0944 or 0x0788
            || (major == 4 && minor is 1 or 2 or 6) || LooksLikeHeadset(info.Name))
            return DeviceKind.Headset;
        return null;
    }

    private static string GroupId(DeviceInformation info)
    {
        string? address = ReadString(info, AddressProperty);
        return address is not null && address.Length > 0
            ? $"bluetooth:{address.Replace(":", "").Replace("-", "")}"
            : $"bluetooth:{(ContainerId(info) is var id && id != Guid.Empty ? id.ToString() : info.Id)}";
    }

    internal static Guid ContainerId(DeviceInformation info)
    {
        foreach (string name in new[] { ContainerProperty, EndpointContainerProperty })
        {
            if (!info.Properties.TryGetValue(name, out object? value))
                continue;
            if (value is Guid id && id != Guid.Empty)
                return id;
            if (value is string text && Guid.TryParse(text, out id) && id != Guid.Empty)
                return id;
        }
        return Guid.Empty;
    }

    private static int? ReadPercent(DeviceInformation? info) =>
        Number(info, BatteryProperty) is >= 0 and <= 100 and int value ? value : null;

    private static bool? ReadCharging(DeviceInformation? info) => DecodeChargingProperty(Number(info, ChargingProperty));

    internal static bool? DecodeChargingProperty(int? value) => value switch { 0 => false, 1 => true, _ => null };

    private static (int? Percent, bool? Charging) ReadWindowsBattery(DeviceInformation? info) =>
        (ReadPercent(info), ReadCharging(info));

    private static int? Number(DeviceInformation? info, string property)
    {
        if (info is null || !info.Properties.TryGetValue(property, out object? value))
            return null;
        return value switch { byte n => n, ushort n => n, uint n when n <= int.MaxValue => (int)n, int n => n, _ => null };
    }

    private static string? ReadString(DeviceInformation? info, string property) =>
        info is not null && info.Properties.TryGetValue(property, out object? value) && value is string text
            && !string.IsNullOrWhiteSpace(text) ? text : null;

    private static BatteryReading? CombineWindowsReadings(IEnumerable<(int? Percent, bool? Charging)> values)
    {
        int? percent = null;
        bool? charging = null;
        foreach (var value in values)
        {
            percent ??= value.Percent;
            charging ??= value.Charging;
            if (percent.HasValue && charging.HasValue)
                break;
        }
        return percent.HasValue || charging == true
            ? new BatteryReading("", percent, Charging: charging == true ? ChargingState.Charging : ChargingState.Unknown)
            : null;
    }

    private static async Task<(IReadOnlyList<BatteryReading> Readings, string? Source)> CompleteDualSenseAsync(
        DualSenseBattery device, IReadOnlyList<BatteryReading> readings, string? source,
        bool compatibilityMode, CancellationToken cancellation)
    {
        if (readings.Count > 1 || readings is [{ Label: not ("" or "Основной") }])
            return (readings, source);

        // Check already-active enhanced reports without switching modes to verify a Windows value.
        bool passive = compatibilityMode || readings is [{ Percent: not null }];
        BatteryReading? hid;
        try
        {
            hid = await HidPoll.RunAsync(device.Path, token => device.ReadAsync(passive, token),
                TimeSpan.FromSeconds(2), cancellation);
        }
        catch (TimeoutException)
        {
            return (readings, source);
        }
        string hidSource = device.IsBluetooth ? "DualSense Bluetooth HID" : "DualSense USB HID";
        return ResolveDualSense(readings, source, hid, hidSource);
    }

    internal static (IReadOnlyList<BatteryReading> Readings, string? Source) ResolveDualSense(
        IReadOnlyList<BatteryReading> readings, string? source, BatteryReading? hid, string hidSource)
    {
        if (hid is null || readings.Count > 1)
            return (readings, source);
        // Windows can retain an earlier percentage or charging flag after unplugging.
        if (readings is not [{ Percent: int percent }] || percent < hid.Minimum || percent > hid.Maximum
            || hid.Charging == ChargingState.Full)
            return ([hid], hidSource);
        var direct = readings[0];
        if (direct.Charging == hid.Charging)
            return (readings, source);
        return ([direct with { Charging = hid.Charging }], source is null ? hidSource : $"{source} + {hidSource}");
    }

    internal static (IReadOnlyList<BatteryReading> Readings, string? Source) AddBatteryFallback(
        IReadOnlyList<BatteryReading> readings, string? source, BatteryReading? fallback, string fallbackSource)
    {
        if (fallback is null || readings.Count > 1)
            return (readings, source);
        if (readings.Count == 0)
            return ([fallback], fallbackSource);

        BatteryReading reading = readings[0];
        if (reading.Label is not ("" or "Основной"))
            return (readings, source);

        var combined = reading with
        {
            Percent = reading.Percent ?? fallback.Percent,
            IsTenPercentRange = reading.Percent.HasValue ? reading.IsTenPercentRange : fallback.IsTenPercentRange,
            ObservedAt = reading.HasLevel ? reading.ObservedAt : fallback.ObservedAt,
            Level = reading.HasLevel ? reading.Level : fallback.Level,
            Charging = reading.Charging == ChargingState.Unknown ? fallback.Charging : reading.Charging
        };
        return combined == reading ? (readings, source) : ([combined], source is null ? fallbackSource : $"{source} + {fallbackSource}");
    }

    internal static string KindName(DeviceKind kind) => kind switch
    {
        DeviceKind.Mouse => "Мышь",
        DeviceKind.Keyboard => "Клавиатура",
        DeviceKind.Gamepad => "Геймпад",
        DeviceKind.Headset => "Наушники",
        _ => "Беспроводное устройство"
    };

    public void Dispose()
    {
        foreach (var watcher in watchers)
        {
            if (watcher.Status is DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted)
                watcher.Stop();
        }
        foreach (BluetoothBattery battery in batteries.Values)
            battery.Dispose();
    }

    private sealed record InterfaceDevice(DeviceKind Kind, Guid Container, string Instance, string? Name, int? Percent,
        bool Wireless = false, DualSenseBattery? DualSense = null, UsbHidInterface? Usb = null, bool? Charging = null,
        string? InterfaceId = null)
    {
        public string Key => $"windows:{(Container == Guid.Empty ? Instance : Container.ToString())}:{Kind}";
        public bool IsXInput => Kind == DeviceKind.Gamepad && Instance.Contains("IG_", StringComparison.OrdinalIgnoreCase);
        public (int? Percent, bool? Charging) WindowsBattery => (Percent, Charging);
    }
}
