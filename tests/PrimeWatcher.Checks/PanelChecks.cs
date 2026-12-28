using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using PrimeWatcher;

internal static partial class Program
{
    private static void ThemeSettings()
    {
        using var folder = new ScratchFolder();
        string path = Path.Combine(folder.Path, "settings.json");
        File.WriteAllText(path, """
            {"AutoStart":false,"TaskbarMonitor":"external","TaskbarDeviceOrder":["m","h"],
             "PinnedDevice":"m","TaskbarShowValues":false,"Indicators":{"Low":5,"ValueTransparency":65,"Spacing":18}}
            """);
        var old = AppSettings.TryLoad(out bool damaged, path)!;
        Require(!damaged && old.Theme == PanelTheme.Dark && old.Indicators.Low == IndicatorColor.Lilac,
            "An absent theme preserves the original dark panel.");
        (old with { Theme = PanelTheme.System }).Save(path: path);
        var saved = AppSettings.TryLoad(out damaged, path)!;
        Require(!damaged && saved.Theme == PanelTheme.System && !saved.AutoStart && saved.PinnedDevice == "m"
            && saved.TaskbarMonitor == "external" && saved.TaskbarDeviceOrder.SequenceEqual(new[] { "m", "h" })
            && !saved.TaskbarShowValues && saved.Indicators is { ValueTransparency: 65, Spacing: 18 }
            && saved.Indicators == old.Indicators, "A theme change leaves indicator customization alone.");
        Require((old with { Theme = (PanelTheme)42 }).Normalize().Theme == PanelTheme.Dark, "Invalid theme fallback.");
    }

    private static void ArrangePanel(TrayPanel panel, double height = 600)
    {
        var root = (FrameworkElement)panel.Content;
        root.Measure(new Size(432, height));
        root.Arrange(new Rect(0, 0, 432, Math.Min(root.DesiredSize.Height, height)));
        root.UpdateLayout();
    }

    private static void DeviceCards()
    {
        var panel = new TrayPanel();
        var history = new DeviceHistory();
        var now = DateTimeOffset.UtcNow;
        var mouse = Sample("mouse", DeviceKind.Mouse, new BatteryReading("", 12));
        var headset = Sample("buds", DeviceKind.Headset, new BatteryReading("Левый", 66),
            new BatteryReading("Правый", 70), new BatteryReading("Кейс", 82, Charging: ChargingState.Charging));
        var pad = Sample("pad", DeviceKind.Gamepad, new BatteryReading("", 75, IsTenPercentRange: true));
        var config = new AppSettings(PinnedDevice: "mouse");
        var devices = history.Update([headset, mouse, pad], now);
        panel.Render(devices, [], config, true, []);
        ArrangePanel(panel);
        Button[] Cards() => Descendants(panel.Devices).OfType<Button>().Where(b => b.Content is DockPanel).ToArray();
        var cards = Cards();
        Require(cards.Length == 3 && (string)cards[0].Tag == "mouse"
            && AutomationProperties.GetName(cards[0]).Contains("Низкий заряд")
            && AutomationProperties.GetName(cards[0]).Contains("12%"), "Pinned device and text alternative.");
        Require(AutomationProperties.GetName(cards[1]).Contains("Заряжается") &&
            AutomationProperties.GetName(cards[2]).Contains("70–79%"), "Separate charging status and actual range.");
        history = new DeviceHistory();
        history.Update([headset], now.AddMinutes(-18));
        var updated = history.Update([headset with { Readings = [new("Левый", 65), new("Правый", 69)] },
            mouse, pad], now);
        panel.Render(updated.Reverse().ToArray(), [], config, true, []);
        ArrangePanel(panel);
        var after = Cards();
        Require(cards.Select(b => b.Tag).SequenceEqual(after.Select(b => b.Tag)), "Scan order cannot shuffle the cards.");
        string label = AutomationProperties.GetName(after[1]);
        Require(label.Contains("Кейс 82% Последний замер · 18 мин назад") && label.Contains("Левый 65%")
            && !label.Contains("Заряжается"), "A missing case keeps its own time and loses the live charging flag.");
    }

