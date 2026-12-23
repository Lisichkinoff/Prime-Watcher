using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PrimeWatcher;

internal static class Program
{
    [STAThread]
    private static int Main()
    {
        var checks = new (string Name, Action Run)[]
        {
            ("XInput slots do not retain charge", XInputSlots),
            ("G705 LIGHTSPEED discovery, HID++ queries and sleeping mouse", LogitechG705),
            ("DualSense USB and Bluetooth reports preserve charge ranges", DualSenseReports),
            ("DualSense prefers reported percentages and fills missing levels", DualSenseSources),
            ("DualSense estimates stay labelled after restart", DualSenseHistory),
            ("Last readings survive restart for stable devices", LastReadings),
            ("Timeline samples, stores and prunes charge", Timeline),
            ("Timeline and chart preserve missing measurements", TimelineGaps),
            ("Manual order controls indicator layout and capacity", IndicatorOrder),
            ("History and reorder controls work in the tray panel", Panel)
        };
        int failures = 0;
        foreach (var (name, check) in checks)
        {
            try
            {
                check();
                Console.WriteLine($"PASS {name}");
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"FAIL {name}{Environment.NewLine}{ex}");
                failures++;
            }
        }
        return failures == 0 ? 0 : 1;
    }

    private static void XInputSlots()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var history = new DeviceHistory();
        var xinput = Sample("xinput:0", DeviceKind.Gamepad, new BatteryReading("", Level: BatteryLevel.Low));
        var live = history.Update([xinput], now).Single();
        Require(live.HasCurrentReading && live.DisplayReadings.Single().Level == BatteryLevel.Low, "Current level is still displayed.");

        var missing = history.Update([xinput with { Readings = [] }], now.AddSeconds(15)).Single();
        Require(missing.DisplayReadings.Count == 0 && missing.ObservedAt is null, "A slot without live data has no old reading.");
        Require(history.Update([], now.AddSeconds(30)).Count == 0, "Disconnected slot is removed.");

        var connected = history.Update([xinput with { Name = "Another gamepad", Readings = [] }], now.AddSeconds(45)).Single();
        Require(connected.Connected && !connected.IsLastReading && connected.DisplayReadings.Count == 0,
            "Another gamepad cannot inherit charge from the previous connection.");
    }

    private static void LogitechG705()
    {
        var usb = UsbHidInterface.FromInstance("test", @"USB\VID_046D&PID_C547&MI_02\test", "G705", 0xFF00, 2)!;
        Require(ReceiverBatteries.IsG705(usb) && !ReceiverBatteries.IsG705(usb with { Usage = 1 })
            && !ReceiverBatteries.IsG705(usb with { Name = "USB Receiver" })
            && !ReceiverBatteries.IsG705(usb with { Product = 0xC548 })
            && UsbInterfaceDiagnostic.Create(usb, null).Protocol == "Logitech HID++",
            "The long report interface is recognised without labelling other receivers G705.");
        var mouse = ReceiverBatteries.WithG705("test", null).Single();
        var history = new DeviceHistory();
        var now = DateTimeOffset.UtcNow;
        var asleep = history.Update([mouse], now).Single();
        Require(asleep.ShowInPanel && !asleep.HasCurrentReading && asleep.Detail.Contains("приёмник"),
            "The receiver remains visible without inventing a charge or connection.");

        bool legacy = false;
        Task<byte[]?> Exchange(byte[] request, Func<byte[], int, bool> matches)
        {
            Require(request[0] == 0x11 && request[1] == 1, "Use a long report addressed to the paired mouse.");
            byte[]? payload = request[2..] switch
            {
                [0, 0x0D, 0, 5] => null, // Name lookup timed out.
                [0, 0x0D, 0x10, 4] => legacy ? [0, 0, 0] : [8, 0, 0],
                [8, 0x0D, 0, 0] => [0, 3, 0],
                [8, 0x1D, 0, 0] => [67, 4, 1],
                [0, 0x0D, 0x10, 0] => [6, 0, 0],
                [6, 0x0D, 0, 0] => [53, 50, 0],
                _ => throw new InvalidOperationException("Unexpected HID++ query.")
            };
            if (payload is null)
                return Task.FromResult<byte[]?>(null);
            byte[] reply = new byte[20];
            Array.Copy(request, reply, 4);
            payload.CopyTo(reply, 4);
            Require(matches(reply, 20) && !matches(reply, 6), "Match only complete replies.");
            reply[1]++;
            Require(!matches(reply, 20), "Ignore other slots.");
            reply[1]--;
            return Task.FromResult<byte[]?>(reply);
        }
        DeviceSample Query() => ReceiverBatteries.WithG705("test",
            ReceiverBatteries.QueryLogitechAsync("test", true, Exchange).GetAwaiter().GetResult()).Single();
        var active = history.Update([Query()], now.AddSeconds(1)).Single();
        Require(active.Device.Id == mouse.Id && active.IsCharging && active.Charge.Contains("67%"),
            "The mouse updates in place with a live unified battery reading.");
        var sleeping = history.Update([mouse], now.AddSeconds(2)).Single();
        Require(sleeping.IsLastReading && !sleeping.IsCharging && sleeping.Charge.Contains("67%"),
            "Sleeping mouse keeps its last level without an old charging flag.");
        legacy = true;
        Require(Query().Charge == "53%", "Standard battery query works when unified battery is absent.");
    }

    private static void DualSenseReports()
    {
        foreach (string product in new[] { "0CE6", "0DF2" })
        {
            string model = product == "0CE6" ? "DualSense" : "DualSense Edge";
            var usb = DualSenseBattery.FromPath($@"HID#VID_054C&PID_{product}&MI_03#1");
            var bluetooth = DualSenseBattery.FromPath($@"HID#{{00001124}}_VID&0002054C_PID&{product}#1");
            Require(usb?.Name == model && !usb.IsBluetooth && bluetooth?.Name == model && bluetooth.IsBluetooth,
                $"Detect {model} on both transports.");
        }
        var wired = new byte[64];
        wired[0] = 0x01;
        wired[53] = 0x07;
        var wireless = new byte[547];
        wireless[0] = 0x31;
        wireless[54] = 0x17;
        Require(DualSenseBattery.BatteryStatus(wired, false) == 0x07
            && DualSenseBattery.BatteryStatus(wireless.AsSpan(0, 78), true) == 0x17
            && DualSenseBattery.BatteryStatus(wireless, true) == 0x17, "USB and padded Bluetooth offsets.");
        Require(DualSenseBattery.BatteryStatus(wired.AsSpan(0, 63), false) is null
            && DualSenseBattery.BatteryStatus(wireless.AsSpan(0, 77), true) is null, "Reject truncated reports.");
        wireless[0] = 0x01;
        Require(DualSenseBattery.BatteryStatus(wireless, true) is null, "Basic Bluetooth has no battery byte.");
        for (byte level = 0; level < 10; level++)
        {
            var discharge = DualSenseBattery.DecodeReading(level);
            var charging = DualSenseBattery.DecodeReading((byte)(level | 0x10));
            Require(discharge?.Text == $"{level * 10}–{level * 10 + 9}%" && discharge.IsLow(level * 10)
                && charging?.Text == discharge.Text && charging.Charging == ChargingState.Charging,
                $"Level {level} preserves its range on battery and external power.");
        }
        Require(DualSenseBattery.DecodeReading(0x0A) is { Text: "100%", IsTenPercentRange: false }
            && DualSenseBattery.DecodeReading(0x28) is { Text: "100%", Charging: ChargingState.Full },
            "Top level and explicit charging completion show 100%.");
        foreach (byte status in new byte[] { 0x0C, 0x1C, 0x2C, 0xA3, 0xB7, 0xFA })
            Require(DualSenseBattery.DecodeReading(status) is null, "No invented reading on error or unavailable battery.");
    }

    private static void DualSenseSources()
    {
        Require(BluetoothBattery.DecodeStatusPercent([2, 1, 0, 73]) == 73
            && BluetoothBattery.DecodeStatusPercent([3, 0x21, 0, 1, 0, 74]) == 74,
            "Optional BLE percentage is read after the power state and optional identifier.");
        Require(BluetoothBattery.DecodeStatusPercent([3, 1, 0, 10, 0]) is null
            && BluetoothBattery.DecodeStatusPercent([2, 1, 0, 255]) is null
            && BluetoothBattery.DecodeStatusPercent([0, 1, 0, 42]) is null
            && BluetoothBattery.DecodeStatusPercent([2, 0, 0, 0]) is null,
            "Missing fields, invalid levels and absent batteries cannot supply a percentage.");
        var direct = new BatteryReading("", 73);
        var charging = new BatteryReading("", Charging: ChargingState.Charging);
        var now = DateTimeOffset.UtcNow;
        Require(BluetoothBattery.LatestReading("", 98, now.AddMinutes(-1), 73, now, 1).Percent == 73
            && BluetoothBattery.LatestReading("", 73, now, 98, now.AddMinutes(-1), 1).Percent == 73,
            "The newer Bluetooth measurement wins.");
        var hid = DualSenseBattery.DecodeReading(0x17);
        var (reported, _) = WindowsDevices.ResolveDualSense([direct], "Windows", hid, "HID");
        Require(reported.Single() is { Text: "73%", Charging: ChargingState.Charging },
            "Use the reported percentage when HID supplies the charging state.");
        var (estimated, source) = WindowsDevices.ResolveDualSense([charging], "Windows", hid, "HID");
        Require(estimated.Single() is { Text: "70–79%", Charging: ChargingState.Charging } && source == "HID",
            "Fill a missing level without losing precision metadata.");
        Require(WindowsDevices.ResolveDualSense([new("", 100)], "Windows", hid, "HID").Readings.Single() == hid
            && WindowsDevices.ResolveDualSense([direct], "Windows", null, "HID").Readings.Single() == direct
            && WindowsDevices.ResolveDualSense([charging with { Percent = 73 }], "Windows",
                DualSenseBattery.DecodeReading(7), "HID").Readings.Single() == direct,
            "Discard conflicting cached data, clear stale charging and keep direct readings without HID.");
    }

    private static void DualSenseHistory()
    {
        using var folder = new ScratchFolder();
        var now = DateTimeOffset.UtcNow;
        var controller = Sample("DualSense", DeviceKind.Gamepad, DualSenseBattery.DecodeReading(0x07)!)
            with { BatterySource = "DualSense USB HID" };
        var states = new DeviceHistory().Update([controller], now);
        var icon = TrayIcon.Appearance(states.Single());
        var strip = TaskbarIndicators.GetIndicators(states, new AppSettings()).Single();
        Require(icon.Reading?.IsTenPercentRange == true && strip.Value == "70–79%" && strip.Description.Contains("70–79%"),
            "No fabricated midpoint on compact displays.");
        using var report = JsonDocument.Parse(DeviceDiagnostics.Report([controller], []));
        Require(report.RootElement[0].GetProperty("Charge").GetString() == "70–79%", "Diagnostics reports a range.");
        var store = new BatteryHistoryStore(Path.Combine(folder.Path, "latest.json"));
        store.Save(states);
        Require(store.Load().Single().Charge.Contains("70–79%"), "Last reading retains its range after restart.");
        string file = Path.Combine(folder.Path, "timeline.json");
        var timeline = new BatteryTimeline(file, now);
        timeline.Record([controller], now);
        timeline.Record([controller with { Readings = [new("", 75)] }], now.AddSeconds(15));
        var points = new BatteryTimeline(file, now.AddMinutes(1)).Snapshot.Single().Points;
        Require(points is [{ IsTenPercentRange: true, Percent: 75 }, { IsTenPercentRange: false, Percent: 75 }],
            "A reported value replaces an identical midpoint immediately and survives restart.");
    }

    private static void LastReadings()
    {
        using var folder = new ScratchFolder();
        string file = Path.Combine(folder.Path, "latest.json");
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var mouse = Sample("mouse", DeviceKind.Mouse, new BatteryReading("", 43, Charging: ChargingState.Charging));
        var xinput = Sample("xinput:0", DeviceKind.Gamepad, new BatteryReading("", Level: BatteryLevel.Low));
        var states = new DeviceHistory().Update([mouse, xinput], now);
        new BatteryHistoryStore(file).Save(states);
        var saved = new BatteryHistoryStore(file).Load();
        var restored = saved.Single();
        Require(restored.Device.Id == mouse.Id && restored.ObservedAt == now && !restored.IsCharging
            && restored.IsLastReading && restored.DisplayReadings.Single().Percent == 43, "Only the stable reading survives.");
        var resumed = new DeviceHistory(saved);
        Require(resumed.Update([mouse with { Readings = [] }], now.AddSeconds(15)).Single().IsLastReading,
            "A sleeping device still shows its saved charge.");
        Require(resumed.Update([Sample("mouse", DeviceKind.Mouse, new BatteryReading("", 42))],
            now.AddSeconds(30)).Single().DisplayReadings.Single().Percent == 42, "A fresh reading replaces the saved value.");
        File.WriteAllText(file, File.ReadAllText(file).Replace("\"Percent\":43,\"Level\":null", "\"Percent\":155,\"Level\":2"));
        Require(new BatteryHistoryStore(file).Load().Length == 0, "Invalid percentages cannot hide behind a valid level.");
    }

    private static void Timeline()
    {
        using var folder = new ScratchFolder();
        string file = Path.Combine(folder.Path, "timeline.json");
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var timeline = new BatteryTimeline(file, now);
        var headset = Sample("headset", DeviceKind.Headset,
            new BatteryReading("Left", 80), new BatteryReading("Right", 74));
        var xinput = Sample("xinput:0", DeviceKind.Gamepad, new BatteryReading("", Level: BatteryLevel.Low));
        var pad = Sample("pad", DeviceKind.Gamepad, new BatteryReading("", Level: BatteryLevel.Medium));
        timeline.Record([headset, xinput, pad], now);
        var first = timeline.Snapshot;
        timeline.Record([headset, pad], now.AddSeconds(15));
        Require(ReferenceEquals(first, timeline.Snapshot), "Unchanged polls are sampled without rewriting the snapshot.");
        timeline.Record([headset, pad], now.AddMinutes(5));
        var charging = headset with { Readings = [new("Left", 80, Charging: ChargingState.Charging), new("Right", 74)] };
        timeline.Record([charging, pad], now.AddMinutes(5).AddSeconds(15));

        var recovered = new BatteryTimeline(file, now.AddMinutes(6));
        var left = recovered.Snapshot.Single(series => series.Label == "Left");
        Require(left.Points.Select(point => point.Percent).SequenceEqual(new int?[] { 80, 80, 80 })
            && left.Points[^1].Charging, "Periodic charge and charging transitions survive restart.");
        Require(recovered.Snapshot.Single(series => series.DeviceId == "pad").Points.All(point =>
            point.Percent is null && point.Level == BatteryLevel.Medium), "A level-only controller retains its reported levels.");
        Require(recovered.Snapshot.All(series => series.DeviceId != xinput.Id), "Anonymous slots do not get a timeline.");
        Require(first.Single(series => series.Label == "Left").Points.Length == 1, "Published snapshots stay unchanged.");

        DateTimeOffset expired = now.AddDays(8);
        recovered.Record([], expired);
        Require(recovered.Snapshot.Count == 0 && new BatteryTimeline(file, expired).Snapshot.Count == 0,
            "Expired readings are removed from memory and disk.");
        Require(File.ReadAllText(file) == "[]", "Pruned history is persisted.");
    }

    private static void TimelineGaps()
    {
        using var folder = new ScratchFolder();
        string file = Path.Combine(folder.Path, "timeline.json");
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var timeline = new BatteryTimeline(file, now);
        var headset = Sample("headset", DeviceKind.Headset,
            new BatteryReading("Left", 80, ObservedAt: now), new BatteryReading("Right", 70, ObservedAt: now));
        timeline.Record([headset], now);
        var partial = headset with { Readings = [new("Left", 79), new("Right")] };
        timeline.Record([partial], now.AddMinutes(2));
        timeline.Record([headset], now.AddMinutes(3));
        Require(!timeline.Snapshot.Single(series => series.Label == "Right").Points[^1].HasLevel,
            "The original timestamp on a cached right-side value cannot fill a gap.");
        timeline.Record([headset with { Readings = [new("Left", 78), new("Right", 68)] }], now.AddMinutes(5));
        timeline.Record([], now.AddMinutes(6));
        var right = timeline.Snapshot.Single(series => series.Label == "Right").Points;
        Require(right.Select(point => point.Percent).SequenceEqual(new int?[] { 70, null, 68, null }),
            "A missing reading and a disconnect are recorded for that battery.");
        Require(!BatteryChart.Segments(right, percentages: true).Any(), "The chart breaks at explicit gaps.");
        Require(BatteryChart.Segments(timeline.Snapshot.Single(series => series.Label == "Left").Points, true).Count() == 2,
            "An independently reporting battery keeps its line.");
        Require(!BatteryChart.Segments([new(now, 60), new(now.AddMinutes(11), 59)], true).Any(),
            "The chart breaks across a long interruption even when no empty poll was recorded.");
    }

    private static void IndicatorOrder()
    {
        DeviceState[] devices = IndicatorDevices();
        var defaults = JsonSerializer.Deserialize<AppSettings>("""{"PinnedDevice":"mouse"}""")!.Normalize();
        var defaultsVisible = TaskbarIndicators.VisibleIndicators(TaskbarIndicators.GetIndicators(devices, defaults), 1);
        Require(defaultsVisible.Single().Kind == DeviceKind.Mouse, "Old settings preserve pinned-device priority.");
        var custom = (defaults with { TaskbarDeviceOrder = ["headset", "offline", "mouse", "keyboard"] })
            .MoveTaskbarDevice(["headset", "mouse", "keyboard"], "KEYBOARD", -1)
            .MoveTaskbarDevice(["headset", "keyboard", "mouse"], "keyboard", -1);
        var restored = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(custom))!.Normalize();
        Require(restored.TaskbarDeviceOrder.SequenceEqual(new[] { "keyboard", "offline", "headset", "mouse" }),
            "Reordering persists and keeps the missing device in its position.");
        var indicators = TaskbarIndicators.GetIndicators(devices, restored);
        Require(TaskbarIndicators.VisibleIndicators(indicators, 2).Select(item => item.Kind)
            .SequenceEqual(new[] { DeviceKind.Keyboard, DeviceKind.Headset }), "The first two manual choices fit.");
        Require(TaskbarIndicators.VisibleIndicators(indicators, 3).Select(item => item.Kind)
            .SequenceEqual(new[] { DeviceKind.Keyboard, DeviceKind.Headset, DeviceKind.Mouse }), "The strip displays manual order.");
        var hidden = restored with { TaskbarHiddenDevices = ["keyboard"] };
        Require(TaskbarIndicators.VisibleIndicators(TaskbarIndicators.GetIndicators(devices, hidden), 1)
            .Single().Kind == DeviceKind.Headset, "Hidden devices cannot take a slot.");

        var otherMouse = Sample("second-mouse", DeviceKind.Mouse, new BatteryReading("", 20));
        var oneMouse = restored with { TaskbarDeviceOrder = [otherMouse.Id, "mouse"], TaskbarOnePerKind = true };
        var mice = new DeviceHistory().Update([devices.Single(item => item.Device.Kind == DeviceKind.Mouse).Device,
            otherMouse], DateTimeOffset.UtcNow);
        Require(oneMouse.GetTaskbarDevices(mice).Single().Device.Id == otherMouse.Id, "One-per-type respects manual priority.");
    }

    private static void Panel()
    {
        var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var panel = new TrayPanel();
        DeviceState[] devices = IndicatorDevices();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        BatteryTimelineSeries[] timeline =
        [
            new("headset", "headset", "Left", 1, [new(now.AddMinutes(-60), 80), new(now.AddMinutes(-55), 79)]),
            new("headset", "headset", "Right", 1, [new(now.AddDays(-2), 73)]),
            new("pad", "DualSense", "", 1,
                [new(now.AddMinutes(-125), 85, IsTenPercentRange: true), new(now.AddMinutes(-120), 75, IsTenPercentRange: true)])
        ];
        var settings = new AppSettings();
        panel.SettingsChanged += change =>
        {
            settings = change(settings);
            panel.SetOptions(settings);
            panel.Render(devices, [], settings, true, timeline);
        };
        panel.SetOptions(settings);
        panel.Render(devices, [], settings, true, timeline);
        Click(Control<Button>("HistoryTab"));
        var picker = Control<ComboBox>("HistoryDevice");
        CheckPicker(picker);
        picker.SelectedIndex = 0;
        var charts = Control<StackPanel>("HistoryCharts");
        Require(Descendants(charts).OfType<TextBlock>().Any(label => label.Text.Contains("70–79%")),
            "The latest estimated reading shows its range in history.");
        picker.SelectedIndex = 1;
        Require(charts.Children.Count == 1, "Day view only contains batteries with points in the past day.");
        Click(Control<Button>("HistoryWeek"));
        Require(charts.Children.Count == 2, "Week view contains both reported headset batteries.");
        picker.SelectedIndex = 0;
        Require(charts.Children.Count == 1, "Selecting another device redraws the graph.");
        charts.Measure(new Size(370, 400));
        charts.Arrange(new Rect(0, 0, 370, charts.DesiredSize.Height));
        var graph = Descendants(charts).OfType<BatteryChart>().Single();
        int width = (int)Math.Ceiling(graph.ActualWidth);
        int height = (int)Math.Ceiling(graph.ActualHeight);
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(graph);
        var pixels = new byte[width * height * 4];
        bitmap.CopyPixels(pixels, width * 4, 0);
        Require(pixels.Where((_, index) => index % 4 == 3).Any(alpha => alpha > 0),
            "The WPF chart draws into a bitmap.");

        Click(Control<Button>("SettingsTab"));
        CheckPicker(Control<ComboBox>("TaskbarMonitor"));
        var slider = Control<Slider>("TaskbarLowCharge");
        slider.ApplyTemplate();
        Require(slider.Template.FindName("PART_Track", slider) is Track { Thumb: not null },
            "The themed slider still has an interactive track.");
        slider.Value = 23;
        Require(settings.TaskbarLowCharge == 23, "A change to the threshold reaches settings.");
        var options = Control<ItemsControl>("DeviceOptions");
        options.Measure(new Size(370, 450));
        options.Arrange(new Rect(0, 0, 370, options.DesiredSize.Height));
        options.UpdateLayout();
        var up = Descendants(options).OfType<Button>().Single(button => button.Name == "MoveEarlier"
            && Equals(button.Tag, "keyboard"));
        Require(up.IsEnabled, "An indicator can be moved using its up button.");
        Click(up);
        Require(settings.TaskbarDeviceOrder.SequenceEqual(new[] { "headset", "keyboard", "mouse" }),
            "Clicking up saves the device's new position.");
        Click(Control<Button>("ResetIndicatorOrder"));
        Require(settings.TaskbarDeviceOrder.Length == 0, "Reset restores automatic order.");
        application.Shutdown();

        T Control<T>(string name) where T : FrameworkElement => (T)panel.FindName(name);

        static void CheckPicker(ComboBox picker)
        {
            picker.Measure(new Size(350, 60));
            picker.Arrange(new Rect(0, 0, 350, 40));
            var popup = (Popup)picker.Template.FindName("PART_Popup", picker);
            Require(popup.Child is Border { Background: SolidColorBrush { Color.R: < 80 } }
                && picker.Foreground is SolidColorBrush { Color.R: > 200 }, "Dark picker and light text.");
            popup.Child.Measure(new Size(350, 250));
            popup.Child.Arrange(new Rect(0, 0, 350, 250));
            Require(picker.ItemContainerGenerator.ContainerFromIndex(0) is ComboBoxItem
                { Foreground: SolidColorBrush { Color.R: > 150 } }, "Drop-down choices keep a readable foreground.");
        }
    }

    private static DeviceState[] IndicatorDevices() => new DeviceHistory().Update(
        [Sample("headset", DeviceKind.Headset, new BatteryReading("", 80)),
            Sample("mouse", DeviceKind.Mouse, new BatteryReading("", 60)),
            Sample("keyboard", DeviceKind.Keyboard, new BatteryReading("", 40))], DateTimeOffset.UtcNow).ToArray();

    private static DeviceSample Sample(string id, DeviceKind kind, params BatteryReading[] readings) =>
        new(id, id, kind, "Test", readings, Wireless: true);

    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        for (int index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            yield return child;
            foreach (var descendant in Descendants(child))
                yield return descendant;
        }
    }

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private sealed class ScratchFolder : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("PrimeWatcherChecks-");
        public string Path => directory.FullName;
        public void Dispose() => directory.Delete(recursive: true);
    }
}
