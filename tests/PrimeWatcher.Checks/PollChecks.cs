using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Controls;
using PrimeWatcher;

internal static partial class Program
{
    private sealed class ReconnectingSource(Action reconnect) : IDeviceSource
    {
        public bool MouseWaiting => false;
        public int Calls;
        public readonly TaskCompletionSource Stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void StartWatching() { }
        public void Dispose() => Stopped.TrySetResult();

        public Task<DeviceScan> ScanAsync(CancellationToken cancellation, bool dualSenseCompatibility,
            bool manual, bool rediscover, Action<DeviceSample[]> progress, bool mouseMoved)
        {
            int call = ++Calls;
            Require(rediscover && manual == (call > 1), "Manual intent lost after an event.");
            var sample = Sample("mouse", DeviceKind.Mouse, new BatteryReading("", call == 3 ? 70 : 10));
            if (call == 1) progress([sample]);
            if (call == 2)
            {
                reconnect();
                reconnect();
            }
            // Deliberately return an old sample even after cancellation.
            return Task.FromResult(new DeviceScan([sample], []));
        }
    }

    private static void MonitorReconnect()
    {
        using var folder = new ScratchFolder();
        ReconnectingSource? source = null;
        using var monitor = new DeviceMonitor(folder.Path, (refresh, _) => source = new(refresh));
        var result = new TaskCompletionSource<MonitorUpdate>(TaskCreationOptions.RunContinuationsAsynchronously);
        MonitorUpdate? preview = null;
        monitor.Changed += update =>
        {
            if (update.Complete) result.TrySetResult(update);
            else
            {
                preview = update;
                monitor.RequestManualRefresh();
            }
        };
        monitor.Start();
        try
        {
            var done = result.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            Require(source!.Calls == 3 && preview?.Token.IsCancellationRequested == true && done.Manual
                && done.Devices.Single() is { Session.Requests: 1, PrimaryReading.Percent: 70 }
                && done.Timeline.Single().Points.Single().Percent == 70,
                "Only the new connection can commit a reading or complete the manual request.");
        }
        finally
        {
            monitor.Dispose();
            source!.Stopped.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        }
    }

