using System;
using System.IO;
using System.Linq;
using System.Windows.Controls;
using PrimeWatcher;

internal static partial class Program
{
    private static void MouseSleep()
    {
        using var folder = new ScratchFolder();
        var now = DateTimeOffset.UtcNow;
        var history = new DeviceHistory();
        var timeline = new BatteryTimeline(Path.Combine(folder.Path, "sleep.json"), now);
        var profile = ReceiverBatteries.ProfileFor(new("hid", "mouse", 0x3554, 0xF503, 0xFF02, 2, 1))!;
        var awake = profile.Sample("receiver", new("", 12, Charging: ChargingState.Charging)) with
        {
            ProbeResult = "ReadingReceived", ProbePath = "hid", BatterySource = "CompX"
        };
        var asleep = profile.Sample("receiver") with { ProbeResult = "NoResponse", ProbePath = "hid" };
        var settings = new AppSettings(PinnedDevice: awake.Id) { TaskbarOnlyWithCharge = true };
        DeviceState Step(DeviceSample sample, int seconds, bool still)
        {
            var at = now.AddSeconds(seconds);
            var state = history.Update([sample], at, mouseStill: still).Single();
            timeline.Record([state.Device], at);
            return state;
        }

        Require(!Step(asleep, -15, true).CanShowIndicator, "A receiver alone has no known mouse.");
        var live = Step(awake, 0, false);
        Require(live.IsCharging && live.CanShowIndicator, "Start with a confirmed live level.");
        foreach (var seconds in new[] { 8, 15, 30, 615, 3600 })
        {
            // A 15-second scan can miss both movement and the start of the 8-second sleep.
            var silent = seconds == 30 ? asleep with { ProbeResult = "Timeout" } : asleep;
            var state = Step(silent, seconds, seconds != 15);
            Require(TaskbarIndicators.GetIndicators([state], settings) is
                [{ Value: "12%", Selected: true, LastReading: true, Charging: false }]
                && TrayIcon.Appearance(TrayIcon.Focus([state], awake.Id)).Reading?.Percent == 12,
                "A sleeping VGN keeps its muted charge on both surfaces.");
            Require(!state.HasCurrentReading && state.ObservedAt == now && state.Session.Successes == 1
                && state.Device.Readings.Count == 0 && !state.Device.AllowWindowsBatteryFallback
                && new BatteryAlerts().Check([state], settings, [], now.AddSeconds(seconds), false) is null,
                "A display-only value cannot become a measurement, Windows fallback or alert.");
            Require(!(settings with { TaskbarHiddenDevices = [awake.Id] }).GetTaskbarDevices([state]).Any(),
                "Sleep never overrides a hidden indicator.");
        }
        Require(timeline.Snapshot.Single().Points is [{ Percent: 12 }, { HasLevel: false }],
            "The chart retains a gap for the entire sleep.");
        var wake = Step(awake with { Readings = [new("", 11)] }, 3615, false);
        Require(wake.HasCurrentReading && wake.PrimaryReading?.Percent == 11 && !wake.IsLastReading
            && wake.Session.Successes == 2, "Wake refreshes the same card with the new level.");
        var offline = history.Update([], now.AddSeconds(3630)).Single();
        Require(!offline.CanShowIndicator && TrayIcon.Focus([offline], awake.Id) is null
            && !Step(asleep, 3645, true).CanShowIndicator, "An unplug or silent replug ends the sleep session.");
        Step(awake, 3660, false);
        Require(!Step(asleep with { ProbePath = "replacement" }, 3675, true).CanShowIndicator,
            "Another HID path cannot inherit the sleeping mouse.");
        var store = new BatteryHistoryStore(Path.Combine(folder.Path, "saved.json"));
        store.Save([live]);
        var afterRestart = new DeviceHistory(store.Load()).Update([asleep], now.AddHours(2)).Single();
        Require(afterRestart.IsLastReading && !afterRestart.CanShowIndicator,
            "Disk history alone does not establish a connection.");
    }

