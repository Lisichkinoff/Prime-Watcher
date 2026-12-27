using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Text;
using Microsoft.Win32;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace PrimeWatcher;

internal partial class TrayPanel
{
    private IReadOnlyList<BatteryTimelineSeries> currentTimeline = [];
    private TimeSpan historyRange = TimeSpan.FromDays(1);
    private bool updatingHistory;
    private DateTimeOffset historyEnd;
    private readonly Dictionary<(string Label, int Ordinal, bool Percentages), BatteryChart> charts = [];
    private (string? Id, TimeSpan Range) chartSelection;

    private void RefreshHistory()
    {
        var choices = currentTimeline.GroupBy(series => series.DeviceId, StringComparer.OrdinalIgnoreCase)
            .Select(group => new HistoryDeviceOption(group.Key,
                currentSettings.PerDevice.GetValueOrDefault(group.Key)?.Name ?? group.First().DeviceName))
            .OrderBy(option => option.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(option => option.Id, StringComparer.OrdinalIgnoreCase).ToArray();

        if (HistoryDevice.ItemsSource is not HistoryDeviceOption[] current || !current.SequenceEqual(choices))
        {
            string? selected = (HistoryDevice.SelectedItem as HistoryDeviceOption)?.Id;
            updatingHistory = true;
            HistoryDevice.ItemsSource = choices;
            int index = Array.FindIndex(choices, option => string.Equals(option.Id, selected, StringComparison.OrdinalIgnoreCase));
            HistoryDevice.SelectedIndex = choices.Length == 0 ? -1 : Math.Max(0, index);
            updatingHistory = false;
        }

        HistoryEmpty.Text = "История появится после первого показания заряда.";
        HistoryEmpty.Visibility = choices.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        HistoryContent.Visibility = choices.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        RenderHistoryCharts();
    }

    private void RefreshForecast()
    {
        string? id = (HistoryDevice.SelectedItem as HistoryDeviceOption)?.Id;
        var device = currentDevices.FirstOrDefault(item =>
            string.Equals(item.Device.Id, id, StringComparison.OrdinalIgnoreCase));
        var forecast = device is null ? null : BatteryForecast.ForDevice(device, currentTimeline, DateTimeOffset.UtcNow);
        HistoryRemaining.Text = forecast;
        ForecastNote.Text = device?.Device.Kind == DeviceKind.Mouse
            ? forecast == BatteryForecast.Learning
                ? "Нужно не менее часа наблюдений и трёх сопоставимых интервалов между снижениями заряда."
                : "Часы работы при похожей нагрузке за последние 7 дней. Длительные перерывы и зарядка исключены."
            : forecast == BatteryForecast.Learning
                ? "Нужно от 30 минут наблюдений и минимум два снижения заряда в сумме на 3 процентных пункта или больше."
                : "Оценка по расходу за последние 7 дней. Время работы зависит от нагрузки.";
        HistoryForecast.Visibility = forecast is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void RenderHistoryCharts()
    {
        RefreshForecast();
        var selection = ((HistoryDevice.SelectedItem as HistoryDeviceOption)?.Id, historyRange);
        if (chartSelection != selection)
            charts.Clear();
        chartSelection = selection;
        HistoryCharts.Children.Clear();
        ExportHistory.IsEnabled = false;
        HistoryRangeEmpty.Visibility = Visibility.Collapsed;
        HistoryChargingLegend.Visibility = Visibility.Collapsed;
        if (HistoryDevice.SelectedItem is not HistoryDeviceOption selected)
            return;

        DateTimeOffset now = historyEnd = DateTimeOffset.UtcNow;
        DateTimeOffset from = now - historyRange;
        var device = currentDevices.FirstOrDefault(item =>
            string.Equals(item.Device.Id, selected.Id, StringComparison.OrdinalIgnoreCase));
        var series = currentTimeline.Where(series =>
            string.Equals(series.DeviceId, selected.Id, StringComparison.OrdinalIgnoreCase))
            .OrderBy(series => series.Label, StringComparer.CurrentCultureIgnoreCase).ThenBy(series => series.Ordinal);
        foreach (var group in series.GroupBy(item => item.Label))
        {
            foreach (var part in group)
            {
                string title = part.Label.Length == 0 ? "Батарея" : part.Label;
                if (group.Count() > 1)
                    title = $"{title} {part.Ordinal}";
                var points = part.Points.Where(point => point.At >= from && point.At <= now).ToArray();
                if (points.Any(point => point.Percent.HasValue))
                {
                    var reading = device?.HasCurrentReading == true
                        ? BatteryReading.Number(device.Device.Readings).FirstOrDefault(r =>
                            r.Label == part.Label && r.Ordinal == part.Ordinal) : null;
                    var estimate = reading is null ? null : BatteryForecast.Estimate(part, reading, now,
                        device!.Device.Kind == DeviceKind.Mouse);
                    AddHistoryChart(part, title, points, from, now, true, estimate);
                }
                if (points.Any(point => point.Level.HasValue))
                    AddHistoryChart(part, title, points, from, now, percentages: false);
            }
        }

        ExportHistory.IsEnabled = HistoryCharts.Children.Count > 0;
        if (HistoryCharts.Children.Count == 0)
            HistoryRangeEmpty.Visibility = Visibility.Visible;
    }

    private void AddHistoryChart(BatteryTimelineSeries part, string title, BatteryTimelinePoint[] points, DateTimeOffset from, DateTimeOffset to,
        bool percentages, TimeSpan? estimate = null)
    {
        var latest = points.Last(point => BatteryChart.Value(point, percentages).HasValue);
        var reading = new BatteryReading("", latest.Percent, latest.Level, IsTenPercentRange: latest.IsTenPercentRange);
        var lastText = $"Последний замер · {reading.Text} · {latest.At.ToLocalTime():dd.MM HH:mm}";
        var body = new StackPanel();
        body.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        var details = new TextBlock
        {
            Text = lastText, FontSize = 12, Foreground = (Brush)FindResource("Muted"),
            Margin = new Thickness(0, 3, 0, 4), TextWrapping = TextWrapping.Wrap
        };
        body.Children.Add(details);
        var chart = new BatteryChart(points, from, to, percentages, estimate) { Height = 150 };
        var key = (part.Label, part.Ordinal, percentages);
        if (charts.TryGetValue(key, out var previous))
            chart.RestoreZoom(previous);
        charts[key] = chart;
        chart.HoverChanged += text => details.Text = text ?? lastText;
        AutomationProperties.SetName(chart, $"{title}. {lastText}");
        body.Children.Add(chart);
        if (estimate.HasValue)
            body.Children.Add(new TextBlock { Text = "Пунктир показывает прогноз при похожей нагрузке.", FontSize = 12,
                Foreground = (Brush)FindResource("Muted"), TextWrapping = TextWrapping.Wrap });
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
                FontSize = 12, Foreground = (Brush)FindResource("Muted"), TextWrapping = TextWrapping.Wrap
            });
        }
        HistoryCharts.Children.Add(new Border
        {
            Style = (Style)FindResource("Card"), Margin = new Thickness(0, 0, 0, 8), Child = body
        });
        if (points.Any(point => point.Charging && BatteryChart.Value(point, percentages).HasValue))
            HistoryChargingLegend.Visibility = Visibility.Visible;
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
