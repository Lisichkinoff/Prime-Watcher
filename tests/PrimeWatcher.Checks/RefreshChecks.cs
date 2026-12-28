using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using PrimeWatcher;

internal static partial class Program
{
    private static void RefreshGap()
    {
        using var folder = new ScratchFolder();
        var start = DateTimeOffset.UtcNow.AddMinutes(-19);
        var timeline = new BatteryTimeline(Path.Combine(folder.Path, "test.json"), start);
        var history = new DeviceHistory();
        var mouse = Sample("mouse", DeviceKind.Mouse, new BatteryReading("", 42));
        var silent = mouse with { Readings = [], ProbeResult = "NoResponse" };
        DeviceState Step(DeviceSample sample, int minutes)
        {
            var now = start.AddMinutes(minutes);
            var state = history.Update([sample], now).Single();
            timeline.Record([state.Device], now);
            return state;
        }
        Step(mouse, 0);
        Step(silent, 1);
        var asleep = Step(silent, 18);
        Require(asleep.IsLastReading && asleep.PrimaryReading?.Percent == 42 && asleep.ObservedAt == start
            && asleep.Session is { Requests: 3, Successes: 1, Timeouts: 2 } && asleep.Session.LastSuccess == start,
            "The manual request does not replace the observation timestamp.");
        var awake = Step(mouse, 19);
        Require(awake.HasCurrentReading && awake.Session.Successes == 2
            && timeline.Snapshot.Single().Points is [{ Percent: 42 }, { HasLevel: false }, { Percent: 42 }],
            "Wake restores one series without manufacturing zeroes.");
    }

    private static void SessionDiagnostics()
    {
        var now = DateTimeOffset.UtcNow;
        var history = new DeviceHistory();
        var usb = new UsbSession();
        var hid = new UsbHidInterface("path1", "mouse", 0x3554, 0xF503, 0xFF02, 2, 1);
        var a = UsbInterfaceDiagnostic.Create(hid, new("CompX", "ReadingReceived"));
        var b = UsbInterfaceDiagnostic.Create(hid with { Path = "path2" }, new("CompX", "Timeout"));
        var mouse = Sample("m", DeviceKind.Mouse, new BatteryReading("", 75)) with { ProbePath = hid.Path };
        var first = history.Update([mouse], now);
        usb.Update([a, b], first, now);
        var jump = mouse with { Readings = [new("", 8)] };
        var second = history.Update([jump], now.AddSeconds(15), mouseStill: true);
        var counters = usb.Update([a, b], second, now.AddSeconds(15));
        Require(second.Single() is { Filtered: true, Session: { Filtered: 1, Successes: 1 } }
            && counters[0].Session is { Requests: 2, Filtered: 1, Successes: 2 }
            && counters[1].Session is { Requests: 2, Filtered: 0, Timeouts: 2 },
            "An idle drop is filtered even when the displayed sample has no readings. Identical models stay separate.");
        var disputed = history.Update([jump], now.AddSeconds(16)).Single();
        Require(disputed.Checking && disputed.Session.Filtered == 2, "Unconfirmed replies count as filtered.");
        var sample = Sample("ble", DeviceKind.Headset, new BatteryReading("", 74, ObservedAt: now));
        history.Update([sample], now);
        var cached = history.Update([sample], now.AddSeconds(30)).Single(s => s.Connected);
        Require(cached.Session is { Successes: 1, Requests: 2 } && cached.Session.LastSuccess == now,
            "A cached BLE response is not a new successful observation.");
        Require(new UsbSession().Update([a with { Result = "NotProbed" }], [], now).Single().Session.Requests == 0,
            "Skipped interfaces do not get fake requests, and sessions start empty.");
    }

    private static void PrivateDiagnostics()
    {
        var now = DateTimeOffset.UtcNow;
        var sample = Sample("bluetooth:001122334455", DeviceKind.Headset, new BatteryReading("private-label", 51))
            with { Name = "private-name", ProbePath = "private-path" };
        var usb = UsbInterfaceDiagnostic.Create(new("private-path", "private-USB", 0x36B0, 0x30CC, 1, 2, 3), null);
        var report = DeviceDiagnostics.Report(new DeviceHistory().Update([sample], now), [usb]);
        using var json = JsonDocument.Parse(report);
        var entry = json.RootElement[1];
        Require(!report.Contains("private") && !report.Contains("001122334455")
            && entry.GetProperty("Name").GetString() == "CIDOO QK75"
            && entry.GetProperty("VID").GetString() == "36B0" && entry.GetProperty("PID").GetString() == "30CC"
            && entry.GetProperty("InterfaceNumber").GetString() == "03" && entry.GetProperty("Version").GetString()
                == typeof(DeviceDiagnostics).Assembly.GetName().Version!.ToString(3)
            && json.RootElement[0].GetProperty("Session").GetProperty("Successes").GetInt32() == 1,
            "Only catalog labels, measurement details and session statistics are exported.");
    }