    private static void ProgressivePoll()
    {
        using var folder = new ScratchFolder();
        var now = DateTimeOffset.UtcNow.AddSeconds(-30);
        var history = new DeviceHistory();
        var timeline = new BatteryTimeline(Path.Combine(folder.Path, "series.json"), now);
        var a = Sample("fast", DeviceKind.Mouse, new BatteryReading("", 80));
        var b = Sample("slow", DeviceKind.Headset, new("Left", 60), new("Right", 55));
        history.Update([a, b], now);
        timeline.Record([a, b], now);
        var scan = new DeviceHistory.Scan(history, false);
        var slow = new TaskCompletionSource<DeviceSample[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = new TaskCompletionSource<DeviceState[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fast = Task.FromResult<DeviceSample[]>([a with { Readings = [new("", 79)] }]);
        var read = ScanPipeline.CollectAsync([slow.Task, fast], batch =>
            ready.TrySetResult(scan.Publish(batch, DateTimeOffset.UtcNow).ToArray()), default);
        var early = ready.Task.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
        Require(!read.IsCompleted && early.Single(d => d.Device.Id == "fast") is
            { Polling: false, PrimaryReading.Percent: 79, Session.Successes: 2 }
            && early.Single(d => d.Device.Id == "slow") is { Polling: true, Connected: true, Device.Readings.Count: 2 }
            && timeline.Snapshot.All(s => s.Points.Length == 1), "A slow pair must not block or lose readings.");
        slow.SetResult([b with { Readings = [new("Left", 59)] }]);
        var samples = read.GetAwaiter().GetResult();
        var done = scan.Complete(samples, DateTimeOffset.UtcNow);
        timeline.Record(done.Select(s => s.Device), DateTimeOffset.UtcNow);
        Require(done.All(d => !d.Polling && d.Session.Requests == 2)
            && timeline.Snapshot.Single(s => s.Label == "Right").Points[^1].HasLevel == false
            && timeline.Snapshot.Where(s => s.Label != "Right").All(s => s.Points.All(p => p.HasLevel))
            && history.Snapshot().All(d => d.Session.Requests == 1),
            "Only the completed scan can open a gap. Each observation counts once.");
    }

    private static void SupersededScan()
    {
        using var expired = new CancellationTokenSource();
        var slow = new TaskCompletionSource<DeviceSample[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var delivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var history = new DeviceHistory();
        var first = Sample("mouse", DeviceKind.Mouse, new BatteryReading("", 85));
        var low = first with { Readings = [new("", 5)] };
        var now = DateTimeOffset.UtcNow;
        history.Update([first], now.AddSeconds(-30));
        int calls = 0;
        var pending = new DeviceHistory.Scan(history, false);
        var task = ScanPipeline.CollectAsync([Task.FromResult<DeviceSample[]>([low]), slow.Task], batch =>
        {
            pending.Publish(batch, DateTimeOffset.UtcNow);
            calls++;
            delivered.TrySetResult();
        }, expired.Token);
        delivered.Task.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
        expired.Cancel();
        slow.SetResult([first]);
        try { task.GetAwaiter().GetResult(); throw new InvalidOperationException("Late scan accepted."); }
        catch (OperationCanceledException) { }
        Require(calls == 1 && history.Update([low], now.AddSeconds(15)).Single() is
            { Checking: true, Session.Requests: 2, PrimaryReading.Percent: 85 },
            "A cancelled scan cannot confirm a jump or deliver an old connection's late reply.");
    }

    private sealed class PollClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static void PollCadence()
    {
        var clock = new PollClock(DateTimeOffset.UtcNow);
        var start = clock.Now;
        var inventory = new DiscoveryCache<object>();
        object Get(bool force) => inventory.GetAsync(_ => Task.FromResult(new object()), clock.Now, force, default)
            .GetAwaiter().GetResult();
        for (int i = 0; i < 120; ++i)
        {
            clock.Now = start.AddSeconds(i * 15);
            Get(false);
        }
        Require(inventory.Discoveries == 15 && !ReferenceEquals(Get(false), Get(true)),
            "Thirty minutes of idle ticks require only periodic reconciliation. Events bypass the cache.");

        var schedule = new ReceiverSchedule();
        var mouse = Sample("receiver", DeviceKind.Mouse) with
        {
            Receiver = ReceiverStatus.ReceiverOnly, ProbePath = "hid", ProbeResult = "NoResponse"
        };
        int reads = 0;
        var history = new DeviceHistory();
        var usbSession = new UsbSession();
        var hid = new UsbHidInterface("hid", "mouse", 0x3554, 0xF503, 0xFF02, 2, 1);
        DeviceState Tick(int seconds, bool moved = false)
        {
            clock.Now = start.AddSeconds(seconds);
            var result = schedule.ReadAsync("hid", moved, () =>
            {
                reads++;
                var sample = moved ? mouse with { Receiver = ReceiverStatus.None,
                    Readings = [new("", 60)], ProbeResult = "ReadingReceived" } : mouse;
                return Task.FromResult(new ReceiverBatteries.ProbeResult(Guid.NewGuid(), [sample],
                    new() { ["hid"] = new("CompX", sample.ProbeResult!) }));
            }, default, clock).GetAwaiter().GetResult();
            var states = history.Update(result.Samples, clock.Now);
            var diagnostic = UsbInterfaceDiagnostic.Create(hid, result.Probes["hid"]);
            var usb = usbSession.Update([diagnostic], states, clock.Now).Single();
            Require(usb.Session.Requests == reads && states.Single().Session.Requests == reads,
                "A deferred scan must not increment either attempt counter.");
            return states.Single();
        }
        Tick(0);
        Tick(15);
        Require(Tick(30).Device.PollDeferred && schedule.MouseWaiting && reads == 2,
            "Repeated silence increases the retry interval.");
        Require(Tick(31, true).HasCurrentReading && reads == 3 && !schedule.MouseWaiting,
            "Movement retries the sleeping mouse without waiting for its deadline.");
        Tick(46);
        schedule.Clear();
        Require(!Tick(47).Device.PollDeferred && reads == 5, "A manual refresh bypasses the delay.");
        schedule.Prune([]);
        Require(!schedule.MouseWaiting, "Unplugging a receiver clears its sleep timer.");
        var headset = mouse with { Kind = DeviceKind.Headset };
        for (int i = 0; i < 3; i++)
        {
            var attempt = schedule.ReadAsync("audio", false, () => Task.FromResult(
                new ReceiverBatteries.ProbeResult(Guid.NewGuid(), [headset], new())), default, clock).GetAwaiter().GetResult();
            Require(!attempt.Samples.Single().PollDeferred && !schedule.MouseWaiting,
                "Without a wake signal an unanswered headset must keep its normal polling interval.");
        }
    }

    private static void SnapshotReuse()
    {
        using var folder = new ScratchFolder();
        var now = DateTimeOffset.UtcNow;
        var timeline = new BatteryTimeline(Path.Combine(folder.Path, "timeline.json"), now);
        var a = Sample("a", DeviceKind.Mouse, new BatteryReading("", 55));
        var b = Sample("b", DeviceKind.Gamepad, new BatteryReading("", 65, IsTenPercentRange: true));
        timeline.Record([a,b], now);
        var before = timeline.Snapshot;
        timeline.Record([a with { Readings = [new("", 54)] },b], now.AddMinutes(1));
        Require(ReferenceEquals(before[1], timeline.Snapshot[1]) && !ReferenceEquals(before[0], timeline.Snapshot[0])
            && before[0].Points.Length == 1 && timeline.Snapshot[0].Points.Length == 2,
            "Only the changed series gets a new immutable snapshot.");
        var file = Path.Combine(folder.Path, "latest.json");
        var store = new BatteryHistoryStore(file);
        var history = new DeviceHistory();
        store.Save(history.Update([a], now), now);
        var first = File.ReadAllText(file);
        store.Save(history.Update([a], now.AddSeconds(15)), now.AddSeconds(15));
        Require(File.ReadAllText(file) == first, "A timestamp-only change does not rewrite the file on every poll.");
        store.Save(history.Update([a], now.AddSeconds(60)), now.AddSeconds(60));
        Require(File.ReadAllText(file) != first, "A stable charge still gets a periodic timestamp.");
        store.Save(history.Update([a with { Readings = [new("", 54)] }], now.AddSeconds(70)), now.AddSeconds(70));
        Require(new BatteryHistoryStore(file).Load().Single().PrimaryReading?.Percent == 54, "Changes persist immediately.");
    }

    private static void DenseChart()
    {
        var start = DateTimeOffset.UtcNow.AddDays(-90);
        var points = Enumerable.Range(0, 25920).Select(i => new BatteryTimelinePoint(start.AddMinutes(5*i), 60)).ToArray();
        points[4] = points[4] with { Percent = 5 };
        points[5] = points[5] with { Percent = 95 };
        points[77] = points[77] with { Percent = null };
        points[100] = points[100] with { Percent = 65, IsTenPercentRange = true, Charging = true };
        var chart = new BatteryChart(points, start, start.AddDays(90), true);
        var visible = chart.PlotPoints(310);
        Require(visible.Count < 1300 && visible.Contains(points[4]) && visible.Contains(points[5])
            && visible.Contains(points[100]) && chart.Describe(points[100].At).Contains("60–69%")
            && chart.Describe(points[77].At).Contains("Нет замера"), "Extrema, charging ranges and gaps survive thinning.");
        var segments = BatteryChart.Segments(visible, true, gapsMarked: true).ToArray();
        Require(!segments.Any(s => s.Start.At < points[77].At && s.End.At > points[77].At)
            && segments.Any(s => s.End.At - s.Start.At > BatteryTimeline.MaxGap), "Only real gaps break a dense plot.");
        var sparse = new BatteryChart([points[1],points[5]], start, start.AddDays(90), true);
        Require(!BatteryChart.Segments(sparse.PlotPoints(1), true, gapsMarked: true).Any(), "Implicit gaps remain visible.");
        using var csv = new StringWriter();
        BatteryStatistics.Export(csv, "mouse", [new("id", "mouse", "", 1, points)], start, start.AddDays(90));
        Require(csv.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).Length == 25921
            && csv.ToString().Contains(";60;69;;Да"), "CSV keeps every original point, range and charging flag.");
    }

    private static void PartialPanel()
    {
        var panel = new TrayPanel();
        var history = new DeviceHistory();
        var now = DateTimeOffset.UtcNow.AddSeconds(-30);
        var a = Sample("a", DeviceKind.Mouse, new BatteryReading("", 44));
        var b = Sample("b", DeviceKind.Headset, new BatteryReading("", 52));
        panel.Render(history.Update([a,b], now), [], new(), true, []);
        panel.DiagnosticsRefreshRequested += () => { };
        Click(panel.RefreshButton);
        var scan = new DeviceHistory.Scan(history, false);
        panel.SetScanProgress(true);
        panel.Render(scan.Publish([a], DateTimeOffset.UtcNow), [], new(), true, []);
        ArrangePanel(panel);
        var labels = Descendants(panel.Devices).OfType<TextBlock>().Select(t => t.Text).ToArray();
        Require(labels.Any(t => t.Contains("Обновлено")) && labels.Any(t => t.Contains("Обновляем"))
            && !panel.RefreshButton.IsEnabled && !panel.SaveDiagnostics.IsEnabled,
            "Only unfinished devices still report a pending manual scan.");
    }
}