    private static void PanelSettings()
    {
        var panel = new TrayPanel();
        var data = IndicatorDevices();
        var settings = new AppSettings { Indicators = new() { Spacing = 16, ValueTransparency = 40, High = IndicatorColor.Blue } };
        void Render()
        {
            panel.SetOptions(settings);
            panel.Render(data, [], settings, true, []);
            ArrangePanel(panel);
        }
        panel.SettingsChanged += change => { settings = change(settings); Render(); };
        Render();
        var menu = Descendants(panel.Devices).OfType<ToggleButton>().First();
        menu.IsChecked = true;
        ArrangePanel(panel);
        Click(Descendants(panel.Devices).OfType<Button>().First(b => Equals(b.Content, "Убрать с полосы")));
        Require(settings.TaskbarHiddenDevices.Length == 1 && panel.Devices.Items.Count == 3
            && panel.HiddenDevices.Items.Count == 0, "Removing a strip item leaves the list intact.");
        Click(panel.SettingsTab);
        panel.ThemePicker.SelectedIndex = (int)PanelTheme.Light;
        Require(settings.Theme == PanelTheme.Light && ((SolidColorBrush)panel.FindResource("PanelFill")).Color.R > 240
            && ((SolidColorBrush)panel.ThemePicker.Foreground).Color.R < 80, "Light surface and readable picker.");
        Click(panel.StripTab);
        Click(panel.IconsPreset);
        Require(!settings.TaskbarShowValues && !Descendants(panel.IndicatorPreview).OfType<TextBlock>().Any(t => t.Text.Contains('%')),
            "Icon preset removes the percentages.");
        Click(panel.LargePreset);
        Require(settings.TaskbarShowValues && settings.Indicators.FontSize == 17
            && Descendants(panel.IndicatorPreview).OfType<TextBlock>().Any(t => t.FontSize == 17), "Live large-text preview.");
        Click(panel.ValuesPreset);
        Require(settings.Indicators is { FontSize: 13, Spacing: 16, ValueTransparency: 40, High: IndicatorColor.Blue },
            "Presets only change values and type size.");
        panel.SettingsScroll.ScrollToEnd();
        ArrangePanel(panel);
        Require(panel.SettingsScroll.VerticalOffset > 0 && panel.StripPreview.ActualHeight > 0
            && panel.StripPreview.TranslatePoint(new Point(), panel.SettingsView).Y >= 0, "Preview stays above the scroller.");
        Click(panel.OrderTab);
        Require(panel.OrderPage.Visibility == Visibility.Visible && panel.StripPreview.Visibility == Visibility.Visible,
            "The preview stays available while reordering.");
        panel.SetPalette(false, true);
        Require(panel.FindResource("Ink") == SystemColors.WindowTextBrush && panel.FindResource("Surface") == SystemColors.WindowBrush,
            "System contrast overrides custom colors.");
        panel.ApplyTheme(PanelTheme.Dark, force: true);
    }

    private static void BatteryNavigation()
    {
        var panel = new TrayPanel();
        var now = DateTimeOffset.UtcNow;
        var states = new DeviceHistory().Update([Sample("buds", DeviceKind.Headset, new BatteryReading("A", 60),
            new BatteryReading("B", 75, IsTenPercentRange: true))], now);
        BatteryTimelineSeries a = new("buds", "buds", "A", 1, [new(now.AddMinutes(-10), 60)]);
        BatteryTimelineSeries b = new("buds", "buds", "B", 1, [new(now.AddHours(-2), 75, IsTenPercentRange: true)]);
        panel.Render(states, [], new(), true, [a, b]);
        Click(panel.HistoryTab);
        panel.HistoryBattery.SelectedIndex = 2;
        ArrangePanel(panel, 340);
        BatteryChart Chart() => Descendants(panel.HistoryCharts).OfType<BatteryChart>().Single();
        Require(Descendants(panel.HistoryCharts).OfType<TextBlock>().Any(t => t.Text.Contains("точный процент")),
            "Explain why a range has no forecast.");
        Chart().Zoom(0, true);
        Click(panel.GoToLatest);
        var span = Chart().View;
        Require(span.Start < b.Points[0].At && span.End >= b.Points[0].At
            && span.End - span.Start == TimeSpan.FromHours(12), "Latest is visible at the previous zoom.");
        panel.HistoryView.ScrollToVerticalOffset(90);
        ArrangePanel(panel, 340);
        double scroll = panel.HistoryView.VerticalOffset;
        panel.Render(states, [], new(), true, [a with { Points = [.. a.Points, new(now, 59)] }, b]);
        ArrangePanel(panel, 340);
        Require(scroll > 0 && panel.HistoryView.VerticalOffset == scroll && panel.HistoryBattery.SelectedIndex == 2
            && Chart().View == span, "Other batteries cannot reset the selection, zoom or scroll offset.");
        Click(panel.ResetZoom);
        Require(Chart().View.End - Chart().View.Start == TimeSpan.FromDays(1), "Reset restores the full period.");
    }

    private static void PanelScale()
    {
        var panel = new TrayPanel();
        foreach (double scale in new[] { 1, 1.25, 1.5, 2 })
        {
            var size = TrayPanel.PanelBounds(new System.Drawing.Rectangle(-1280, 0, 1280, 680), scale);
            Require(size.Width == 432 && (size.Height + 24) * scale <= 680, "Fit the secondary work area.");
            panel.SetOptions(new AppSettings { TaskbarMonitor = "missing-display" });
            Require(panel.TaskbarMonitor.SelectedIndex > 0, "Keep a disconnected monitor in the picker.");
            var items = Enumerable.Range(1, 10).Select(i => Sample("Long name " + new string('W', 60) + i,
                DeviceKind.Keyboard, new BatteryReading("", 79))).ToArray();
            panel.Render(new DeviceHistory().Update(items, DateTimeOffset.UtcNow), [], new(), true, []);
            ArrangePanel(panel, size.Height);
            Require(panel.DeviceView.ScrollableHeight > 0 && panel.Devices.Items.Count == 10
                && Descendants(panel.Devices).OfType<TextBlock>().Any(t => t.TextTrimming == TextTrimming.CharacterEllipsis
                    && Equals(t.ToolTip, t.Text)), "Long names have an accessible full label.");
            Click(panel.SettingsTab);
            Click(panel.StripTab);
            ArrangePanel(panel, size.Height);
            Require(panel.SettingsScroll.ViewportHeight > 32 && panel.SettingsScroll.ScrollableHeight > 0,
                $"Controls remain accessible at {scale:P0}. Viewport {panel.SettingsScroll.ViewportHeight}, scrollable {panel.SettingsScroll.ScrollableHeight}, preview {panel.StripPreview.ActualHeight}.");
            Click(panel.DevicesTab);
        }
    }
}
