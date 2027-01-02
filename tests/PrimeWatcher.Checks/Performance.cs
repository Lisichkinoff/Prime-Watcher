using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Threading.Tasks;
using PrimeWatcher;

// Optional measurements, separate from the deterministic regression checks.
// All profiles and history files live in a temporary directory.
internal static partial class Program
{
    private static int MeasurePerformance()
    {
        using var scratch = new ScratchFolder();
        AppLog.LogDirectory = scratch.Path;
        _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var times = Task.WhenAll(Enumerable.Range(0, 100).Select(MeasurePairAsync)).GetAwaiter().GetResult();
        Console.WriteLine($"Fast source: {times.Count(t => t <= 1000)}/100 within 1 s, p95={times.Order().ElementAt(94):F1} ms");
        MeasureCharts(scratch.Path);
        foreach (bool visible in new[] { true, false })
            for (int repeat = 0; repeat < 3; repeat++)
                MeasureIdle(scratch.Path, visible, repeat);
        Application.Current.Shutdown();
        return 0;
    }

    private static async Task<double> MeasurePairAsync(int index)
    {
        var a = Sample($"a{index}", DeviceKind.Mouse, new BatteryReading("", 62));
        var b = Sample($"b{index}", DeviceKind.Headset, new BatteryReading("", 45));
        var history = new DeviceHistory();
        history.Update([a,b], DateTimeOffset.UtcNow.AddSeconds(-15));
        var scan = new DeviceHistory.Scan(history, false);
        var timer = Stopwatch.StartNew();
        async Task<DeviceSample[]> Read(DeviceSample item, int delay)
        {
            await Task.Delay(delay).ConfigureAwait(false);
            return [item];
        }

        double first = double.PositiveInfinity;
        var samples = await ScanPipeline.CollectAsync([Read(a, 100), Read(b, 5000)], batch =>
        {
            var states = scan.Publish(batch, DateTimeOffset.UtcNow);
            if (states.Any(s => s.Device.Id == a.Id && !s.Polling))
            {
                Require(states.Single(s => s.Device.Id == b.Id) is { Polling: true, Connected: true },
                    "Slow source must stay connected.");
                Require(TaskbarIndicators.GetIndicators(states, new()).Length == 2, "Both indicators must remain available.");
                first = timer.Elapsed.TotalMilliseconds;
            }
        }, default).ConfigureAwait(false);
        Require(scan.Complete(samples, DateTimeOffset.UtcNow).All(s => s.Session.Requests == 2), "Duplicate observation.");
        return first;
    }

    private static void MeasureCharts(string folder)
    {
        var end = DateTimeOffset.UtcNow;
        var start = end.AddDays(-90);
        var points = Enumerable.Range(0, 25920).Select(i =>
            new BatteryTimelinePoint(start.AddMinutes(5 * i), 100 - i / 10 % 100)).ToArray();
        var panel = new TrayPanel();
        foreach (int count in new[] { 1, 4, 10 })
        {
            var path = Path.Combine(folder, $"chart-{count}.json");
            var series = Enumerable.Range(0, count).Select(i =>
                new BatteryTimelineSeries($"id{i}", $"Device {i}", "", 1, points)).ToArray();
            JsonStorage.Write(path, series, backup: false);
            var first = new List<double>();
            var tab = new List<double>();
            int repeats = count == 4 ? 40 : 3;
            for (int i = 0; i < repeats; i++)
            {
                var timer = Stopwatch.StartNew();
                var timeline = new BatteryTimeline(path, end);
                var graph = new BatteryChart(timeline.Snapshot[0].Points, start, end, true);
                graph.Measure(new Size(370,140));
                graph.Arrange(new Rect(0,0,370,140));
                graph.UpdateLayout();
                new RenderTargetBitmap(370,140,96,96,PixelFormats.Pbgra32).Render(graph);
                first.Add(timer.Elapsed.TotalMilliseconds);

                Click(panel.DevicesTab);
                panel.Render([], [], new(), true, timeline.Snapshot);
                timer.Restart();
                Click(panel.HistoryTab);
                Click(panel.HistoryQuarter);
                ArrangePanel(panel);
                new RenderTargetBitmap(432,600,96,96,PixelFormats.Pbgra32).Render((FrameworkElement)panel.Content);
                tab.Add(timer.Elapsed.TotalMilliseconds);
            }
            int p95 = (int)Math.Ceiling(repeats * .95) - 1;
            Console.WriteLine($"Series={count} attempts={repeats} bytes={new FileInfo(path).Length} " +
                $"load+first chart median={first.Order().ElementAt(repeats/2):F1} ms p95={first.Order().ElementAt(p95):F1} ms " +
                $"WPF tab p95={tab.Order().ElementAt(p95):F1} ms");
        }
    }

    private static void MeasureIdle(string folder, bool visible, int repeat)
    {
        var path = Path.Combine(folder, $"idle-{visible}-{repeat}.json");
        var store = new BatteryHistoryStore(path);
        var cache = new DiscoveryCache<DeviceSample[]>();
        var history = new DeviceHistory();
        var settings = new AppSettings { ShowTaskbarIndicators = visible };
        var row = new StackPanel();
        var start = DateTimeOffset.UtcNow;
        double render = 0, save = 0;
        var process = Process.GetCurrentProcess();
        var cpu = process.TotalProcessorTime;
        var allocated = GC.GetTotalAllocatedBytes();
        int writes = 0;
        long bytes = 0;
        // Replay 30 minutes at 15-second ticks, without waiting or touching real HID.
        for (int i = 0; i < 120; i++)
        {
            var time = start.AddSeconds(15 * i);
            var devices = cache.GetAsync(_ => Task.FromResult(new[]
            {
                Sample("headset", DeviceKind.Headset, new BatteryReading("", 75)),
                Sample("mouse", DeviceKind.Mouse, new BatteryReading("", 48)),
                Sample("keyboard", DeviceKind.Keyboard, new BatteryReading("", 20)),
                Sample("pad", DeviceKind.Gamepad, new BatteryReading("", 65, IsTenPercentRange: true))
            }), time, false, default).GetAwaiter().GetResult();
            var scan = new DeviceHistory.Scan(history, false);
            var states = scan.Complete(devices, time);
            history = scan.History;
            var timer = Stopwatch.StartNew();
            if (settings.ShowTaskbarIndicators)
                TaskbarIndicators.RenderPreview(row, states, settings);
            render += timer.Elapsed.TotalMilliseconds;
            timer.Restart();
            store.Save(states, time);
            save += timer.Elapsed.TotalMilliseconds;
            if (store.WriteCount != writes)
            {
                writes++;
                bytes += new FileInfo(path).Length;
            }
        }
        process.Refresh();
        Console.WriteLine($"Simulated idle visible={visible} discoveries={cache.Discoveries}/120 " +
            $"writes={writes} bytes={bytes} preview={render:F1} ms save={save:F1} ms " +
            $"CPU={(process.TotalProcessorTime - cpu).TotalMilliseconds:F1} ms " +
            $"allocated={GC.GetTotalAllocatedBytes() - allocated} RSS={process.WorkingSet64}");
    }
}
