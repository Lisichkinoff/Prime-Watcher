using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace PrimeWatcher;

internal partial class TrayPanel
{
    private readonly Dictionary<string, int> cardOrder = new(StringComparer.OrdinalIgnoreCase);
    private int nextCardIndex;
    private sealed record PartRow(string Label, string Value, string Status, Brush Brush)
    {
        public bool HasStatus => Status.Length > 0;
    }

    private sealed record Row(string Id, string Name, string ShortCharge, PartRow[] Parts, int? Level,
        string Detail, string? Forecast, DeviceKind Kind, bool IsPinned, bool CanConfigure, Brush ChargeBrush,
        bool Connected, bool Hidden, bool WithoutReading, bool CanRetry, bool NeedsProfile, bool OnStrip)
    {
        public Geometry Glyph => TaskbarIndicators.DeviceGlyph(Kind);
        public bool HasForecast => Forecast is not null;
        public bool HasBar => Level.HasValue;
        public int Percent => Level ?? 0;
        public bool HasParts => Parts.Length > 0;
        public string PinLabel => IsPinned ? "Открепить" : CanConfigure ? "Закрепить" : "Закрепить до отключения";
        public string PinDescription => $"{PinLabel} {Name} в трее";
        public string HideLabel => Hidden ? "Вернуть в список" : "Скрыть из списка";
        public string StripLabel => OnStrip ? "Убрать с полосы" : "Вернуть на полосу";
        public string MenuLabel => $"Действия · {Name}";
        public string HistoryLabel => string.Join(" · ", new[] { Name, ShortCharge, Detail, Forecast }
            .Concat(Parts.Select(p => $"{p.Label} {p.Value} {p.Status}")).Where(t => !string.IsNullOrEmpty(t)));
        public string HistoryTip => CanConfigure ? "Открыть историю заряда" : "История недоступна без постоянного идентификатора";
    }

    private static string Age(DateTimeOffset now, DateTimeOffset time)
    {
        var elapsed = now - time;
        return elapsed.TotalMinutes < 1 ? "только что"
            : elapsed.TotalHours < 1 ? $"{(int)elapsed.TotalMinutes} мин назад"
            : elapsed.TotalDays < 1 ? $"{(int)elapsed.TotalHours} ч назад" : time.ToLocalTime().ToString("dd.MM.yyyy HH:mm");
    }

    private PartRow[] PartsFor(DeviceState state, AppSettings settings, DateTimeOffset now)
    {
        if (state.DisplayReadings.Count <= 1 && state.LastReadings.Count <= 1
            && state.DisplayReadings.FirstOrDefault()?.Label is null or "" or "Основной"
            && state.LastReadings.FirstOrDefault()?.Label is null or "" or "Основной")
            return [];
        var live = BatteryReading.Number(state.HasCurrentReading ? state.Device.Readings : [])
            .Where(r => r.HasLevel || r.Charging != ChargingState.Unknown).ToArray();
        var parts = live.Concat(state.LastReadings.Where(saved => !live.Any(r =>
            r.Label == saved.Label && r.Ordinal == saved.Ordinal))).ToArray();
        int threshold = settings.LowChargeFor(state.Device);
        return parts.OrderBy(r => r.Label switch { "Левый" => 0, "Правый" => 1, "Кейс" => 2, _ => 3 })
            .ThenBy(r => r.Ordinal).Select(r =>
            {
                var name = r.Label.Length == 0 ? "Батарея" : r.Label;
                if (parts.Count(p => p.Label == r.Label) > 1)
                    name += $" {r.Ordinal}";
                bool saved = !live.Contains(r) || !r.IsFresh(now)
                    || !refreshing && r.ObservedAt < refreshRequestedAt;
                bool charging = r.Charging == ChargingState.Charging;
                string status = r.Checking ? "Перепроверяем"
                    : saved && r.ObservedAt is { } time ? $"Последний замер · {Age(now, time)}"
                    : saved ? "Последний замер" : charging ? "Заряжается"
                    : r.Charging == ChargingState.Full ? "Заряжено"
                    : r.Percent.HasValue && r.IsLow(threshold) ? "Низкий заряд" : "";
                var color = settings.Indicators.ColorFor(r, charging, saved, threshold);
                var brush = contrastPanel ? SystemColors.WindowTextBrush : saved ? (Brush)FindResource("Muted")
                    : charging && !settings.Indicators.UseColors ? (Brush)FindResource("Charging")
                    : color == IndicatorColor.Auto ? (Brush)FindResource("Accent") : IndicatorSwatch.Resolve(color, lightPanel);
                return new PartRow(name, r.HasLevel ? r.Text : "—", status, brush);
            }).ToArray();
    }

