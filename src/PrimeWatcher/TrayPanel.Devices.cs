using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace PrimeWatcher;

internal partial class TrayPanel
{
    private sealed record Row(string Id, string Name, string ShortCharge, string? ExtraCharge, int? Level,
        string Detail, string? Forecast, DeviceKind Kind, bool IsPinned, bool CanConfigure, Brush ChargeBrush,
        bool Connected, bool Hidden, bool WithoutReading, bool CanRetry, bool NeedsProfile)
    {
        public Geometry Glyph => TaskbarIndicators.DeviceGlyph(Kind);
        public bool HasForecast => Forecast is not null;
        public bool HasBar => Level.HasValue;
        public int Percent => Level ?? 0;
        public bool HasExtra => ExtraCharge is not null;
        public string PinLabel => IsPinned ? "Открепить" : CanConfigure ? "Закрепить" : "Закрепить до отключения";
        public string PinDescription => $"{PinLabel} {Name} в трее";
        public string HideLabel => Hidden ? "Показать" : "Скрыть";
        public string MenuLabel => $"Действия · {Name}";
        public string HistoryLabel => $"{Name} · {ShortCharge} {ExtraCharge} · {Detail} · {Forecast}";
        public string HistoryTip => CanConfigure ? "Открыть историю заряда" : "История недоступна без постоянного идентификатора";
    }

    private bool NoNewMeasurement(DeviceState state) => !refreshing && state.HasCurrentReading
        && refreshRequestedAt is { } requested && !(state.Session.LastSuccess >= requested);

    private string RefreshResult(DeviceState state)
    {
        if (!state.Connected)
            return "";
        if (refreshing)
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
        var reading = state.DisplayReadings.Count == 1 ? state.DisplayReadings[0] : null;
        bool compact = reading is { Percent: not null, Label.Length: 0 };
        string result = RefreshResult(state);
        string detail = state.Connected && result.Length > 0 ? device.Transport : state.Detail;
        if ((state.IsLastReading || state.Filtered || NoNewMeasurement(state)) && state.ObservedAt is { } time)
        {
            var elapsed = now - time;
            string age = elapsed.TotalMinutes < 1 ? "только что"
                : elapsed.TotalHours < 1 ? $"{(int)elapsed.TotalMinutes} мин назад"
                : elapsed.TotalDays < 1 ? $"{(int)elapsed.TotalHours} ч назад" : time.ToLocalTime().ToString("dd.MM.yyyy HH:mm");
            detail = $"{(state.Connected ? device.Transport : "Отключено")} · Последний замер {age}";
        }
        else if (compact && reading!.Charging != ChargingState.Unknown)
            detail = device.Transport + (state.IsCharging ? " · Заряжается" : " · Заряжено");
        if (result.Length > 0)
            detail += (state.IsLastReading || state.WithoutReading ? "\n" : " · ") + result;
        bool needsProfile = state.Connected && !state.HasCurrentReading && device.ProbeResult == "NoReceiverProtocol";
        bool retry = state.Connected && !state.HasCurrentReading && !needsProfile && !refreshing;
        if (retry && !state.Filtered && (device.ProbeResult is "NoResponse" or "NoReading" or "Timeout"
            || device.ProbeResult is null && device.Receiver == ReceiverStatus.ReceiverOnly))
            detail += ". Разбудите устройство.";
        bool pinned = string.Equals(device.Id, settings.PinnedDevice, StringComparison.OrdinalIgnoreCase);
        return new Row(device.Id, settings.DeviceName(device), compact ? (state.IsCharging ? "⚡ " : "") + reading!.Text : "",
            compact || state.WithoutReading ? null : state.Charge, reading?.Minimum, detail + (pinned ? " · В трее" : ""),
            BatteryForecast.ForDevice(state, timeline, now), device.Kind, pinned, device.HasStableIdentity,
            ChargeBrush(state, settings), state.Connected, settings.PerDevice.GetValueOrDefault(device.Id)?.Hidden == true,
            state.WithoutReading, retry, needsProfile);
    }

    private static void SetRows(ItemsControl list, IEnumerable<Row> items, Expander? section = null, string? title = null)
    {
        var rows = items.ToArray();
        if (list.ItemsSource is not Row[] current || !current.SequenceEqual(rows))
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