    private static void IndicatorConnections()
    {
        using var folder = new ScratchFolder();
        var now = DateTimeOffset.UtcNow;
        foreach (var kind in new[] { DeviceKind.Mouse, DeviceKind.Keyboard, DeviceKind.Headset, DeviceKind.Gamepad })
        {
            var history = new DeviceHistory();
            var device = Sample(kind.ToString(), kind, new BatteryReading("", 42));
            var settings = new AppSettings(PinnedDevice: device.Id) { TaskbarDeviceOrder = [device.Id] };
            var live = history.Update([device], now);
            Require(TaskbarIndicators.GetIndicators(live, settings) is [{ Value: "42%", Selected: true }],
                "The connected device appears on the strip.");
            var file = Path.Combine(folder.Path, kind + ".json");
            new BatteryHistoryStore(file).Save(live);
            var restored = new BatteryHistoryStore(file).Load();
            var silent = history.Update([device with { Receiver = ReceiverStatus.ReceiverOnly, Readings = [] }],
                now.AddSeconds(15));
            var offline = history.Update([], now.AddSeconds(30));
            foreach (var states in new[] { silent, offline, restored })
            {
                var state = states.Single();
                Require(state.ShowInPanel && state.PrimaryReading?.Percent == 42 && state.IsLastReading,
                    "The saved measurement remains available in the device panel.");
                Require(!settings.GetTaskbarDevices(states).Any()
                    && TaskbarIndicators.GetIndicators(states, settings with { TaskbarShowValues = false }).Length == 0
                    && TrayIcon.Focus(states, device.Id) is null && TrayIcon.Focus(states, null) is null
                    && TrayIcon.Appearance(state).Reading is null, "No offline icon, tooltip or cached percentage.");
            }
            var other = Sample("another", kind, new BatteryReading("", 77));
            var active = history.Update([other], now.AddSeconds(45));
            Require(TaskbarIndicators.GetIndicators(active, settings with { TaskbarOnePerKind = true })
                is [{ Value: "77%", Selected: false }] && TrayIcon.Focus(active, device.Id) is null,
                "An offline pinned device cannot occupy a slot or move the pin.");
            var resumed = history.Update([device with { Readings = [new("", 41)] }], now.AddMinutes(1));
            Require(TaskbarIndicators.GetIndicators(resumed, settings.ForConnections(offline))
                is [{ Value: "41%", Selected: true, Order: 0 }] && TrayIcon.Focus(resumed, device.Id)?.IsLastReading == false,
                "Reconnect restores pinning, order and the latest reading.");
        }
    }

