using System;
using System.Collections.Generic;
using System.Linq;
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
        HistoryCharts.Children.Clear();
        HistoryRangeEmpty.Visibility = Visibility.Collapsed;
        HistoryChargingLegend.Visibility = Visibility.Collapsed;
        if (HistoryDevice.SelectedItem is not HistoryDeviceOption selected)
            return;

        DateTimeOffset now = DateTimeOffset.UtcNow;
        DateTimeOffset from = now - historyRange;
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
                    AddHistoryChart(title, points, from, now, percentages: true);
                if (points.Any(point => point.Level.HasValue))
                    AddHistoryChart(title, points, from, now, percentages: false);
            }
        }

        if (HistoryCharts.Children.Count == 0)
            HistoryRangeEmpty.Visibility = Visibility.Visible;
    }

    private void AddHistoryChart(string title, BatteryTimelinePoint[] points, DateTimeOffset from, DateTimeOffset to,
        bool percentages)
    {
        var latest = points.Last(point => BatteryChart.Value(point, percentages).HasValue);
        var reading = new BatteryReading("", latest.Percent, latest.Level, IsTenPercentRange: latest.IsTenPercentRange);
        var lastText = $"Последний замер · {reading.Text} · {latest.At.ToLocalTime():dd.MM HH:mm}";
        var body = new StackPanel();
        body.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        body.Children.Add(new TextBlock
        {
            Text = lastText, FontSize = 12, Foreground = (Brush)FindResource("Muted"),
            Margin = new Thickness(0, 3, 0, 4), TextWrapping = TextWrapping.Wrap
        });
        var chart = new BatteryChart(points, from, to, percentages) { Height = 142 };
        AutomationProperties.SetName(chart, $"{title}. {lastText}");
        body.Children.Add(chart);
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
    private void HistoryWeekClicked(object sender, RoutedEventArgs args) => SetHistoryRange(BatteryTimeline.Retention);

    private void SetHistoryRange(TimeSpan range)
    {
        historyRange = range;
        HistoryDay.Tag = range == TimeSpan.FromDays(1) ? "Selected" : null;
        HistoryWeek.Tag = range == BatteryTimeline.Retention ? "Selected" : null;
        RenderHistoryCharts();
    }

    private sealed record HistoryDeviceOption(string Id, string Name);
}
