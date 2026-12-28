using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Text;
using Microsoft.Win32;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace PrimeWatcher;

internal partial class TrayPanel
{
    private IReadOnlyList<BatteryTimelineSeries> currentTimeline = [];
    private TimeSpan historyRange = TimeSpan.FromDays(1);
    private bool updatingHistory;
    private DateTimeOffset historyEnd;
    private readonly Dictionary<(string Label, int Ordinal, bool Percentages), BatteryChart> charts = [];
    private (string? Id, TimeSpan Range) chartSelection;
    private sealed record BatteryOption(string? Label, int Ordinal, string Title);
    private BatteryTimelineSeries[] renderedSeries = [];
    private readonly List<(BatteryTimelineSeries Part, bool Percentages, BatteryChart Chart, TextBlock Note)> visibleCharts = [];

    private void RefreshHistory()
    {
        var choices = currentTimeline.GroupBy(series => series.DeviceId, StringComparer.OrdinalIgnoreCase)
            .Select(group => new HistoryDeviceOption(group.Key,
                currentSettings.PerDevice.GetValueOrDefault(group.Key)?.Name ?? group.First().DeviceName))
            .OrderBy(option => option.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(option => option.Id, StringComparer.OrdinalIgnoreCase).ToArray();

        if (HistoryDevice.ItemsSource is not HistoryDeviceOption[] current || !current.SequenceEqual(choices))
        {
            string? previousId = (HistoryDevice.SelectedItem as HistoryDeviceOption)?.Id;
            updatingHistory = true;
            HistoryDevice.ItemsSource = choices;
            int index = Array.FindIndex(choices, option => string.Equals(option.Id, previousId, StringComparison.OrdinalIgnoreCase));
            HistoryDevice.SelectedIndex = choices.Length == 0 ? -1 : Math.Max(0, index);
            updatingHistory = false;
        }

        HistoryEmpty.Text = "История появится после первого показания заряда.";
        HistoryEmpty.Visibility = choices.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        HistoryContent.Visibility = choices.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (HistoryDevice.SelectedItem is HistoryDeviceOption selected && chartSelection == (selected.Id, historyRange)
            && DateTimeOffset.UtcNow - historyEnd < BatteryTimeline.SampleInterval)
        {
            var incoming = SeriesFor(selected.Id);
            if (incoming.Length == renderedSeries.Length && incoming.Zip(renderedSeries).All(pair =>
                pair.First.Label == pair.Second.Label && pair.First.Ordinal == pair.Second.Ordinal
                && pair.First.Points.AsSpan().SequenceEqual(pair.Second.Points)))
            {
                RefreshForecast();
                return;
            }
        }
        RenderHistoryCharts();
    }

    private BatteryTimelineSeries[] SeriesFor(string id) => currentTimeline.Where(series =>
        string.Equals(series.DeviceId, id, StringComparison.OrdinalIgnoreCase))
        .OrderBy(series => series.Label, StringComparer.CurrentCultureIgnoreCase).ThenBy(series => series.Ordinal).ToArray();

    private void RefreshForecast()
    {
        string? id = (HistoryDevice.SelectedItem as HistoryDeviceOption)?.Id;
        var device = currentDevices.FirstOrDefault(item =>
            string.Equals(item.Device.Id, id, StringComparison.OrdinalIgnoreCase));
        var now = DateTimeOffset.UtcNow;
        bool mouse = device?.Device.Kind == DeviceKind.Mouse;
        foreach (var (part, percentages, chart, note) in visibleCharts)
        {
            var live = device?.HasCurrentReading == true ? BatteryReading.Number(device.Device.Readings)
                .FirstOrDefault(r => r.Label == part.Label && r.Ordinal == part.Ordinal) : null;
            var estimate = percentages && live is not null ? BatteryForecast.Estimate(part, live, now, mouse) : null;
            chart.UpdateForecast(estimate);
            note.Text = estimate is { } time
                ? $"Осталось ≈ {BatteryForecast.Duration(time)} · пунктир показывает прогноз"
                : !percentages ? "Прогноз недоступен для шкалы уровней."
                : live?.IsTenPercentRange == true ? "Для прогноза нужен точный процент заряда."
                : live?.Checking == true || live is null && device?.Filtered == true ? "Прогноз появится после перепроверки заряда."
                : live is null || !live.IsFresh(now) ? "Для прогноза нужен свежий замер."
                : live.Charging == ChargingState.Charging ? "Во время зарядки прогноз приостановлен."
                : live.Charging == ChargingState.Full ? "Прогноз появится после начала разряда."
                : live.Percent is null or 0 ? "Для прогноза нужен ненулевой процент заряда."
                : mouse ? "Для прогноза нужен час работы и три сопоставимых интервала разряда."
                : "Для прогноза нужны 30 минут наблюдений и два снижения заряда в сумме на 3 процентных пункта или больше.";
        }
    }

    private void RenderHistoryCharts()
    {
        var selection = ((HistoryDevice.SelectedItem as HistoryDeviceOption)?.Id, historyRange);
        bool sameDevice = chartSelection.Id == selection.Id;
        double scroll = chartSelection == selection ? HistoryView.VerticalOffset : 0;
        if (chartSelection != selection)
            charts.Clear();
        chartSelection = selection;
        visibleCharts.Clear();
        HistoryCharts.Children.Clear();
        ChartActions.IsEnabled = false;
        ExportHistory.IsEnabled = false;
        HistoryRangeEmpty.Visibility = Visibility.Collapsed;
        HistoryChargingLegend.Visibility = Visibility.Collapsed;
        if (HistoryDevice.SelectedItem is not HistoryDeviceOption selected)
            return;

        DateTimeOffset now = historyEnd = DateTimeOffset.UtcNow;
        DateTimeOffset from = now - historyRange;
        var series = renderedSeries = SeriesFor(selected.Id);
        var choices = new[] { new BatteryOption(null, 0, "Все батареи") }.Concat(series.Select(part =>
        {
            var title = part.Label.Length == 0 ? "Батарея" : part.Label;
            if (series.Count(p => p.Label == part.Label) > 1)
                title += $" {part.Ordinal}";
            return new BatteryOption(part.Label, part.Ordinal, title);
        })).ToArray();
        if (!sameDevice || HistoryBattery.ItemsSource is not BatteryOption[] existing || !choices.SequenceEqual(existing))
        {
            var previous = sameDevice ? HistoryBattery.SelectedItem as BatteryOption : null;
            updatingHistory = true;
            HistoryBattery.ItemsSource = choices;
            HistoryBattery.SelectedIndex = Math.Max(0, Array.FindIndex(choices, option =>
                option.Label == previous?.Label && option.Ordinal == previous?.Ordinal));
            updatingHistory = false;
        }
        HistoryBattery.Visibility = series.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
        var selectedPart = HistoryBattery.SelectedItem as BatteryOption;
        foreach (var part in series)
        {
            if (selectedPart?.Label is not null && (part.Label != selectedPart.Label || part.Ordinal != selectedPart.Ordinal))
                continue;
            string title = choices.First(option => option.Label == part.Label && option.Ordinal == part.Ordinal).Title;
            var points = part.Points.Where(point => point.At >= from && point.At <= now).ToArray();
            if (points.Any(point => point.Percent.HasValue))
                AddHistoryChart(part, title, points, from, now, percentages: true);
            if (points.Any(point => point.Level.HasValue))
                AddHistoryChart(part, title, points, from, now, percentages: false);
        }

        RefreshForecast();
        ChartActions.IsEnabled = visibleCharts.Count > 0;
        ExportHistory.IsEnabled = series.Any(s => s.Points.Any(p => p.At >= from && p.At <= now && p.HasLevel));
        if (scroll > 0)
            HistoryView.ScrollToVerticalOffset(scroll);
        if (HistoryCharts.Children.Count == 0)
            HistoryRangeEmpty.Visibility = Visibility.Visible;
    }

    private void AddHistoryChart(BatteryTimelineSeries part, string title, BatteryTimelinePoint[] points, DateTimeOffset from, DateTimeOffset to,
        bool percentages)
    {
        var latest = points.Last(point => BatteryChart.Value(point, percentages).HasValue);
        var reading = new BatteryReading("", latest.Percent, latest.Level, IsTenPercentRange: latest.IsTenPercentRange);
        var lastText = $"Последний замер · {reading.Text} · {latest.At.ToLocalTime():dd.MM HH:mm}";
        var body = new StackPanel();
        body.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        var details = new TextBlock
        {
            Text = lastText, FontSize = 13,
            Margin = new Thickness(0, 3, 0, 4), TextWrapping = TextWrapping.Wrap
        };
        body.Children.Add(details);
        var note = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 5) };
        note.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        body.Children.Add(note);
        var chart = new BatteryChart(points, from, to, percentages) { Height = 150 };
        visibleCharts.Add((part, percentages, chart, note));
        var key = (part.Label, part.Ordinal, percentages);
        if (charts.TryGetValue(key, out var previous))
            chart.RestoreZoom(previous);
        charts[key] = chart;
        chart.HoverChanged += text => details.Text = text ?? lastText;
        AutomationProperties.SetName(chart, $"{title}. {lastText}");
        body.Children.Add(chart);
        var stats = BatteryStatistics.Calculate(points.Select(p => BatteryChart.Value(p, percentages).HasValue
            ? p : new BatteryTimelinePoint(p.At)));
        foreach (string line in stats.Lines())
            body.Children.Add(new TextBlock { Text = line, FontSize = 13, Margin = new Thickness(0, 3, 0, 0),
                TextWrapping = TextWrapping.Wrap });
        if (percentages && points.Any(point => point.IsTenPercentRange))
        {
            body.Children.Add(new TextBlock
            {
                Text = "Полоса показывает диапазон заряда, который сообщает контроллер с шагом 10%.",
                FontSize = 12, TextWrapping = TextWrapping.Wrap
            });
        }
        HistoryCharts.Children.Add(new Border
        {
            Style = (Style)FindResource("Card"), Margin = new Thickness(0, 0, 0, 8), Child = body
        });
        if (points.Any(point => point.Charging && BatteryChart.Value(point, percentages).HasValue))
            HistoryChargingLegend.Visibility = Visibility.Visible;
    }

    private void ResetZoomClicked(object sender, RoutedEventArgs args) => visibleCharts.ForEach(c => c.Chart.ResetZoom());
    private void LatestClicked(object sender, RoutedEventArgs args) => visibleCharts.ForEach(c => c.Chart.GoToLatest());
    private void ZoomIn(object sender, RoutedEventArgs args) => visibleCharts.ForEach(c => c.Chart.Zoom(0.5, true));
    private void ZoomOut(object sender, RoutedEventArgs args) => visibleCharts.ForEach(c => c.Chart.Zoom(0.5, false));

    private void HistoryBatteryChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!updatingHistory)
            RenderHistoryCharts();
    }

    private void HistoryDeviceChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!updatingHistory)
            RenderHistoryCharts();
    }

    private void HistoryDayClicked(object sender, RoutedEventArgs args) => SetHistoryRange(TimeSpan.FromDays(1));
    private void HistoryWeekClicked(object sender, RoutedEventArgs args) => SetHistoryRange(TimeSpan.FromDays(7));
    private void HistoryMonthClicked(object sender, RoutedEventArgs args) => SetHistoryRange(TimeSpan.FromDays(30));
    private void HistoryQuarterClicked(object sender, RoutedEventArgs args) => SetHistoryRange(BatteryTimeline.Retention);

    private void SetHistoryRange(TimeSpan range)
    {
        historyRange = range;
        HistoryDay.Tag = range == TimeSpan.FromDays(1) ? "Selected" : null;
        HistoryWeek.Tag = range == TimeSpan.FromDays(7) ? "Selected" : null;
        HistoryMonth.Tag = range == TimeSpan.FromDays(30) ? "Selected" : null;
        HistoryQuarter.Tag = range == BatteryTimeline.Retention ? "Selected" : null;
        RenderHistoryCharts();
    }

    private void ExportHistoryClicked(object sender, RoutedEventArgs args)
    {
        if (HistoryDevice.SelectedItem is not HistoryDeviceOption selected)
            return;
        var end = historyEnd;
        var series = currentTimeline.Where(s => s.DeviceId.Equals(selected.Id, StringComparison.OrdinalIgnoreCase)).ToArray();
        var dialog = new SaveFileDialog
        {
            Title = "Сохранить историю заряда",
            FileName = $"PrimeWatcher-{end.ToLocalTime():yyyy-MM-dd}-{historyRange.Days}d.csv",
            Filter = "CSV (*.csv)|*.csv", DefaultExt = ".csv"
        };
        if (dialog.ShowDialog(this) != true)
            return;
        try
        {
            using (var output = new StreamWriter(dialog.FileName, false, new UTF8Encoding(true)))
                BatteryStatistics.Export(output, selected.Name, series, end - historyRange, end);
            ShowNotice($"История сохранена в {Path.GetFileName(dialog.FileName)}.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Write("Экспорт истории", ex);
            ShowNotice("Не удалось сохранить историю. Выберите другую папку или имя файла.");
        }
    }

    private sealed record HistoryDeviceOption(string Id, string Name);
}