    private static void CompXProfiles()
    {
        var usb = new UsbHidInterface("test", "mouse", 0x3554, 0xF58A, 0xFF02, 2, 1);
        var radio = ReceiverBatteries.ProfileFor(usb)!;
        var cable = ReceiverBatteries.ProfileFor(usb with { Product = 0xF58C })!;
        Require(radio is { Protocol: "CompX", Model: "VXE R1 Pro Max", Wired: false }
            && cable.Wired && cable.Model == radio.Model && radio.ReportsCharging && cable.ReportsCharging
            && ReceiverBatteries.ProfileFor(usb with { Usage = 1 }) is null
            && ReceiverBatteries.ProfileFor(usb with { UsagePage = 0xFF03 }) is null
            && ReceiverBatteries.ProfileFor(usb with { Product = 0xFFFF }) is null
            && ReceiverBatteries.ProfileFor(usb with { Vendor = 0x1234 }) is null,
            "Match only the expected CompX collection on each transport.");
        static byte[] Frame(byte level, byte flag = 0, byte command = 4, byte error = 0)
        {
            byte[] data = [8, command, error, 0, 0, 2, level, flag, 0x0F, 0x20, 0, 0, 0, 0, 0, 0, 0];
            data[^1] = unchecked((byte)(0x55 - data.Sum(b => b)));
            return data;
        }
        byte[] echo = [8, 4, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x49];
        var damaged = Frame(48);
        damaged[^1]++;
        foreach (byte[] bad in new byte[][] { [], echo, damaged, Frame(50)[..16], Frame(101),
            Frame(50, command: 5), Frame(50, error: 1) })
            Require(ReceiverBatteries.CompXReading(bad) is null, "Reject malformed or unrelated power reports.");
        var normal = ReceiverBatteries.CompXReading(Frame(48));
        var charging = ReceiverBatteries.CompXReading(Frame(49, 1));
        Require(normal is { Percent: 48, Charging: ChargingState.Unknown }
            && charging is { Percent: 49, Charging: ChargingState.Charging }
            && ReceiverBatteries.CompXReading(Frame(0))?.Percent == 0, "Decode percentage and charging independently.");
        var history = new DeviceHistory();
        var now = DateTimeOffset.UtcNow;
        var mouse = radio.Sample("dongle", normal);
        var wired = cable.Sample("cable", charging);
        var pin = new AppSettings(PinnedDevice: mouse.Id);
        history.Update([mouse], now);
        var during = history.Update([radio.Sample("dongle") with { ProbeResult = "NoResponse" }, wired], now.AddSeconds(15));
        Require(wired.Transport == "USB" && !wired.Wireless && mouse.Wireless && mouse.Id != wired.Id
            && TaskbarIndicators.GetIndicators(during, pin) is [{ Value: "49%", Charging: true, Selected: false }],
            "A silent dongle must not duplicate the active cable or transfer identity by name.");
        var after = history.Update([mouse], now.AddSeconds(30));
        Require(TaskbarIndicators.GetIndicators(after, pin) is [{ Value: "48%", Selected: true, Charging: false }],
            "Unplugging the cable restores the original receiver.");
        var vgn = ReceiverBatteries.ProfileFor(usb with { Product = 0xF503 })!;
        var f1 = ReceiverBatteries.ProfileFor(usb with { Product = 0xF506 })!;
        Require(vgn.Sample("a", normal) is { Name: "VGN 2.4G Mouse", Wireless: true }
            && f1.Sample("b", charging) is { Name: "VGN Dragonfly F1", Wireless: false },
            "The shared parser preserves the VGN names and transports.");
    }

    private static void GalaxyProfile()
    {
        var usb = new UsbHidInterface("test", "keyboard", 0x342D, 0xE489, 0xFF60, 0x61, 2);
        var profile = ReceiverBatteries.ProfileFor(usb)!;
        Require(profile is { Model: "EPOMAKER Galaxy100", Protocol: "SONiX", ReportsCharging: false }
            && profile.MatchesInstance(@"USB\VID_342D&PID_E489&MI_02\device")
            && !profile.MatchesInstance(@"USB\VID_342D&PID_E489&MI_03\device")
            && !profile.MatchesInstance(@"USB\VID_342D&PID_E489\device&MI_02")
            && !profile.MatchesInstance(@"USB\VID_342D&PID_E489&MI_020\device"),
            "The selector fallback must prove the correct interface number.");
        var wrong = new[] { usb with { InterfaceNumber = 1 }, usb with { InterfaceNumber = null },
            usb with { UsagePage = 1 }, usb with { Usage = 1 }, usb with { Product = 0xE480 },
            usb with { Vendor = 0x36B0, Product = 0x30CC } };
        var scan = ReceiverBatteries.ReadAsync(default, wrong.Select(item => (Guid.NewGuid(), item)))
            .GetAwaiter().GetResult();
        Require(scan.Probes.Count == 0 && scan.Devices.Count == 0 && ReceiverBatteries.CatalogModel(wrong[^1]) == "CIDOO QK75",
            "Wrong interfaces, unknown products and QK75 are never probed.");
        var data = new byte[33];
        data[1] = 0x20;
        data[2] = 1;
        data[4] = 83;
        data[5] = 1;
        var sample = profile.Sample("keyboard", new("", ReceiverBatteries.SonixLevel(data)));
        Require(sample.Readings is [{ Percent: 83, Charging: ChargingState.Unknown }]
            && !sample.AllowWindowsBatteryFallback && sample.Kind == DeviceKind.Keyboard,
            "Neither a payload byte nor a cached Windows property supplies a charging flag.");
        Require(ReceiverBatteries.SonixLevel([]) is null && ReceiverBatteries.SonixLevel(data[..32]) is null,
            "Empty and truncated keyboard reports are invalid.");
        data[4] = 0;
        Require(ReceiverBatteries.SonixLevel(data) is null, "A sleeping keyboard does not report 0%.");
        data[4] = 101;
        Require(ReceiverBatteries.SonixLevel(data) is null, "Reject out-of-range levels.");
        data[4] = 50;
        data[1] = 0x21;
        Require(ReceiverBatteries.SonixLevel(data) is null, "Ignore replies to other commands.");
    }