    private bool NoNewMeasurement(DeviceState state) => (!refreshing || manualProgress && !state.Polling) && state.HasCurrentReading
        && refreshRequestedAt is { } requested && !(state.Session.LastSuccess >= requested);

    private string RefreshResult(DeviceState state)
    {
        if (!state.Connected)
            return "";
        if (state.Polling || refreshing && !manualProgress)
            return "Обновляем…";
        if (state.Filtered || state.Checking)
            return "Перепроверяем заряд";
        if (state.HasCurrentReading)
        {
            if (!refreshRequestedAt.HasValue)
                return "";
            return NoNewMeasurement(state) ? "Нет нового замера" : "Обновлено";
        }
        return state.Device.ProbeResult switch
        {
            "NoReceiverProtocol" => "Для этой модели нет профиля чтения",
            "OpenFailed" => "Не удалось открыть интерфейс HID",
            "ReadError" => "Ошибка чтения HID",
            "InvalidReport" => "Ответ не содержит корректных данных о заряде",
            "Timeout" => "Истекло время опроса",
            "NoResponse" => "Нет ответа",
            "NoReading" => "Приёмник не передал заряд",
            _ when state.Device.Receiver == ReceiverStatus.ReceiverOnly || state.IsLastReading => "Нет ответа",
            _ => "Устройство не передало заряд"
        };
    }

    private Row MakeRow(DeviceState state, AppSettings settings, IReadOnlyList<BatteryTimelineSeries> timeline, DateTimeOffset now)
    {
        var device = state.Device;
        var parts = PartsFor(state, settings, now);
        var reading = parts.Length == 0 ? state.PrimaryReading : null;
        string result = RefreshResult(state);
        string detail = state.Connected ? device.Transport : "Отключено";
        if (parts.Length == 0 && (state.IsLastReading || state.Filtered || NoNewMeasurement(state)) && state.ObservedAt is { } time)
            detail += $" · Последний замер {Age(now, time)}";
        else if (reading?.Charging == ChargingState.Charging)
            detail = "Заряжается · " + detail;
        else if (reading?.Charging == ChargingState.Full)
            detail = "Заряжено · " + detail;
        else if (reading?.Percent is not null && reading.IsLow(settings.LowChargeFor(device)))
            detail = "Низкий заряд · " + detail;
        if (reading?.IsTenPercentRange == true)
            detail += " · Приблизительно";
        if (result.Length > 0)
            detail += (state.IsLastReading || state.WithoutReading ? "\n" : " · ") + result;
        bool needsProfile = state.Connected && !state.HasCurrentReading && device.ProbeResult == "NoReceiverProtocol";
        bool retry = state.Connected && !state.Polling && !state.HasCurrentReading && !needsProfile && !refreshing;
        if (retry && !state.Filtered && (device.ProbeResult is "NoResponse" or "NoReading" or "Timeout"
            || device.ProbeResult is null && device.Receiver == ReceiverStatus.ReceiverOnly))
            detail += ". Разбудите устройство.";
        bool pinned = string.Equals(device.Id, settings.PinnedDevice, StringComparison.OrdinalIgnoreCase);
        var forecast = BatteryForecast.ForDevice(state, timeline, now);
        return new Row(device.Id, settings.DeviceName(device), reading?.HasLevel == true ? reading.Text : "",
            parts, reading?.IsTenPercentRange == true ? null : reading?.Percent,
            detail + (pinned ? state.CanShowIndicator ? " · В трее" : " · Закреплено" : ""),
            forecast == BatteryForecast.Learning ? null : forecast, device.Kind, pinned, device.HasStableIdentity,
            ChargeBrush(state, settings), state.Connected, settings.PerDevice.GetValueOrDefault(device.Id)?.Hidden == true,
            state.WithoutReading, retry, needsProfile, settings.IsTaskbarDeviceEnabled(device.Id));
    }

