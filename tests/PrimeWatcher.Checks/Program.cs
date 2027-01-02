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

internal static partial class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args is ["--performance"])
            return MeasurePerformance();
        using var logs = new ScratchFolder();
        AppLog.LogDirectory = logs.Path;
        var checks = new (string Name, Action Run)[]
        {
            ("Refresh preserves the last charge and history gap until a new reply", RefreshGap),
            ("Fast sources publish without disconnecting pending batteries", ProgressivePoll),
            ("Superseded scans cannot contribute late observations", SupersededScan),
            ("Manual refresh survives a reconnect and discards late replies", MonitorReconnect),
            ("Discovery cache, adaptive retries and wake-up bypass", PollCadence),
            ("Stable timeline snapshots and bounded timestamp-only writes", SnapshotReuse),
            ("Dense plots preserve extrema, real gaps, ranges and all CSV records", DenseChart),
            ("Device and USB session counters separate cached, filtered and missing replies", SessionDiagnostics),
            ("Export omits private names, paths, identifiers and labels", PrivateDiagnostics),
            ("Dedicated receivers retain one card after a failed open", ReceiverWithoutReply),
            ("Locked and damaged files preserve history and settings", StorageRecovery),
            ("Stale and disputed values do not produce live warnings", ReadingValidity),
            ("Paired batteries keep independent values and charging flags", BatteryParts),
            ("Logitech name timeouts preserve one connection", LogitechIdentity),
            ("Logitech HID++ separates coarse levels, timeouts and exact low reports", LogitechPercentages),
            ("Logitech wake-up lows stay out of alerts, history and indicators", LogitechWake),
            ("Charging targets change independently of snooze and quiet mode", ChargeTargets),
            ("Last confirmed change before a gap is included in CSV", LastPoint),
            ("Persistent docking failure slows retries until Explorer changes", DockFailures),
            ("Slow HID calls cannot block later scans or overlap", SlowHid),
            ("Ambiguous XInput slots retain independent battery levels", MultipleControllers),
            ("XInput slots do not retain charge", XInputSlots),
            ("G705 LIGHTSPEED discovery, HID++ queries and sleeping mouse", LogitechG705),
            ("An idle mouse keeps its last confirmed indicator across sleep and filtered replies", IdleMouse),
            ("Mouse sleep preserves the strip and tray only on the same receiver connection", MouseSleep),
            ("Disconnects, unconfirmed receivers and restarts clear taskbar and tray indicators", IndicatorConnections),
            ("CompX power reports and VXE receiver/cable selection", CompXProfiles),
            ("Galaxy100 uses only SONiX interface 02 and reports percentage only", GalaxyProfile),
            ("Dedicated receivers reject Windows fallback while silent", SilentReceivers),
            ("HyperX, SONiX and LIGHTSPEED match only known HID reports", ReceiverProfiles),
            ("Runtime forecast ignores gaps, charging and ranges", Forecast),
            ("Mouse runtime uses complete discharge steps and excludes sleep", MouseForecast),
            ("Sudden changes require independent battery readings", BatteryChanges),
            ("Icons and values share opacity, hover and per-device warnings", Opacity),
            ("Indicator options persist and respect thresholds", IndicatorCustomization),
            ("DualSense USB and Bluetooth reports preserve charge ranges", DualSenseReports),
            ("DualSense prefers reported percentages and fills missing levels", DualSenseSources),
            ("DualSense estimates stay labelled after restart", DualSenseHistory),
            ("Last readings survive restart for stable devices", LastReadings),
            ("Timeline samples, stores and prunes charge", Timeline),
            ("Timeline and chart preserve missing measurements", TimelineGaps),
            ("Battery alerts respect thresholds, snooze, quiet mode and saved settings", AlertChecks),
            ("History statistics, forecasts and CSV respect gaps and ranges", StatisticsChecks),
            ("Manual order controls indicator layout and capacity", IndicatorOrder),
            ("Taskbar glyph and percentage share a visual centre at common DPI settings", IndicatorAlignment),
            ("History and reorder controls work in the tray panel", Panel),
            ("Manual refresh distinguishes completed and pending cards", PartialPanel),
            ("Disconnected cards retain history but leave the strip selection and preview", OfflinePanel),
            ("Refresh actions and missing readings work in the tray panel", RefreshPanel),
            ("Legacy settings retain appearance, monitor and order across theme changes", ThemeSettings),
            ("Cards preserve order, readable charge states and per-part freshness", DeviceCards),
            ("Panel themes, strip presets and visibility controls work independently", PanelSettings),
            ("History follows the selected battery and preserves the viewport", BatteryNavigation),
            ("Panel sizing and scroll access adapt to display scale", PanelScale)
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
        Application.Current?.Shutdown();
        return failures == 0 ? 0 : 1;
    }

    private static void XInputSlots()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var history = new DeviceHistory();
        var xinput = Sample("xinput:0", DeviceKind.Gamepad, new BatteryReading("", Level: BatteryLevel.Low));
        var live = history.Update([xinput], now).Single();
        Require(live.HasCurrentReading && live.DisplayReadings.Single().Level == BatteryLevel.Low, "Current level is still displayed.");
        var pin = new AppSettings(PinnedDevice: live.Device.Id) { TaskbarHiddenDevices = [live.Device.Id] };
        Require(pin.Normalize() is { PinnedDevice: null, TaskbarHiddenDevices.Length: 0 },
            "Anonymous preferences never reach the settings file.");

        var missing = history.Update([xinput with { Readings = [] }], now.AddSeconds(15)).Single();
        Require(missing.DisplayReadings.Count == 0 && missing.ObservedAt is null, "A slot without live data has no old reading.");
        Require(history.Update([], now.AddSeconds(30)).Count == 0, "Disconnected slot is removed.");

        var connected = history.Update([xinput with { Name = "Another gamepad", Readings = [] }], now.AddSeconds(45)).Single();
        Require(connected.Connected && !connected.IsLastReading && connected.DisplayReadings.Count == 0,
            "Another gamepad cannot inherit charge from the previous connection.");
        Require(pin.ForConnections([connected]) is { PinnedDevice: null, TaskbarHiddenDevices.Length: 0 }
            && !TaskbarIndicators.GetIndicators([connected], pin).Single().Selected,
            "A new controller cannot inherit pinning or visibility.");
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
        byte[] status = [67, 4, 1];
        Task<byte[]?> Exchange(byte[] request, Func<byte[], int, bool> matches)
        {
            if (request[1] != 1 && status[0] == 0)
                return Task.FromResult<byte[]?>(null);
            Require(request[0] == 0x11 && request[1] == 1, "Use a long report addressed to the paired mouse.");
            byte[]? payload = request[2..] switch
            {
                [0, 0x0D, 0, 5] => null, // Name lookup timed out.
                [0, 0x0D, 0x10, 4] => legacy ? [0, 0, 0] : [8, 0, 0],
                [8, 0x0D, 0, 0] => [0, 3, 0],
                [8, 0x1D, 0, 0] => status,
                [0, 0x0D, 0x10, 0] => [6, 0, 0],
                [6, 0x0D, 0, 0] => [53, 50, 0],
                [6, 0x1D, 0, 0] => [100, 2, 0],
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
        status = [0, 0, 0];
        Require(!Query().HasBatteryReading, "An empty unified reply must not become 0% or a legacy value.");
        status = [0, 1, 0];
        Require(Query().Charge == "0%", "A genuine critical report remains valid.");
        legacy = true;
        Require(Query().Charge == "53%", "Standard battery query works when unified battery is absent.");
    }

    private static void IdleMouse()
    {
        using var folder = new ScratchFolder();
        var now = DateTimeOffset.UtcNow;
        var history = new DeviceHistory();
        var timeline = new BatteryTimeline(Path.Combine(folder.Path, "test.json"), now);
        var mouse = ReceiverBatteries.WithG705("test", null).Single();
        DeviceState Read(int seconds, int? percent, bool still)
        {
            var sample = percent is int value ? mouse with
            {
                Readings = [new("", value)], Receiver = ReceiverStatus.DeviceResponded, BatterySource = "Logitech HID++"
            } : mouse with { ProbeResult = "NoReading" };
            var at = now.AddSeconds(seconds);
            var state = history.Update([sample], at, mouseStill: still).Single();
            timeline.Record([state.Device], at);
            return state;
        }

        Require(Read(0, 79, false).Charge == "79%", "Read the live G705 percentage.");
        foreach (var time in new[] { 15, 30, 45, 600, 615, 630 })
        {
            var idle = Read(time, time == 15 ? null : 4, true);
            Require(idle.IsLastReading && idle.ObservedAt == now && !idle.IsCharging,
                "Idle reports cannot replace an accepted percentage.");
            var indicators = TaskbarIndicators.GetIndicators([idle], new());
            Require(indicators is [{ Value: "79%", Low: false, LastReading: true }],
                "Neither sleep nor a disputed low removes the confirmed reading.");
        }
        Require(timeline.Snapshot.Single().Points is [{ Percent: 79 }, { Percent: null }],
            "The forecast sees a gap instead of false discharge.");
        Require(Read(645, 78, false).Charge == "78%" && Read(660, 77, true).Charge == "77%",
            "Wake and normal slow discharge update immediately.");
        Require(Read(675, 9, true).IsLastReading && Read(690, 9, false).Checking
            && Read(705, 9, false).Checking && Read(720, 9, false).Charge == "9%",
            "Only independent active polls confirm an unexpected Logitech low.");
        var low = Read(735, 8, true);
        Require(TaskbarIndicators.GetIndicators([low], new()).Single().Low, "A genuine low stays visible when idle.");
    }

    private static void ReceiverProfiles()
    {
        var headset = new UsbHidInterface("test", "HyperX Cloud III Wireless", 0x03F0, 0x05B7, 0xFF13, 1, 3);
        Require(ReceiverBatteries.ProtocolForInterface(headset) == "HyperX Cloud III"
            && ReceiverBatteries.ProtocolForInterface(headset with { UsagePage = 0x000B, Usage = 5 }) is null
            && ReceiverBatteries.ProtocolForInterface(headset with { Product = 0x02CC }) is null,
            "The original Cloud III receiver uses a dedicated collection separate from the S model.");
        var packet = new byte[62];
        packet[0] = 0x66;
        packet[1] = 0x89;
        packet[4] = 83;
        Require(ReceiverBatteries.CloudIIILevel(packet) == null, "Reject sleeping headset data.");
        packet[3] = 1;
        Require(ReceiverBatteries.CloudIIILevel(packet) == 83 && ReceiverBatteries.CloudIIIStatus(packet) == null,
            "A valid battery response is not a charging response.");
        packet[1] = 0x0D;
        Require(ReceiverBatteries.CloudIIILevel(packet) == 83 && ReceiverBatteries.CloudIIILevel(packet[..5]) == null,
            "Alternate response id and truncated packets.");
        packet[4] = 255;
        Require(ReceiverBatteries.CloudIIILevel(packet) == null, "Reject invalid percentage.");
        packet[1] = 0x0C;
        packet[2] = 2;
        Require(ReceiverBatteries.CloudIIIStatus(packet) == 2, "Read full charge status.");
        foreach (ushort pid in new ushort[] { 0xC539, 0xC53A, 0xC53D, 0xC53F, 0xC541, 0xC545, 0xC54D })
            Require(ReceiverBatteries.ProtocolForInterface(new("usb", "Logitech", 0x046D, pid, 0xFF00, 2, 2))
                == "Logitech HID++", $"Supported LIGHTSPEED id {pid:X4}.");
        var keyboard = new UsbHidInterface("test", "Air75 V2", 0x19F5, 0x3245, 0xFF60, 0x61, 1);
        Require(ReceiverBatteries.ProtocolForInterface(keyboard) == "SONiX"
            && ReceiverBatteries.ProtocolForInterface(keyboard with { Usage = 2 }) == null,
            "Never query a different keyboard collection.");
        var reply = ReceiverBatteries.SonixQuery();
        Require(reply.Length == 33 && reply[^1] == 0x21 && ReceiverBatteries.SonixLevel(reply) == null,
            "A keyboard echo is not 0%.");
        reply[4] = 77;
        Require(ReceiverBatteries.SonixLevel(reply) == 77, "Read the level after the zero report ID.");
        reply[1] = 0xFF;
        Require(ReceiverBatteries.SonixLevel(reply) == null, "Reject the unsupported command reply.");
    }

    private static void Forecast()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var reading = new BatteryReading("", 60);
        var series = new BatteryTimelineSeries("mouse", "Mouse", "", 1,
            Enumerable.Range(0, 13).Select(i => new BatteryTimelinePoint(now.AddMinutes(i * 5 - 60), 66 - i / 2)).ToArray());
        Require(BatteryForecast.Estimate(series, reading, now) == TimeSpan.FromHours(10),
            "Six points per hour and 60% remaining give about ten hours.");
        var interrupted = series with { Points = [
            new(now.AddMinutes(-125), 98), new(now.AddMinutes(-120), 76, Charging: true),
            new(now.AddMinutes(-115), 90), new(now.AddMinutes(-110)), new(now.AddMinutes(-90), 70), .. series.Points] };
        Require(BatteryForecast.Estimate(interrupted, reading, now) == TimeSpan.FromHours(10),
            "Do not count drops across disconnects, charging or long pauses.");
        Require(BatteryForecast.Estimate(series with { Points = series.Points[^5..] }, reading, now) == null
            && BatteryForecast.Estimate(series, reading with { Charging = ChargingState.Charging }, now) == null
            && BatteryForecast.Estimate(series, DualSenseBattery.DecodeReading(6)!, now) == null
            && BatteryForecast.Estimate(series, reading, now.AddMinutes(11)) == null,
            "Require sufficient history and a current percentage.");
        var mouse = new DeviceHistory().Update([Sample("mouse", DeviceKind.Mouse, reading)], now).Single();
        Require(BatteryForecast.ForDevice(mouse, [series], now) == BatteryForecast.Learning
            && BatteryForecast.ForDevice(mouse, [series with { DeviceId = "other" }], now) == BatteryForecast.Learning
            && BatteryForecast.ForDevice(mouse with { Connected = false }, [series], now) == null,
            "The partial first interval does not count towards the mouse minimum.");
    }

    private static void MouseForecast()
    {
        var start = DateTimeOffset.UtcNow.AddDays(-1);
        var points = new List<BatteryTimelinePoint>();
        var at = start;
        int level = 90;
        points.Add(new(at, level));
        void Step(int minutes)
        {
            for (int i = 0; i < minutes; i += 5)
            {
                at = at.AddMinutes(5);
                if (i + 5 == minutes)
                    level -= 5;
                points.Add(new(at, level));
            }
        }
        Step(5); // partial initial step
        Step(60);
        at = at.AddMinutes(5);
        points.Add(new(at, level));
        points.Add(new(at.AddSeconds(15)));
        at = at.AddMinutes(1);
        points.Add(new(at, level));
        at = at.AddMinutes(4);
        points.Add(new(at, level));
        points.Add(new(at.AddMinutes(1)));
        at = at.AddHours(8);
        points.Add(new(at, level));
        Step(50);
        Step(60);
        Step(5); // outlier
        Step(60);
        var series = new BatteryTimelineSeries("mouse", "Mouse", "", 1, points.ToArray());
        var mouse = new DeviceHistory().Update([Sample("mouse", DeviceKind.Mouse, new BatteryReading("", level))], at).Single();
        Require(BatteryForecast.ForDevice(mouse, [series], at) == "Осталось ≈ 12 ч работы",
            "A 5% step per hour at 60% gives 12 working hours, excluding eight hours of sleep.");
        Require(BatteryForecast.ForDevice(mouse, [series with { DeviceId = "other" }], at) == BatteryForecast.Learning,
            "Only the matching device contributes.");
        var sparse = series with { Points = points.Where(p => p.At >= at.AddMinutes(-125)).ToArray() };
        Require(BatteryForecast.ForDevice(mouse, [sparse], at) == BatteryForecast.Learning,
            "Two steps and an outlier are not enough to forecast.");
        var cycles = new List<BatteryTimelinePoint>();
        for (int i = 0; i < 3; i++)
        {
            var t = start.AddHours(i * 4);
            cycles.AddRange([new(t, 100, Charging: true), new(t.AddMinutes(1), 100), new(t.AddMinutes(2), 95),
                new(t.AddMinutes(7), 95), new(t.AddMinutes(12)), new(t.AddMinutes(122), 95),
                new(t.AddMinutes(127), 95), new(t.AddMinutes(132), 90)]);
        }
        Require(BatteryForecast.Estimate(series with { Points = cycles.ToArray() }, new("", 90), cycles[^1].At, mouse: true)
            == TimeSpan.FromHours(6), "Count ten minutes before the gap marker and ten after reconnecting, excluding sleep.");
    }

    private static void BatteryChanges()
    {
        var history = new DeviceHistory();
        var now = DateTimeOffset.UtcNow;
        DeviceState Read(int seconds, int level, int? observed = null, ChargingState charging = ChargingState.Unknown) =>
            history.Update([Sample("mouse", DeviceKind.Mouse, new BatteryReading("", level,
                ObservedAt: observed.HasValue ? now.AddSeconds(observed.Value) : null, Charging: charging))],
                now.AddSeconds(seconds)).Single();
        Require(Read(0, 45).Charge == "45%" && Read(10, 70).Charge == "45%" && Read(20, 75).Charge == "45%",
            "45 to 70 to 75 is not a confirmed increase.");
        var cached = Read(50, 75, 20);
        Require(cached.ObservedAt == now && cached.LastReadings.Single().Percent == 45 && Read(55, 75, 20).Charge == "45%",
            "Repeated cached notifications don't count or refresh the last saved value.");
        Require(Read(60, 75).Charge == "45%" && Read(75, 75).Charge == "75%", "Repeated real readings correct the baseline.");
        Require(Read(90, 12).Charge == "75%" && Read(105, 75).Charge == "75%" && Read(120, 12).Charge == "75%"
            && Read(135, 12).Charge == "12%", "An isolated false low is ignored, a confirmed drop is shown.");
        Require(Read(150, 17, charging: ChargingState.Charging).IsCharging && Read(165, 16).Charge == "16%"
            && Read(180, 90, 130).Charge == "16%" && Read(900, 95).Charge == "95%",
            "Normal charging, stale reports and long disconnections are handled separately.");
        var pair = new DeviceHistory();
        pair.Update([Sample("buds", DeviceKind.Headset, new("Left", 55), new("Right", 85))], now);
        var next = pair.Update([Sample("buds", DeviceKind.Headset, new("Left", 90), new("Right", 84))],
            now.AddSeconds(15)).Single();
        Require(next.DisplayReadings[0].Percent == 55 && next.DisplayReadings[1].Percent == 84,
            "An outlier in one battery does not delay a different battery.");
        using var folder = new ScratchFolder();
        var timeline = new BatteryTimeline(Path.Combine(folder.Path, "test.json"), now);
        var monitor = new DeviceHistory();
        foreach (var (second, percent) in new[] { (0, 45), (75, 70), (85, 75), (100, 45) })
        {
            var at = now.AddSeconds(second);
            var states = monitor.Update([Sample("mouse", DeviceKind.Mouse, new BatteryReading("", percent))], at);
            timeline.Record(states.Select(s => s.Device), at);
        }
        Require(timeline.Snapshot.Single().Points is [{ Percent: 45 }],
            "Rejected jumps are absent from history even after a sample interval for changes.");
    }

    private static void Opacity()
    {
        var settings = new AppSettings { Indicators = new() { ValueTransparency = 65, Low = IndicatorColor.Lilac } }
            .WithDeviceSettings("keyboard", new(null, 40));
        var row = new StackPanel();
        TaskbarIndicators.RenderPreview(row, IndicatorDevices(), settings);
        var cells = row.Children.Cast<TaskbarIndicators.IndicatorCell>().ToArray();
        var values = Descendants(row).OfType<TextBlock>().ToArray();
        Require(cells[2].Opacity == 1, "The per-device low threshold reveals the entire indicator regardless of colour.");
        if (!SystemParameters.HighContrast)
        {
            Require(cells[0].Opacity == 0.35 && values[0].Opacity == 1
                && Descendants(cells[0]).OfType<System.Windows.Shapes.Path>().Single().Opacity == 1,
                "The shared parent dims icon and text exactly once.");
            cells[0].Reveal(true);
            Require(cells[0].Opacity == 1 && cells[1].Opacity == 0.35, "Hover affects only one device.");
            cells[0].Reveal(false);
            Require(cells[0].Opacity == 0.35, "Leaving restores transparency.");
        }
        Require(TaskbarIndicators.HoveredIndex(126, 20, 250, 45, 2) == 1
            && TaskbarIndicators.HoveredIndex(124, 20, 250, 45, 2) == 0
            && TaskbarIndicators.HoveredIndex(250, 20, 250, 45, 2) == -1
            && TaskbarIndicators.HoveredIndex(0, -1, 250, 45, 2) == -1, "Use scaled window coordinates.");
        TaskbarIndicators.RenderPreview(row, IndicatorDevices(), settings with
        {
            TaskbarLowCharge = 60,
            Indicators = settings.Indicators with { ValueTransparency = 100, UseColors = false }
        });
        var hidden = row.Children.Cast<TaskbarIndicators.IndicatorCell>().ToArray();
        Require(hidden[0].Opacity == (SystemParameters.HighContrast ? 1 : 0) && hidden[1].Opacity == 1,
            "The global threshold reveals the entire indicator with colours disabled.");
        TaskbarIndicators.RenderPreview(row, IndicatorDevices(), settings with { TaskbarShowValues = false });
        var icons = row.Children.Cast<TaskbarIndicators.IndicatorCell>().ToArray();
        Require(!Descendants(row).OfType<TextBlock>().Any() && icons[0].Opacity == (SystemParameters.HighContrast ? 1 : 0.35)
            && icons[2].Opacity == 1, "Transparency and warnings also work in icons-only mode.");
        icons[0].Reveal(true);
        Require(icons[0].Opacity == 1, "Hover reveals an icon even without text.");
    }

    private static void IndicatorCustomization()
    {
        var old = JsonSerializer.Deserialize<AppSettings>("{}")!.Normalize();
        Require(old.Indicators == new IndicatorOptions(), "Older settings use defaults.");
        var options = new IndicatorOptions { High = IndicatorColor.Lilac, IconSize = 22, FontSize = 17, Spacing = 24, ValueTransparency = 55 };
        var restored = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(old with { Indicators = options }))!.Normalize();
        Require(restored.Indicators == options && (options with { IconSize = 500, FontSize = 0, Spacing = -1 }).Normalize()
            is { IconSize: 22, FontSize: 10, Spacing: 4 }, "Options persist and invalid sizes get clamped.");
        Require(options.ColorFor(new("", 25), false, false, 25) == IndicatorColor.Red
            && options.ColorFor(new("", 50), false, false, 15) == IndicatorColor.Amber
            && options.ColorFor(new("", 51), false, false, 15) == IndicatorColor.Lilac
            && options.ColorFor(new("", 9), true, false, 15) == IndicatorColor.Blue
            && options.ColorFor(new("", 9), false, true, 15) == IndicatorColor.Auto,
            "Low threshold, midpoint, high, charging and saved states are distinct.");
        Require(options.ItemWidth(true, true) > options.ItemWidth(true, false)
            && options.ItemWidth(true, false) > old.Indicators.ItemWidth(true, false),
            "The strip reserves more room for large values and ranges.");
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
        using var report = JsonDocument.Parse(DeviceDiagnostics.Report(states, []));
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

        Require(new BatteryTimeline(file, now.AddDays(89)).Snapshot.Count > 0, "Long-term history survives a restart.");
        DateTimeOffset expired = now.AddDays(91);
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

    private static void AlertChecks()
    {
        var alerts = new BatteryAlerts();
        var settings = new AppSettings().WithDeviceSettings("audio", new("Гарнитура", 17));
        DateTimeOffset now = DateTimeOffset.UtcNow;
        BatteryAlert? Read(int percent, ChargingState charge = ChargingState.Unknown, bool quiet = false,
            DateTimeOffset? at = null, BatteryTimelineSeries[]? series = null)
        {
            var sample = Sample("audio", DeviceKind.Headset, new BatteryReading("", percent, ObservedAt: at, Charging: charge));
            return alerts.Check([new DeviceState(sample, true, [], now)], settings, series ?? [], now, quiet);
        }

        Require(Read(100) is null && Read(18) is null && Read(17, quiet: true) is null &&
            Read(17, at: now.AddHours(-1)) is null, "No startup full, stale or full-screen warning.");
        Require(Read(17) is { Name: "Гарнитура", CanSnooze: true } && Read(18) is null && Read(17) is null,
            "The device threshold applies once, even when the value fluctuates.");
        alerts.Snooze("audio", now);
        now = now.AddMinutes(59);
        Require(Read(12) is null, "Snoozed notifications stay quiet.");
        now = now.AddMinutes(1);
        Require(Read(12) is not null && Read(12) is null, "One reminder after an hour.");
        Require(Read(10, ChargingState.Charging) is null && Read(100, ChargingState.Full, true) is null
            && Read(100) is { CanSnooze: false } && Read(100) is null, "Charging suppresses low alerts and completion is deferred.");
        settings = settings.WithDeviceSettings("audio", new(null, null, new(Steps: true, Target: 80)));
        Require(Read(20) is not null && Read(15) is null && Read(10) is not null && Read(5) is not null && Read(9) is null,
            "Step warnings only occur when reaching a lower step.");
        Require(Read(79, ChargingState.Charging) is null && Read(80, ChargingState.Charging) is not null
            && Read(81, ChargingState.Charging) is null && Read(100) is null, "One alert at the chosen target.");
        settings = settings.WithDeviceSettings("audio", new(null, null, new(Enabled: false), Hidden: true));
        settings = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(settings))!.Normalize();
        Require(Read(3) is null && settings.PerDevice["audio"].Hidden, "Individual mute and hidden flags persist.");
        settings = new AppSettings { NotificationsEnabled = false };
        Require(Read(4) is null, "Master switch prevents notifications.");
        settings = new AppSettings().WithDeviceSettings("audio", new(null, null, new(Low: false, OneHour: true)));
        BatteryTimelineSeries[] data = [new("audio", "audio", "", 1,
            [new(now.AddMinutes(-30), 8), new(now.AddMinutes(-20), 7), new(now.AddMinutes(-10), 6), new(now, 5)])];
        Require(Read(5, series: data) is { CanSnooze: true } && Read(5, series: data) is null, "One-hour warning uses the forecast.");
    }

    private static void StatisticsChecks()
    {
        var now = DateTimeOffset.UtcNow;
        BatteryTimelinePoint[] points =
        [
            new(now.AddMinutes(-90), 94), new(now.AddMinutes(-85), 95, Charging: true),
            new(now.AddMinutes(-80), 98, Charging: true), new(now.AddMinutes(-75), 100),
            new(now.AddMinutes(-65), 99), new(now.AddMinutes(-55), 98), new(now.AddMinutes(-45), 97),
            new(now.AddMinutes(-44)), new(now.AddMinutes(-10), 60), new(now, 60, Charging: true)
        ];
        var stats = BatteryStatistics.Calculate(points);
        Require(stats.Sessions == 2 && stats.AverageCharge == TimeSpan.FromMinutes(10)
            && stats.LastFull == now.AddMinutes(-75) && stats.DrainPerHour == 6,
            "A partial charge and missing samples cannot inflate the averages.");
        Require(BatteryStatistics.Calculate(points[..^1]).SinceCharge == TimeSpan.FromMinutes(30),
            "Exclude unobserved time after the last charge.");
        var ranges = new BatteryTimelineSeries("id", "name", "L;R", 1,
            [new(now.AddDays(-40), 88), new(now, 75, IsTenPercentRange: true)]);
        using var output = new StringWriter();
        BatteryStatistics.Export(output, "=test", [ranges], now.AddDays(-30), now);
        Require(output.ToString().Contains(";70;79;") && !output.ToString().Contains(";88;")
            && output.ToString().Contains("'=test") && output.ToString().Contains("\"L;R\""),
            "CSV respects the selected period, quotes fields, protects formula-like names and preserves ranges.");
        var old = new BatteryTimelineSeries("id", "name", "", 1,
            [new(now.AddDays(-9), 98), new(now.AddDays(-9).AddMinutes(10), 97),
             new(now.AddDays(-9).AddMinutes(20), 96), new(now.AddDays(-9).AddMinutes(30), 95), new(now, 93)]);
        Require(BatteryForecast.Estimate(old, new("", 93), now) is null, "Forecast only learns from the last week.");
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

    private static void IndicatorAlignment()
    {
        var devices = new DeviceHistory().Update([Sample("mouse", DeviceKind.Mouse, new BatteryReading("", 20))],
            DateTimeOffset.UtcNow);
        foreach (double scale in new[] { 1, 1.25, 1.5, 1.75, 2 })
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, UseLayoutRounding = true };
            VisualTreeHelper.SetRootDpi(row, new DpiScale(scale, scale));
            TaskbarIndicators.RenderPreview(row, devices, new AppSettings());
            row.Background = Brushes.Transparent;
            row.Measure(new Size(400, 60));
            row.Arrange(new Rect(row.DesiredSize));
            int width = (int)Math.Ceiling(row.ActualWidth * scale);
            int height = (int)Math.Ceiling(row.ActualHeight * scale);
            var bitmap = new RenderTargetBitmap(width, height, 96 * scale, 96 * scale, PixelFormats.Pbgra32);
            bitmap.Render(row);
            var pixels = new byte[width * height * 4];
            bitmap.CopyPixels(pixels, width * 4, 0);
            var label = Descendants(row).OfType<TextBlock>().Single();
            int split = (int)(label.TranslatePoint(new Point(-2, 0), row).X * scale);
            double Midpoint(int left, int right)
            {
                int top = height, bottom = -1;
                for (int y = 0; y < height; y++)
                for (int x = left; x < right; x++)
                    if (pixels[(y * width + x) * 4 + 3] > 90)
                    {
                        top = Math.Min(top, y);
                        bottom = Math.Max(bottom, y);
                    }
                Require(top <= bottom, "Both parts of the indicator must render.");
                return (top + bottom) / 2.0;
            }
            double glyph = Midpoint(0, split), text = Midpoint(split, width);
            double centre = (height - 1) / 2.0;
            Require(Math.Abs(glyph - text) <= 1 && Math.Abs(glyph - centre) <= 1 && Math.Abs(text - centre) <= 1,
                $"At {scale:P0}, glyph {glyph} and text {text} should be within one pixel of centre {centre}.");
        }
    }

    private static void Panel()
    {
        _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var panel = new TrayPanel();
        panel.SetOptions(new AppSettings());
        string version = typeof(TrayPanel).Assembly.GetName().Version!.ToString(3);
        panel.SetUpdateVersion(version, false);
        Require(Control<CheckBox>("AutoStart") is { IsEnabled: false, IsChecked: false }
            && Control<TextBlock>("AutoStartHint").Visibility == Visibility.Visible, "Portable mode explains unavailable startup.");
        panel.SetUpdateVersion(version, true);
        Require(Control<CheckBox>("AutoStart").IsEnabled, "An installed copy can change startup.");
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
        var root = (FrameworkElement)panel.Content;
        root.Measure(new Size(432, 600));
        root.Arrange(new Rect(0, 0, 432, root.DesiredSize.Height));
        root.UpdateLayout();
        var cards = Control<ItemsControl>("Devices");
        Require(Descendants(cards).OfType<ProgressBar>().Any(bar => bar.Value == 80), "Card displays the reported charge.");
        var menu = Descendants(cards).OfType<ToggleButton>().First();
        menu.IsChecked = true;
        root.UpdateLayout();
        Click(Descendants(cards).OfType<Button>().First(b => Equals(b.Content, "Настроить") && Equals(b.Tag, "headset")));
        Control<CheckBox>("DeviceHour").IsChecked = true;
        Control<ComboBox>("TargetCharge").SelectedIndex = 1;
        Click(Control<Button>("SaveDeviceOptions"));
        Require(settings.PerDevice["headset"].Alerts is { OneHour: true, Target: 90 }, "Device alert preferences are saved.");
        root.UpdateLayout();
        Click(Descendants(cards).OfType<Button>().First(b => Equals(b.Tag, "headset") && b.Content is DockPanel));
        Require(Control<ComboBox>("HistoryDevice").SelectedIndex == 1, "The device opens its own history.");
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
        Click(Control<Button>("HistoryMonth"));
        Click(Control<Button>("HistoryQuarter"));
        Require(Control<Button>("ExportHistory").IsEnabled && Equals(Control<Button>("HistoryQuarter").Tag, "Selected"),
            "Longer periods support CSV export.");
        picker.SelectedIndex = 0;
        Require(charts.Children.Count == 1, "Selecting another device redraws the graph.");
        charts.Measure(new Size(370, 400));
        charts.Arrange(new Rect(0, 0, 370, charts.DesiredSize.Height));
        var graph = Descendants(charts).OfType<BatteryChart>().Single();
        Require(graph.Describe(now.AddMinutes(-120)).Contains("70–79%") && graph.Describe(now).Contains("Нет замера"),
            "Hover labels preserve ranges and gaps.");
        graph.Zoom(1, true);
        var zoom = graph.View;
        panel.Render(devices, [], settings, true, [.. timeline, new("extra", "Z", "", 1, [new(now, 45)])]);
        Click(Control<Button>("HistoryTab"));
        Require(Descendants(charts).OfType<BatteryChart>().Single().View == zoom, "A new scan preserves the selected chart zoom.");
        int width = (int)Math.Ceiling(graph.ActualWidth);
        int height = (int)Math.Ceiling(graph.ActualHeight);
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(graph);
        var pixels = new byte[width * height * 4];
        bitmap.CopyPixels(pixels, width * 4, 0);
        Require(pixels.Where((_, index) => index % 4 == 3).Any(alpha => alpha > 0),
            "The WPF chart draws into a bitmap.");

        Click(Control<Button>("SettingsTab"));
        root.UpdateLayout();
        var master = Control<CheckBox>("Notifications");
        master.IsChecked = false;
        master.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
        Require(!settings.NotificationsEnabled && !Control<CheckBox>("QuietFullscreen").IsEnabled,
            "Master switch disables notification settings.");
        Click(panel.StripTab);
        root.UpdateLayout();
        CheckPicker(Control<ComboBox>("TaskbarMonitor"));
        CheckPicker(Control<ComboBox>("HighColor"));
        Control<Slider>("IconSize").Value = 22;
        Control<Slider>("ValueSize").Value = 17;
        Control<Slider>("ItemSpacing").Value = 19;
        Control<Slider>("ValueTransparency").Value = 65;
        Control<ComboBox>("HighColor").SelectedValue = IndicatorColor.Lilac;
        Require(settings.Indicators is { IconSize: 22, FontSize: 17, Spacing: 19, ValueTransparency: 65, High: IndicatorColor.Lilac }
            && Descendants(Control<StackPanel>("IndicatorPreview")).OfType<TextBlock>().Any(label => label.FontSize == 17),
            "Size and colour controls update settings and preview.");
        Click(Control<Button>("ResetAppearance"));
        Require(settings.Indicators == new IndicatorOptions(), "Reset restores only appearance defaults.");
        var slider = Control<Slider>("TaskbarLowCharge");
        slider.ApplyTemplate();
        Require(slider.Template.FindName("PART_Track", slider) is Track { Thumb: not null },
            "The themed slider still has an interactive track.");
        slider.Value = 23;
        Require(settings.TaskbarLowCharge == 23, "A change to the threshold reaches settings.");
        Click(panel.OrderTab);
        root.UpdateLayout();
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
        settings = settings with { NotificationsEnabled = true };
        panel.Render(devices, [], settings, true, timeline);
        string? snoozed = null;
        panel.SnoozeRequested += id => snoozed = id;
        var alert = new BatteryAlert("keyboard", "Keyboard", "Низкий заряд · 12%", true, true);
        panel.ShowAlertChoices([alert, alert with { Id = "mouse", Name = "Mouse" }], true);
        Click((Button)Control<StackPanel>("AlertChoices").Children[0]);
        Click(Control<Button>("SnoozeAlert"));
        Require(snoozed == "keyboard" && Control<Border>("AlertCard").Visibility == Visibility.Collapsed,
            "The reminder action targets the device in the notification.");
        panel.ShowAlert(alert);
        Click(Control<Button>("MuteAlert"));
        Require(settings.PerDevice["keyboard"].Alerts is { Enabled: false }, "Mute persists for the alerted device.");
        root.UpdateLayout();
        Click(Descendants(cards).OfType<Button>().First(b => Equals(b.Tag, "keyboard") && Equals(b.Content, "Скрыть из списка")));
        Require(Control<ItemsControl>("HiddenDevices").Items.Count == 1 && cards.Items.Count == 2
            && settings.PerDevice["keyboard"].Alerts is { Enabled: false }, "Hiding a card preserves its settings.");
        panel.Hide();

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