    private static void ReceiverWithoutReply()
    {
        var id = Guid.NewGuid();
        var device = new UsbHidInterface(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString()),
            "receiver", 0x03F0, 0x02CC, 0x01C0, 1, 3);
        var result = ReceiverBatteries.ReadAsync(default, [(id, device)]).GetAwaiter().GetResult();
        var headset = result.Devices.Single();
        Require(headset.Id == $"windows:{id}:Headset" && headset.ProbeResult == "OpenFailed"
            && headset.CatalogModel == "HyperX Cloud III S Wireless" && !headset.HasBatteryReading,
            "A dedicated headset receiver without an audio endpoint keeps its usual device key.");
    }

    private static void RefreshPanel()
    {
        var panel = new TrayPanel();
        var root = (FrameworkElement)panel.Content;
        T Control<T>(string name) where T : FrameworkElement => (T)panel.FindName(name);
        void Layout()
        {
            root.Measure(new Size(432, 600));
            root.Arrange(new Rect(0, 0, 432, root.DesiredSize.Height));
            root.UpdateLayout();
        }
        var start = DateTimeOffset.UtcNow.AddMinutes(-18);
        var history = new DeviceHistory();
        var mouse = Sample("mouse", DeviceKind.Mouse, new BatteryReading("", 42));
        history.Update([mouse], start);
        var silent = mouse with { Readings = [], ProbeResult = "NoResponse" };
        var keyboard = Sample("CIDOO QK75", DeviceKind.Keyboard) with { ProbeResult = "NoReceiverProtocol" };
        var headset = Sample("headset", DeviceKind.Headset) with { ProbeResult = "NoReading" };
        var other = Sample("service", DeviceKind.Other);
        var devices = history.Update([silent, keyboard, headset, other], DateTimeOffset.UtcNow);
        panel.Render(devices, [], new(), true, []);
        var section = Control<Expander>("UnreadSection");
        var unread = Control<ItemsControl>("UnreadDevices");
        var cards = Control<ItemsControl>("Devices");
        Require(!section.IsExpanded && unread.Items.Count == 2 && cards.Items.Count == 1,
            "Only recognized devices without readings belong to the collapsed group.");
        section.IsExpanded = true;
        Layout();
        bool Text(ItemsControl list, string value) =>
            Descendants(list).OfType<TextBlock>().Any(label => label.Text.Contains(value));
        Require(Text(cards, "42%") && Text(cards, "18 мин назад") && Text(cards, "Нет ответа")
            && Text(unread, "нет профиля") && Text(unread, "Разбудите"), "Age, missing profile and no reply differ.");
        int requests = 0;
        panel.DiagnosticsRefreshRequested += () => requests++;
        Click(Descendants(cards).OfType<Button>().Single(b => Equals(b.Content, "Повторить")));
        panel.Render(devices, [], new(), true, []);
        Layout();
        Require(requests == 1 && Text(cards, "Обновляем") && !Control<Button>("RefreshButton").IsEnabled,
            "An intervening automatic scan must not finish the manual request.");
        panel.FinishRefresh(true);
        panel.Render(history.Update([mouse, keyboard, headset], DateTimeOffset.UtcNow), [], new(), true, []);
        Layout();
        Require(cards.Items.Count == 1 && Text(cards, "Обновлено") && Control<Button>("RefreshList").IsEnabled,
            "Fresh data updates the same card.");
        Click(Descendants(unread).OfType<Button>().Single(b => Equals(b.Content, "Открыть диагностику")
            && b.Visibility == Visibility.Visible));
        Require(Control<ScrollViewer>("DiagnosticView").Visibility == Visibility.Visible, "Profile help opens diagnostics.");
        Click(Control<Button>("RefreshList"));
        panel.FinishRefresh(false);
        Require(Control<Button>("RefreshButton").IsEnabled && Control<TextBlock>("RefreshStatus").Text.Contains("Не удалось"),
            "Failure leaves refresh available.");
        panel.Hide();
    }
}