    private static void SetRows(ItemsControl list, IEnumerable<Row> items, Expander? section = null, string? title = null)
    {
        var rows = items.ToArray();
        if (list.ItemsSource is Row[] current)
        {
            for (int i = 0; i < Math.Min(rows.Length, current.Length); i++)
                if (rows[i].Parts.Length > 0 && rows[i].Parts.SequenceEqual(current[i].Parts))
                    rows[i] = rows[i] with { Parts = current[i].Parts };
        }
        if (list.ItemsSource is not Row[] previous || !previous.SequenceEqual(rows))
            list.ItemsSource = rows;
        if (section is null)
            return;
        section.Header = $"{title} · {rows.Length}";
        section.Visibility = rows.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OpenDeviceHistory(object sender, RoutedEventArgs args)
    {
        string id = (string)((Button)sender).Tag;
        if (!currentTimeline.Any(s => string.Equals(s.DeviceId, id, StringComparison.OrdinalIgnoreCase)))
        {
            ShowNotice(DeviceSample.IsStableId(id) ? "Для устройства ещё нет замеров." : "История недоступна для слота XInput.");
            return;
        }
        SelectView(PanelView.History);
        HistoryDevice.SelectedItem = HistoryDevice.Items.OfType<HistoryDeviceOption>()
            .First(option => string.Equals(option.Id, id, StringComparison.OrdinalIgnoreCase));
        HistoryView.ScrollToTop();
    }

    private void ToggleDeviceHidden(object sender, RoutedEventArgs args)
    {
        string id = (string)((Button)sender).Tag;
        SettingsChanged?.Invoke(settings =>
        {
            var value = settings.PerDevice.GetValueOrDefault(id) ?? new(null, null);
            return settings.WithDeviceSettings(id, value with { Hidden = !value.Hidden });
        });
    }

    private void NotificationsChanged(object sender, RoutedEventArgs args) =>
        SettingsChanged?.Invoke(settings => settings with
        {
            NotificationsEnabled = Notifications.IsChecked == true,
            QuietFullscreen = QuietFullscreen.IsChecked == true,
            UpdateNotifications = UpdateAlerts.IsChecked == true
        });

    public event Action? OpenUpdatesRequested;

    public void ShowAlertChoices(IEnumerable<BatteryAlert> alerts, bool updates)
    {
        SelectView(PanelView.Devices);
        AlertCard.Visibility = Visibility.Collapsed;
        AlertChoices.Children.Clear();
        foreach (var alert in alerts)
        {
            var choice = new Button
            {
                Content = new TextBlock { Text = $"{alert.Name} · {alert.Message}", TextWrapping = TextWrapping.Wrap },
                Margin = new Thickness(0, 0, 0, 6)
            };
            choice.Click += (_, _) => ShowAlert(alert);
            AlertChoices.Children.Add(choice);
        }
        if (updates)
        {
            var choice = new Button { Content = "Открыть обновления", Margin = new Thickness(0, 0, 0, 6) };
            choice.Click += (_, _) =>
            {
                AlertChoices.Children.Clear();
                OpenUpdatesRequested?.Invoke();
            };
            AlertChoices.Children.Add(choice);
        }
        DeviceView.ScrollToTop();
    }

    public void ShowAlert(BatteryAlert alert)
    {
        if (!currentSettings.NotificationsEnabled)
            return;
        SelectView(PanelView.Devices);
        AlertChoices.Children.Clear();
        AlertCard.Tag = alert.Id;
        AlertMessage.Text = $"{alert.Name} · {alert.Message}";
        SnoozeAlert.Visibility = alert.CanSnooze ? Visibility.Visible : Visibility.Collapsed;
        MuteAlert.Visibility = alert.Stable ? Visibility.Visible : Visibility.Collapsed;
        MuteAlert.ToolTip = $"Отключить все уведомления для {alert.Name}";
        AlertCard.Visibility = Visibility.Visible;
        DeviceView.ScrollToTop();
    }

    private void DismissAlert(object sender, RoutedEventArgs args) => AlertCard.Visibility = Visibility.Collapsed;

    private void SnoozeClicked(object sender, RoutedEventArgs args)
    {
        SnoozeRequested?.Invoke((string)AlertCard.Tag);
        DismissAlert(sender, args);
    }

    private void MuteClicked(object sender, RoutedEventArgs args)
    {
        string id = (string)AlertCard.Tag;
        SettingsChanged?.Invoke(settings =>
        {
            var value = settings.PerDevice.GetValueOrDefault(id) ?? new(null, null);
            return settings.WithDeviceSettings(id, value with { Alerts = (value.Alerts ?? new()) with { Enabled = false } });
        });
        DismissAlert(sender, args);
    }
}
