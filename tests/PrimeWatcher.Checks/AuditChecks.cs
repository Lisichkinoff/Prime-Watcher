using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using PrimeWatcher;

internal static partial class Program
{
    private static void StorageRecovery()
    {
        using var folder = new ScratchFolder();
        var now = DateTimeOffset.UtcNow;
        var a = Sample("A", DeviceKind.Keyboard, new BatteryReading("", 90));
        var b = Sample("B", DeviceKind.Mouse, new BatteryReading("", 33));
        var changed = a with { Readings = [new("", 89)] };
        foreach (bool restartWhileLocked in new[] { false, true })
        {
            string path = Path.Combine(folder.Path, $"line-{restartWhileLocked}.json");
            string last = Path.Combine(folder.Path, $"latest-{restartWhileLocked}.json");
            var timeline = new BatteryTimeline(path, now);
            timeline.Record([a, b], now);
            timeline.Record([changed, b], now.AddMinutes(6));
            var store = new BatteryHistoryStore(last);
            store.Save(new DeviceHistory().Update([a, b], now));
            var at = now.AddMinutes(7);
            var current = new DeviceHistory().Update([changed], at);
            using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
            using (File.Open(last, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                timeline = new BatteryTimeline(path, at);
                store = new BatteryHistoryStore(last);
                Require(store.Load().Length == 0 && timeline.Snapshot.Count == 0, "Inputs are locked.");
                if (restartWhileLocked)
                {
                    timeline.Record([changed], at);
                    store.Save(current);
                    timeline = new BatteryTimeline(path, at);
                    store = new BatteryHistoryStore(last);
                    Require(store.Load().Single().ObservedAt == at && timeline.Snapshot.Count == 1, "Pending data survives restart.");
                }
            }
            timeline.Record([changed], at);
            store.Save(current);
            for (int i = 0; i < 2; i++)
            {
                var saved = new BatteryTimeline(path, at).Snapshot;
                var latest = new BatteryHistoryStore(last).Load();
                Require(saved.Count == 2 && saved.Sum(s => s.Points.Length) == 5
                    && saved.Single(s => s.DeviceId == "A").Points.Last().At == at, "Exactly five points across both series.");
                Require(latest.Length == 2 && latest.Single(s => s.Device.Id == "A").ObservedAt == at,
                    "Both devices and the most recent timestamp survive recovery.");
            }
            File.WriteAllText(path, "{broken");
            timeline = new BatteryTimeline(path, at);
            Require(timeline.Snapshot.Count == 2, "Valid backup restored after corruption.");
            timeline.Record([a, b], at);
            Require(File.ReadAllText(Directory.GetFiles(folder.Path, Path.GetFileName(path) + ".*.corrupt").Single())
                == "{broken", "Original damaged bytes retained.");
        }

        string settings = Path.Combine(folder.Path, "settings.json");
        new AppSettings(false, true, "A").Save(path: settings);
        using (File.Open(settings, FileMode.Open, FileAccess.Read, FileShare.None))
            Require(AppSettings.TryLoad(out _, settings) is null, "A locked settings file cannot authorize startup registration.");
        Require(AppSettings.TryLoad(out _, settings) is { AutoStart: false, PinnedDevice: "A" }, "Preferences recover after unlock.");
        string blocked = Path.Combine(folder.Path, "blocked.json");
        var line = new BatteryTimeline(blocked, now);
        using (File.Create(blocked + ".tmp"))
        {
            line.Record([a], now);
            Require(line.WriteFailed && !File.Exists(blocked), "Failed temporary write doesn't replace the original.");
        }
        line.Record([a], now.AddMinutes(1));
        Require(!line.WriteFailed && new BatteryTimeline(blocked, now.AddMinutes(1)).Snapshot.Count == 1,
            "An unchanged value is retried after a failed write.");
    }

    private static void ReadingValidity()
    {
        var now = DateTimeOffset.UtcNow;
        var history = new DeviceHistory();
        var alerts = new BatteryAlerts();
        var low = Sample("buds", DeviceKind.Headset, new BatteryReading("", 8, ObservedAt: now)) with { BatterySource = "BLE" };
        var settings = new AppSettings();
        var initial = history.Update([low], now);
        Require(alerts.Check(initial, settings, [], now, true) is null, "Quiet mode suppresses the initial warning.");
        var disputed = history.Update([low with { Readings = [new("", 86)], BatterySource = "Windows" }], now.AddSeconds(15));
        Require(disputed.Single() is { Checking: true, Device.BatterySource: "BLE", ObservedAt: var observed }
            && observed == now && alerts.Check(disputed, settings, [], now.AddSeconds(15), false) is null,
            "A rejected Windows jump neither rewrites the BLE source nor triggers a warning.");
        var repeat = history.Update([low], now.AddSeconds(20));
        Require(repeat.Single().Checking && alerts.Check(repeat, settings, [], now.AddSeconds(20), false) is null,
            "Replaying the original notification doesn't resolve the dispute.");
        var confirmed = history.Update([low with { Readings = [new("", 8)] }], now.AddSeconds(30));
        Require(alerts.Check(confirmed, settings, [], now.AddSeconds(30), false) is not null
            && alerts.Check(confirmed, settings, [], now.AddSeconds(31), false) is null, "Confirmed low charge fires once.");
        var later = now.AddMinutes(11);
        var stale = history.Update([low], later).Single();
        Require(!stale.HasCurrentReading && stale.IsLastReading && stale.Detail.Contains("Последний замер")
            && stale.ObservedAt == now.AddSeconds(30), "Old cache never refreshes a measurement.");
    }

    private static void BatteryParts()
    {
        var history = new DeviceHistory();
        var now = DateTimeOffset.UtcNow;
        var pair = Sample("pair", DeviceKind.Headset, new("Left", 12), new("Right", 83, Charging: ChargingState.Charging));
        var state = history.Update([pair], now);
        Require(TaskbarIndicators.GetIndicators(state, new()).Single() is
            { Value: "12%", Charging: false, Color: IndicatorColor.Red, Low: true }
            && state.Single().Charge.Contains("83%"), "A separate charging earbud cannot change the low earbud's colour.");
        history.Update([pair with { Readings = [new("Left", 11)] }], now.AddSeconds(15));
        Require(history.Update([], now.AddSeconds(30)).Single().LastReadings is
            [{ Percent: 11 }, { Percent: 83, ObservedAt: var right }] && right == now, "Missing earbud keeps its own time.");

        history = new();
        history.Update([pair with { Readings = [new("Main", 80), new("Main", 10)] }], now);
        history.Update([pair with { Readings = [new("Main", 79), new("Main")] }], now.AddSeconds(15));
        Require(history.Update([], now.AddSeconds(30)).Single().LastReadings is [{ Percent: 79 }, { Percent: 10 }],
            "Equal labels retain independent readings.");
        history = new();
        history.Update([pair with { Readings = [new("Main", 80) { BatteryId = 9 }, new("Main", 10) { BatteryId = 4 }] }], now);
        var partial = history.Update([pair with { Readings = [new("Main", 9) { BatteryId = 4 }] }], now.AddSeconds(15));
        Require(partial.Single().LastReadings is [{ Percent: 80 }, { Percent: 9, Ordinal: 2 }],
            "The battery identifier takes precedence over position.");
    }

    private static void LogitechIdentity()
    {
        DeviceSample Mouse(string? name)
        {
            Task<byte[]?> Exchange(byte[] command, Func<byte[], int, bool> matches)
            {
                if (command[1] != 1)
                    return Task.FromResult<byte[]?>(null);
                byte[]? data = command[2..] switch
                {
                    [0, 13, 0, 5] => [2], [2, 45, 0, 0] => [3], [2, 13, 0, 0] => [3],
                    [2, 29, 0, 0] => name is null ? null : System.Text.Encoding.UTF8.GetBytes(name),
                    [0, 13, 16, 4] => [8], [8, 13, 0, 0] => [0, 3], [8, 29, 0, 0] => [73, 4, 0],
                    _ => null
                };
                if (data is null)
                    return Task.FromResult<byte[]?>(null);
                var response = new byte[20];
                Array.Copy(command, response, 4);
                data.CopyTo(response, 4);
                Require(matches(response, response.Length), "Expected HID++ reply.");
                return Task.FromResult<byte[]?>(response);
            }
            return ReceiverBatteries.QueryLogitechAsync("test", false, Exchange).GetAwaiter().GetResult()!.Single();
        }
        var now = DateTimeOffset.UtcNow;
        var history = new DeviceHistory();
        var first = Mouse("ABC");
        history.Update([first], now);
        var next = history.Update([Mouse(null)], now.AddSeconds(15));
        Require(next.Single().Device.Id == first.Id && next.Single().Device.Name == "ABC"
            && TaskbarIndicators.GetIndicators(next, new()).Length == 1, "A temporary name failure keeps the same device.");
        history.Update([], now.AddSeconds(30));
        Require(!history.Update([Mouse(null)], now.AddSeconds(45)).Single(d => d.Connected).Device.HasStableIdentity,
            "An unknown new connection cannot borrow the previous key.");
        Require(history.Update([Mouse("XYZ")], now.AddMinutes(1)).Single(d => d.Connected).Device.Id != first.Id,
            "A different named mouse has its own history.");
    }

    private static void LogitechPercentages()
    {
        foreach (var pid in new[] { "C52B", "C532", "C534", "C539", "C53A", "C53D", "C53F", "C541",
            "C545", "C547", "C548", "C54D" })
            Require(ReceiverBatteries.IsLogitechReceiverMouse(DeviceKind.Mouse, $@"HID\VID_046D&PID_{pid}&MI_00", false),
                $"Do not read a Windows mouse percentage from receiver {pid}.");
        Require(ReceiverBatteries.IsLogitechReceiverMouse(DeviceKind.Mouse, "HID", true)
            && !ReceiverBatteries.IsLogitechReceiverMouse(DeviceKind.Mouse, "BTHLE", true)
            && !ReceiverBatteries.IsLogitechReceiverMouse(DeviceKind.Keyboard, "HID", true)
            && !ReceiverBatteries.IsLogitechReceiverMouse(DeviceKind.Mouse, @"HID\VID_3554&PID_F503", false),
            "Receiver exclusion stays scoped to Logitech USB mice.");

        DeviceSample Query(byte? unified, byte[]? caps, byte[] first, byte[]? second = null)
        {
            int reads = 0;
            Task<byte[]?> Exchange(byte[] command, Func<byte[], int, bool> matches)
            {
                if (command[1] != 3)
                    return Task.FromResult<byte[]?>(null);
                byte[]? data = command[2..] switch
                {
                    [0, 13, 0, 5] => [2], [2, 45, 0, 0] => [3], [2, 13, 0, 0] => [3],
                    [2, 29, 0, 0] => [65, 66, 67],
                    [0, 13, 16, 4] => unified is { } feature ? [feature] : null,
                    [0, 13, 16, 0] when unified == 0 => [6],
                    [8, 13, 0, 0] or [6, 29, 0, 0] => caps,
                    [8, 29, 0, 0] or [6, 13, 0, 0] => ++reads == 1 ? first : second,
                    _ => throw new InvalidOperationException("Unexpected HID++ fallback or command.")
                };
                if (data is null)
                    return Task.FromResult<byte[]?>(null);
                var response = new byte[20];
                Array.Copy(command, response, 4);
                data.CopyTo(response, 4);
                Require(matches(response, response.Length), "The response belongs to slot 3.");
                return Task.FromResult<byte[]?>(response);
            }
            return ReceiverBatteries.QueryLogitechAsync("receiver", false, Exchange).GetAwaiter().GetResult()!.Single();
        }

        Require(!Query(null, null, [10, 2, 0]).HasBatteryReading
            && !Query(8, null, [10, 2, 0]).HasBatteryReading
            && !Query(0, null, [10, 0, 0]).HasBatteryReading, "Timeouts never authorize a numerical estimate.");
        Require(Query(8, [15, 1], [10, 2, 0]).Readings is [{ Percent: null, Level: BatteryLevel.Low }]
            && Query(0, [4, 0], [10, 0, 0]).Readings is [{ Percent: null, Level: BatteryLevel.Low }],
            "Neither HID++ feature converts a coarse low into 10%.");
        Require(!Query(8, [0, 3], [10, 2, 0], [78, 4, 0]).HasBatteryReading
            && !Query(8, [0, 3], [10, 2, 4], [10, 2, 4]).HasBatteryReading
            && !Query(0, [100, 2], [10, 0, 0]).HasBatteryReading, "An isolated low is not sufficient on a cold start.");
        Require(Query(8, [0, 3], [10, 2, 0], [10, 2, 0]).Charge == "10%"
            && Query(0, [100, 2], [10, 0, 0], [10, 0, 0]).Charge == "10%"
            && Query(8, [0, 3], [78, 4, 0]).Charge == "78%", "Preserve genuine low and normal percentages.");
    }

    private static void LogitechWake()
    {
        using var folder = new ScratchFolder();
        var now = DateTimeOffset.UtcNow;
        var history = new DeviceHistory();
        var alerts = new BatteryAlerts();
        var settings = new AppSettings();
        var timeline = new BatteryTimeline(Path.Combine(folder.Path, "mouse.json"), now);
        var mouse = Sample("receiver:usb:3:Mouse", DeviceKind.Mouse) with
            { BatterySource = "Logitech HID++", LogitechSlot = "receiver:usb:3" };
        DeviceState Read(int seconds, int percent, bool idle = false)
        {
            var at = now.AddSeconds(seconds);
            var state = history.Update([mouse with { Readings = [new("", percent)] }], at, idle).Single();
            timeline.Record([state.Device], at);
            Require(alerts.Check([state], settings, timeline.Snapshot, at, false) is null, "No false warning.");
            return state;
        }

        Read(0, 78);
        Read(15, 10, true);
        var wake = Read(30, 10);
        Require(wake.Checking && TrayIcon.Appearance(wake).Reading?.Percent == 78
            && TaskbarIndicators.GetIndicators([wake], settings).Single() is { Value: "78%", Low: false },
            "A sleeping reply cannot confirm the first active low.");
        Require(Read(45, 10).Checking && Read(60, 77).Charge == "77%", "Two transient lows recover immediately.");
        history.Update([], now.AddMinutes(2));
        Require(Read(900, 10).IsLastReading && Read(915, 10).IsLastReading
            && Read(930, 76).Charge == "76%", "A long sleep does not bypass validation.");
        Require(timeline.Snapshot.Single().Points.All(p => p.Percent != 10), "Spurious 10% never enters the timeline.");
        Read(960, 10);
        Read(975, 10, true);
        Read(990, 10);
        var confirmedAt = now.AddSeconds(1005);
        var confirmed = history.Update([mouse with { Readings = [new("", 10)] }], confirmedAt);
        Require(confirmed.Single().Charge == "10%" && alerts.Check(confirmed, settings, [], confirmedAt, false) is not null
            && alerts.Check(confirmed, settings, [], confirmedAt.AddSeconds(1), false) is null,
            "A real sudden low is confirmed even if the mouse was stationary between two active scans.");
        var normal = new DeviceHistory();
        normal.Update([mouse with { Readings = [new("", 11)] }], now);
        Require(normal.Update([mouse with { Readings = [new("", 10)] }], now.AddSeconds(15)).Single().Charge == "10%",
            "A gradual drop to 10% is immediately usable.");
    }

    private static void ChargeTargets()
    {
        var alerts = new BatteryAlerts();
        var now = DateTimeOffset.UtcNow;
        BatteryAlert? Read(int level, int target, bool quiet = false, bool charging = true)
        {
            var sample = Sample("pad", DeviceKind.Gamepad, new BatteryReading("", level,
                Charging: charging ? ChargingState.Charging : ChargingState.Unknown));
            now = now.AddMinutes(1);
            return alerts.Check([new(sample, true, [], now)],
                new AppSettings().WithDeviceSettings("pad", new(null, null, new(Target: target))), [], now, quiet);
        }
        for (int level = 79; level <= 91; level++)
            Require((Read(level, level > 88 ? 90 : 80) is not null) == (level is 80 or 90), "One warning for each goal.");
        alerts.Reset();
        Require(Read(79, 80) is null && Read(80, 80, true) is null
            && Read(80, 80, charging: false) is { CanSnooze: false }, "Deferred target does not offer a false reminder.");
        alerts.Reset();
        Require(Read(79, 80) is null && Read(80, 80, true) is null && Read(81, 90) is null
            && Read(90, 90) is { CanSnooze: false }, "Changing the target replaces the deferred event.");
    }

    private static void LastPoint()
    {
        using var folder = new ScratchFolder();
        var now = DateTimeOffset.UtcNow;
        var timeline = new BatteryTimeline(Path.Combine(folder.Path, "last.json"), now);
        timeline.Record([Sample("test", DeviceKind.Mouse, new BatteryReading("", 17))], now);
        timeline.Record([Sample("test", DeviceKind.Mouse, new BatteryReading("", 15))], now.AddSeconds(15));
        timeline.Record([Sample("test", DeviceKind.Mouse, new BatteryReading("", 15))], now.AddSeconds(25));
        timeline.Record([], now.AddSeconds(30));
        using var csv = new StringWriter();
        BatteryStatistics.Export(csv, "Test", timeline.Snapshot, now, now.AddMinutes(1));
        Require(timeline.Snapshot.Single().Points is [{ Percent: 17 }, { Percent: 15, At: var at }, { HasLevel: false }]
            && at == now.AddSeconds(15) && csv.ToString().Contains(";15;15;"), "CSV includes the actual last change.");
    }

    private static void SlowHid()
    {
        var blocked = new TaskCompletionSource<BatteryReading?>(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        Task<BatteryReading?> Poll() => HidPoll.RunAsync("slow", _ =>
        {
            System.Threading.Interlocked.Increment(ref calls);
            return blocked.Task;
        }, TimeSpan.FromMilliseconds(100), default);
        try
        {
            for (int i = 0; i < 2; i++)
            {
                try
                {
                    Poll().GetAwaiter().GetResult();
                    throw new InvalidOperationException("Expected timeout.");
                }
                catch (TimeoutException) { }
            }
            var other = HidPoll.RunAsync("second", _ => Task.FromResult<BatteryReading?>(new("", 75)),
                TimeSpan.FromSeconds(2), default).GetAwaiter().GetResult();
            Require(calls == 1 && other?.Percent == 75, "Only the slow device is skipped.");
        }
        finally { blocked.TrySetResult(null); }
        Require(BluetoothBattery.PollInterval(true, true) < BluetoothBattery.PollInterval(false, true)
            && BluetoothBattery.PollInterval(true, true) > TimeSpan.Zero, "Manual BLE reads have their own rate limit.");
    }

    private static void MultipleControllers()
    {
        DeviceSample[] names = [Sample("A", DeviceKind.Gamepad), Sample("B", DeviceKind.Gamepad)];
        DeviceSample[] slots = [Sample("xinput:0", DeviceKind.Gamepad, new BatteryReading("", Level: BatteryLevel.Low)),
            Sample("xinput:1", DeviceKind.Gamepad, new BatteryReading("", Level: BatteryLevel.Full))];
        Require(WindowsDevices.ResolveControllers(names, slots).SequenceEqual(slots),
            "Ambiguous controllers keep slot levels without guessing model names.");
    }

    private static void DockFailures()
    {
        var retry = new DockRetry();
        int logs = 0;
        for (long time = 0; time < 1_800_000; time += 1_000)
            if (retry.CanAttempt(1, time) && retry.Fail(5, time))
                logs++;
        Require(logs == 2 && retry.Failures < 12 && retry.CanAttempt(2, 1_800_000) && retry.Failures == 0,
            "Persistent denial is summarized and a new Explorer window gets an immediate attempt.");
    }
}