    private static void SilentReceivers()
    {
        var inventory = new UsbHidInterface[]
        {
            new("", "test", 0x3554, 0xF58A, 0xFF02, 2, 1),
            new("", "test", 0x342D, 0xE489, 0xFF60, 0x61, 2),
            new("", "test", 0x03F0, 0x02CC, 0x01C0, 1, 3),
            new("", "test", 0x3554, 0xF503, 0xFF02, 2, 1)
        };
        var endpoints = inventory.Select(item => (Guid.NewGuid(), item with
            { Path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString()) }));
        var scan = ReceiverBatteries.ReadAsync(default, endpoints).GetAwaiter().GetResult();
        Require(scan.Probes.Count == inventory.Length && scan.Devices.Count == inventory.Length
            && scan.Devices.All(d => d.Receiver == ReceiverStatus.ReceiverOnly && !d.AllowWindowsBatteryFallback
                && d.ProbeResult == "OpenFailed" && d.CatalogModel == d.Name),
            "Failed reads retain catalog diagnostics without authorizing cached levels.");
        var states = new DeviceHistory().Update(scan.Devices, DateTimeOffset.UtcNow);
        Require(TaskbarIndicators.GetIndicators(states, new()).Length == 0 && states.All(s => s.ShowInPanel),
            "No phantom dashes when only the receivers remain.");
    }

    private static void OfflinePanel()
    {
        var panel = new TrayPanel();
        var preview = new StackPanel();
        var history = new DeviceHistory();
        var now = DateTimeOffset.UtcNow;
        var mouse = Sample("mouse", DeviceKind.Mouse, new BatteryReading("", 42));
        var settings = new AppSettings(PinnedDevice: mouse.Id);
        var live = history.Update([mouse], now);
        panel.Render(live, [], settings, true, []);
        Require(panel.DeviceOptions.Items.Count == 1 && TaskbarIndicators.RenderPreview(preview, live, settings),
            "A connected mouse appears in device selection and preview.");
        var sleeping = history.Update([mouse with
        {
            Readings = [], Receiver = ReceiverStatus.ReceiverOnly, ProbeResult = "NoResponse"
        }], now.AddSeconds(8));
        panel.Render(sleeping, [], settings, true, []);
        Require(panel.DeviceOptions.Items.Count == 1 && TaskbarIndicators.RenderPreview(preview, sleeping, settings)
            && Descendants(preview).OfType<TextBlock>().Any(label => label.Text == "42%"),
            "The sleeping mouse keeps its charge in selection and preview.");
        var offline = history.Update([], now.AddSeconds(15));
        panel.Render(offline, [], settings, true, []);
        Require(panel.OfflineDevices.Items.Count == 1 && panel.DeviceOptions.Items.Count == 0
            && !TaskbarIndicators.RenderPreview(preview, offline, settings) && preview.Children.Count == 0,
            "Disconnect clears selection and preview while preserving the offline card.");
        var resumed = history.Update([mouse], now.AddSeconds(30));
        panel.Render(resumed, [], settings, true, []);
        Require(panel.OfflineDevices.Items.Count == 0 && panel.DeviceOptions.Items.Count == 1
            && TaskbarIndicators.RenderPreview(preview, resumed, settings), "Reconnect restores the preview.");
    }
}
