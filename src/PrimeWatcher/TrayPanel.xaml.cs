using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Forms = System.Windows.Forms;
using Point = System.Drawing.Point;
using Rectangle = System.Drawing.Rectangle;

namespace PrimeWatcher;

internal enum PanelView { Devices, History, Diagnostics, Settings }

internal partial class TrayPanel : Window
{
    public event Action<string>? PinRequested;
    public event Action<Func<AppSettings, AppSettings>>? SettingsChanged;
    public event Action? MoveIndicatorsRequested;
    public event Action? MoveIndicatorsCancelled;
    public event Action? ResetIndicatorPositionRequested;
    public event Action? GuideDismissed;
    public event Action? UpdateCheckRequested;
    public event Action? RestartRequested;
    public event Action? DiagnosticsRefreshRequested;
    public event Action<string>? SnoozeRequested;
    private Point anchor;
    private IReadOnlyList<DeviceState> currentDevices = [];
    private IReadOnlyList<UsbInterfaceDiagnostic> currentUsbInterfaces = [];
    private AppSettings currentSettings = new();
    private string? editingDevice;
    private DeviceOption[] deviceOptions = [];
    private bool settingOptions;
    private bool updatesEnabled;
    private bool autoStartRequested;
    private DateTimeOffset? refreshRequestedAt;
    private bool refreshing;
    private bool manualProgress;
    internal void SetScanProgress(bool manual) => manualProgress = manual;
    private bool hasScanned;

    public TrayPanel()
    {
        InitializeComponent();
        ApplyTheme(PanelTheme.Dark);
        foreach (var picker in new[] { LowColor, MediumColor, HighColor, ChargingColor })
            picker.ItemsSource = IndicatorSwatch.All;
        SizeChanged += (_, _) =>
        {
            if (IsVisible)
                PositionPanel();
        };
        DpiChanged += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Loaded, RefreshPanelBounds);
        PreviewKeyDown += (_, args) =>
        {
            if (args.Key == Key.Escape && !ThemePicker.IsDropDownOpen && !HistoryBattery.IsDropDownOpen
                && !TargetCharge.IsDropDownOpen && !HistoryDevice.IsDropDownOpen && !TaskbarMonitor.IsDropDownOpen
                && !LowColor.IsDropDownOpen && !MediumColor.IsDropDownOpen && !HighColor.IsDropDownOpen && !ChargingColor.IsDropDownOpen)
                Hide();
        };
    }

    public void Render(IReadOnlyList<DeviceState> devices, IReadOnlyList<UsbInterfaceDiagnostic> usbInterfaces,
        AppSettings settings, bool scanned, IReadOnlyList<BatteryTimelineSeries> timeline)
    {
        currentDevices = devices;
        currentUsbInterfaces = usbInterfaces;
        hasScanned = scanned;
        bool historyChanged = !ReferenceEquals(currentTimeline, timeline)
            || !ReferenceEquals(currentSettings.PerDevice, settings.PerDevice);
        currentSettings = settings;
        currentTimeline = timeline;
        var now = DateTimeOffset.UtcNow;
        var rows = devices.Where(device => device.ShowInPanel)
            .OrderByDescending(device => string.Equals(device.Device.Id, settings.PinnedDevice, StringComparison.OrdinalIgnoreCase))
            .ThenBy(device => cardOrder.GetValueOrDefault(device.Device.Id, int.MaxValue))
            .Select(device => MakeRow(device, settings, timeline, now)).ToArray();
        foreach (var row in rows)
            if (cardOrder.TryAdd(row.Id, nextCardIndex))
                nextCardIndex++;
        foreach (string id in cardOrder.Keys.Where(id => !DeviceSample.IsStableId(id)
            && !rows.Any(row => row.Id == id)).ToArray())
            cardOrder.Remove(id);
        SetRows(Devices, rows.Where(row => row.Connected && !row.Hidden && !row.WithoutReading));
        SetRows(UnreadDevices, rows.Where(row => row.WithoutReading && !row.Hidden), UnreadSection, "Без показаний");
        SetRows(OfflineDevices, rows.Where(row => !row.Connected && !row.Hidden), OfflineSection, "Отключённые");
        SetRows(HiddenDevices, rows.Where(row => row.Hidden), HiddenSection, "Скрытые");
        if (!settings.NotificationsEnabled)
        {
            AlertCard.Visibility = Visibility.Collapsed;
            AlertChoices.Children.Clear();
        }
        Empty.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        Empty.Text = refreshing ? "Обновляем…" : scanned ? "Подключите устройство и нажмите «Обновить». Если заряда нет, откройте диагностику." : "Поиск подключённых устройств…";

        var diagnostics = devices.Where(device => device.Connected)
            .Select(state => new DiagnosticRow(state.Device.Id, state.Device.Name,
                DiagnosticSource(state),
                state.WithoutReading ? RefreshResult(state) : string.Join(" · ", new[] { state.Charge, RefreshResult(state) }
                    .Where(text => !string.IsNullOrEmpty(text))),
                state.Session.Summary,
                state.Device.Kind == DeviceKind.Other, state.Device.Kind != DeviceKind.Other && state.Device.HasStableIdentity))
            .ToArray();
        if (DiagnosticDevices.ItemsSource is not DiagnosticRow[] currentDiagnostics || !currentDiagnostics.SequenceEqual(diagnostics))
            DiagnosticDevices.ItemsSource = diagnostics;
        if (UsbDiagnosticInterfaces.ItemsSource is not IReadOnlyList<UsbInterfaceDiagnostic> currentUsb
            || !currentUsb.SequenceEqual(usbInterfaces))
            UsbDiagnosticInterfaces.ItemsSource = usbInterfaces;
        UsbDiagnostics.Visibility = usbInterfaces.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        DiagnosticsEmpty.Visibility = diagnostics.Length == 0 && usbInterfaces.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        DiagnosticsEmpty.Text = scanned ? "Подключённые периферийные устройства не найдены." : "Поиск подключённых устройств…";
        SaveDiagnostics.IsEnabled = scanned && !refreshing && !devices.Any(d => d.Polling);

        var options = devices.Where(state => state.CanShowIndicator)
            .OrderBy(state => settings.TaskbarOrderIndex(state.Device.Id))
            .ThenBy(state => state.Device.Kind).ThenBy(state => state.IsLastReading)
            .Select(state => (state.Device.Id, Name: settings.DeviceName(state.Device), state.Device.Transport,
                CanOrder: state.Device.HasStableIdentity)).ToArray();
        if (!options.SequenceEqual(deviceOptions.Select(option => option.Device)))
        {
            int first = Array.FindIndex(options, option => option.CanOrder);
            int last = Array.FindLastIndex(options, option => option.CanOrder);
            deviceOptions = options.Select((option, index) =>
                new DeviceOption(option, index > first, index < last)).ToArray();
            DeviceOptions.ItemsSource = deviceOptions;
        }
        bool customOrder = settings.TaskbarDeviceOrder.Length > 0;
        DeviceOptionsCard.Visibility = deviceOptions.Length > 0 || customOrder ? Visibility.Visible : Visibility.Collapsed;
        ResetIndicatorOrder.IsEnabled = customOrder;
        foreach (var option in deviceOptions)
            option.Enabled = settings.IsTaskbarDeviceEnabled(option.Id);
        if (SettingsView.Visibility == Visibility.Visible && StripPreview.Visibility == Visibility.Visible)
            UpdateIndicatorPreview();
        if (HistoryView.Visibility == Visibility.Visible && (IsVisible || !IsLoaded))
        {
            if (historyChanged)
                RefreshHistory();
            else
                RefreshForecast();
        }
    }

    private Brush ChargeBrush(DeviceState device, AppSettings settings)
    {
        if (contrastPanel)
            return SystemColors.WindowTextBrush;
        if (!device.HasCurrentReading)
            return (Brush)FindResource("Muted");
        var reading = device.PrimaryReading;
        var color = settings.Indicators.ColorFor(reading, device.IsCharging, false, settings.LowChargeFor(device.Device));
        if (!settings.Indicators.UseColors && device.IsCharging)
            return (Brush)FindResource("Charging");
        return color == IndicatorColor.Auto ? (Brush)FindResource("Accent") : IndicatorSwatch.Resolve(color, lightPanel);
    }

    public void SetOptions(AppSettings settings)
    {
        settingOptions = true;
        ApplyTheme(settings.Theme);
        ThemePicker.SelectedIndex = (int)settings.Theme;
        autoStartRequested = settings.AutoStart;
        AutoStart.IsChecked = updatesEnabled && autoStartRequested;
        Notifications.IsChecked = settings.NotificationsEnabled;
        QuietFullscreen.IsChecked = settings.QuietFullscreen;
        UpdateAlerts.IsChecked = settings.UpdateNotifications;
        ShowTaskbarIndicators.IsChecked = settings.ShowTaskbarIndicators;
        TaskbarShowOverFullscreen.IsChecked = settings.TaskbarShowOverFullscreen;
        TaskbarShowValues.IsChecked = settings.TaskbarShowValues;
        TaskbarOnlyWithCharge.IsChecked = settings.TaskbarOnlyWithCharge;
        TaskbarOnePerKind.IsChecked = settings.TaskbarOnePerKind;
        DualSenseCompatibility.IsChecked = settings.DualSenseCompatibilityMode;
        HeadsetOption.IsChecked = settings.IsTaskbarKindEnabled(DeviceKind.Headset);
        MouseOption.IsChecked = settings.IsTaskbarKindEnabled(DeviceKind.Mouse);
        KeyboardOption.IsChecked = settings.IsTaskbarKindEnabled(DeviceKind.Keyboard);
        GamepadOption.IsChecked = settings.IsTaskbarKindEnabled(DeviceKind.Gamepad);
        TaskbarLowCharge.Value = settings.TaskbarLowCharge;
        var options = settings.Indicators;
        IconsPreset.Tag = !settings.TaskbarShowValues ? "Selected" : null;
        ValuesPreset.Tag = settings.TaskbarShowValues && options.FontSize == 13 ? "Selected" : null;
        LargePreset.Tag = settings.TaskbarShowValues && options.FontSize == 17 ? "Selected" : null;
        IconSize.Value = options.IconSize;
        ValueSize.Value = options.FontSize;
        ItemSpacing.Value = options.Spacing;
        ValueTransparency.Value = options.ValueTransparency;
        UseIndicatorColors.IsChecked = options.UseColors;
        LowColor.SelectedValue = options.Low;
        MediumColor.SelectedValue = options.Medium;
        HighColor.SelectedValue = options.High;
        ChargingColor.SelectedValue = options.Charging;
        ResetIndicatorPosition.IsEnabled = settings.TaskbarPosition is not null;
        SetMonitorOptions(settings.TaskbarMonitor);
        settingOptions = false;
    }

    private void SetMonitorOptions(string? selected)
    {
        var monitors = Forms.Screen.AllScreens.Select(screen =>
        {
            string name = screen.DeviceName;
            string label = name.StartsWith(@"\\.\DISPLAY", StringComparison.OrdinalIgnoreCase)
                ? $"Экран {name[11..]}" : name;
            string primary = screen.Primary ? " · основной" : "";
            return new MonitorOption(name, $"{label} · {screen.Bounds.Width} × {screen.Bounds.Height}{primary}");
        }).OrderBy(option => option.Name, StringComparer.OrdinalIgnoreCase).ToList();
        monitors.Insert(0, new MonitorOption(null, "Автоматически"));
        if (selected is not null && monitors.All(option => !string.Equals(option.Name, selected, StringComparison.OrdinalIgnoreCase)))
            monitors.Add(new MonitorOption(selected, "Выбранный экран отключён"));
        if (TaskbarMonitor.ItemsSource is not List<MonitorOption> current || !current.SequenceEqual(monitors))
            TaskbarMonitor.ItemsSource = monitors;
        TaskbarMonitor.SelectedIndex = monitors.FindIndex(option =>
            string.Equals(option.Name, selected, StringComparison.OrdinalIgnoreCase));
    }

    public void RefreshMonitorOptions()
    {
        settingOptions = true;
        SetMonitorOptions(currentSettings.TaskbarMonitor);
        settingOptions = false;
        RefreshPanelBounds();
    }

    internal static Size PanelBounds(Rectangle area, double scale) =>
        new(Math.Clamp(area.Width / scale - 24, 1, 432), Math.Clamp(area.Height / scale - 24, 1, 600));

    private void RefreshPanelBounds()
    {
        if (!IsVisible)
            return;
        var area = Forms.Screen.FromPoint(anchor).WorkingArea;
        var bounds = PanelBounds(area, VisualTreeHelper.GetDpi(this).DpiScaleX);
        MaxWidth = bounds.Width;
        MaxHeight = bounds.Height;
        PositionPanel();
    }

    private void UpdateIndicatorPreview()
    {
        bool hasPreview = TaskbarIndicators.RenderPreview(IndicatorPreview, currentDevices, currentSettings);
        if (!hasPreview)
        {
            var sample = new DeviceHistory().Update([
                new("example:headset", "Наушники", DeviceKind.Headset, "Пример", [new("", 86)]),
                new("example:mouse", "Мышь", DeviceKind.Mouse, "Пример", [new("", 37)]),
                new("example:keyboard", "Клавиатура", DeviceKind.Keyboard, "Пример", [new("", 9)])], DateTimeOffset.UtcNow);
            TaskbarIndicators.RenderPreview(IndicatorPreview, sample,
                currentSettings with { TaskbarHiddenKinds = [], TaskbarHiddenDevices = [] });
        }
        PreviewEmpty.Visibility = hasPreview ? Visibility.Collapsed : Visibility.Visible;
    }

    public void ShowGuide() => Guide.Visibility = Visibility.Visible;

    public void SetIndicatorMoveMode(bool active)
    {
        MoveIndicatorPosition.Content = active ? "Отменить перемещение" : "Переместить полосу";
        IndicatorMoveHint.Text = active ? "Перетащите полосу в нужное место." : "";
        IndicatorMoveHint.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
    }

    public void ShowIndicatorMoveUnavailable()
    {
        IndicatorMoveHint.Text = "Полоса заряда сейчас скрыта.";
        IndicatorMoveHint.Visibility = Visibility.Visible;
    }

    public void SetUpdateVersion(string version, bool enabled)
    {
        updatesEnabled = enabled;
        AutoStart.IsEnabled = enabled;
        AutoStart.IsChecked = enabled && autoStartRequested;
        AutoStartHint.Text = enabled ? "" : "Автозапуск доступен после установки Prime Watcher.";
        AutoStartHint.Visibility = enabled ? Visibility.Collapsed : Visibility.Visible;
        InstalledVersion.Text = enabled ? $"Установлена версия {version}" : $"Версия {version} · Без установки";
        CheckForUpdates.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
    }

    public void ShowAutoStartError()
    {
        AutoStartHint.Text = "Не удалось изменить автозапуск в Windows. Проверьте права доступа.";
        AutoStartHint.Visibility = Visibility.Visible;
        ShowNotice(AutoStartHint.Text);
    }

    public void ClearAutoStartError()
    {
        if (updatesEnabled)
            AutoStartHint.Visibility = Visibility.Collapsed;
    }

    public void ShowUpdate(string message, bool ready = false, bool busy = false, int? progress = null)
    {
        UpdateStatus.Text = message;
        CheckForUpdates.IsEnabled = !busy;
        CheckForUpdates.Visibility = !ready && updatesEnabled ? Visibility.Visible : Visibility.Collapsed;
        Restart.Visibility = ready ? Visibility.Visible : Visibility.Collapsed;
        DownloadProgress.Visibility = progress.HasValue ? Visibility.Visible : Visibility.Collapsed;
        if (progress is int percent)
            DownloadProgress.Value = percent;
    }

    public void ShowReleaseNotes(string notes)
    {
        UpdateNotes.Text = notes;
        UpdateNotesBlock.Visibility = notes.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void DismissNotice(object sender, RoutedEventArgs args) => Notice.Visibility = Visibility.Collapsed;

    public void ShowNotice(string message)
    {
        NoticeMessage.Text = message;
        Notice.Visibility = Visibility.Visible;
    }

    public void ScrollToUpdates()
    {
        SelectSettingsPage(GeneralTab);
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => UpdatesCard.BringIntoView()));
    }

    private void SettingsPageClicked(object sender, RoutedEventArgs args) => SelectSettingsPage((Button)sender);

    private void SelectSettingsPage(Button tab)
    {
        foreach (var (button, page) in new[] { (GeneralTab, GeneralPage), (StripTab, StripPage), (OrderTab, OrderPage) })
        {
            button.Tag = button == tab ? "Selected" : null;
            page.Visibility = button == tab ? Visibility.Visible : Visibility.Collapsed;
        }
        StripPreview.Visibility = tab == GeneralTab ? Visibility.Collapsed : Visibility.Visible;
        SettingsScroll.ScrollToTop();
        if (tab != StripTab)
            MoveIndicatorsCancelled?.Invoke();
        UpdateIndicatorPreview();
    }

    private void ApplyPreset(object sender, RoutedEventArgs args) =>
        SettingsChanged?.Invoke(settings => settings with
        {
            TaskbarShowValues = sender != IconsPreset,
            Indicators = sender == IconsPreset ? settings.Indicators :
                settings.Indicators with { FontSize = sender == LargePreset ? 17 : 13 }
        });

    public void Open(Point cursor, PanelView view = PanelView.Devices)
    {
        if (IsVisible)
        {
            if (view != PanelView.Devices)
                SelectView(view);
            Activate();
            return;
        }

        anchor = cursor;
        SelectView(view);
        var screen = Forms.Screen.FromPoint(cursor);
        var helper = new WindowInteropHelper(this);
        IntPtr handle = helper.EnsureHandle();
        Rectangle area = screen.WorkingArea;
        // Move the hidden HWND first so WPF measures the panel at this monitor's DPI.
        MoveWindow(handle, area.Left + 8, area.Top + 8);
        double scale = Math.Max(1, GetDpiForWindow(handle)) / 96.0;
        var bounds = PanelBounds(area, scale);
        MaxHeight = bounds.Height;
        MaxWidth = bounds.Width;
        double width = Math.Min(Width, MaxWidth);
        var body = (FrameworkElement)Content;
        body.Measure(new Size(width, MaxHeight));
        PositionPanel(width, body.DesiredSize.Height);
        Show();
        UpdateLayout();
        PositionPanel();
        Activate();
    }

    private void PositionPanel() => PositionPanel(ActualWidth, ActualHeight);

    private void PositionPanel(double panelWidth, double panelHeight)
    {
        var screen = Forms.Screen.FromPoint(anchor);
        IntPtr handle = new WindowInteropHelper(this).Handle;
        Rectangle area = screen.WorkingArea;
        double scale = Math.Max(1, GetDpiForWindow(handle)) / 96.0;
        int width = (int)Math.Ceiling(panelWidth * scale);
        int height = (int)Math.Ceiling(panelHeight * scale);
        int x = Math.Clamp(anchor.X - width + 20, area.Left + 8, Math.Max(area.Left + 8, area.Right - width - 8));
        int preferredY = area.Top > screen.Bounds.Top ? anchor.Y + 12 : anchor.Y - height - 12;
        int y = Math.Clamp(preferredY, area.Top + 8, Math.Max(area.Top + 8, area.Bottom - height - 8));
        MoveWindow(handle, x, y);
    }

    private static void MoveWindow(IntPtr handle, int x, int y) =>
        SetWindowPos(handle, IntPtr.Zero, x, y, 0, 0, 0x0001 | 0x0004 | 0x0010);

    protected override void OnClosing(CancelEventArgs args)
    {
        args.Cancel = true;
        Hide();
        base.OnClosing(args);
    }

    private void SelectView(PanelView view)
    {
        RefreshStatus.Visibility = RefreshStatus.Text.Length > 0 && (refreshing || view is PanelView.Devices or PanelView.Diagnostics)
            ? Visibility.Visible : Visibility.Collapsed;
        if (view != PanelView.Settings)
            MoveIndicatorsCancelled?.Invoke();
        SettingsView.Visibility = view == PanelView.Settings ? Visibility.Visible : Visibility.Collapsed;
        DeviceView.Visibility = view == PanelView.Devices ? Visibility.Visible : Visibility.Collapsed;
        HistoryView.Visibility = view == PanelView.History ? Visibility.Visible : Visibility.Collapsed;
        DiagnosticView.Visibility = view == PanelView.Diagnostics ? Visibility.Visible : Visibility.Collapsed;
        SettingsTab.Tag = view == PanelView.Settings ? "Selected" : null;
        DevicesTab.Tag = view == PanelView.Devices ? "Selected" : null;
        HistoryTab.Tag = view == PanelView.History ? "Selected" : null;
        DiagnosticsTab.Tag = view == PanelView.Diagnostics ? "Selected" : null;
        if (view == PanelView.Settings)
        {
            RefreshMonitorOptions();
            UpdateIndicatorPreview();
        }
        else if (view == PanelView.History)
            RefreshHistory();
    }

    private void ShowDevices(object sender, RoutedEventArgs args) => SelectView(PanelView.Devices);
    private void ShowHistory(object sender, RoutedEventArgs args) => SelectView(PanelView.History);
    private void ShowDiagnostics(object sender, RoutedEventArgs args) => SelectView(PanelView.Diagnostics);
    private void ShowSettings(object sender, RoutedEventArgs args) => SelectView(PanelView.Settings);
    private void ClosePanel(object sender, RoutedEventArgs args) => Hide();
    private void PinDevice(object sender, RoutedEventArgs args) => PinRequested?.Invoke((string)((Button)sender).Tag);

    private void EditDevice(object sender, RoutedEventArgs args)
    {
        string id = (string)((Button)sender).Tag;
        var state = currentDevices.FirstOrDefault(device => device.Device.Id == id && device.Device.HasStableIdentity);
        if (state is null)
            return;

        editingDevice = id;
        var value = currentSettings.PerDevice.GetValueOrDefault(id);
        DeviceEditorTitle.Text = state.Device.Name;
        DeviceNameInput.Text = value?.Name ?? "";
        DeviceThresholdInput.Text = value?.LowCharge?.ToString() ?? "";
        var alerts = value?.Alerts ?? new AlertOptions();
        DeviceAlerts.IsChecked = alerts.Enabled;
        DeviceLow.IsChecked = alerts.Low;
        DeviceSteps.IsChecked = alerts.Steps;
        DeviceHour.IsChecked = alerts.OneHour;
        DeviceCharged.IsChecked = alerts.Charged;
        TargetCharge.SelectedIndex = (alerts.Target - 80) / 10;
        DeviceEditorError.Visibility = Visibility.Collapsed;
        SelectView(PanelView.Devices);
        DeviceEditor.Visibility = Visibility.Visible;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            DeviceEditor.BringIntoView();
            DeviceNameInput.Focus();
        }));
    }

    private void SaveDevice(object sender, RoutedEventArgs args)
    {
        if (editingDevice is not string id)
            return;

        string name = DeviceNameInput.Text.Trim();
        string threshold = DeviceThresholdInput.Text.Trim();
        int percent = 0;
        if (threshold.Length > 0 && (!int.TryParse(threshold, out percent) || percent is < 0 or > 100))
        {
            DeviceEditorError.Visibility = Visibility.Visible;
            DeviceThresholdInput.Focus();
            return;
        }

        var alerts = new AlertOptions(DeviceAlerts.IsChecked == true, DeviceLow.IsChecked == true,
            DeviceSteps.IsChecked == true, DeviceHour.IsChecked == true, DeviceCharged.IsChecked == true,
            80 + TargetCharge.SelectedIndex * 10);
        var value = new DeviceSettings(name.Length == 0 ? null : name,
            threshold.Length == 0 ? null : percent, alerts == new AlertOptions() ? null : alerts,
            currentSettings.PerDevice.GetValueOrDefault(id)?.Hidden == true);
        SettingsChanged?.Invoke(settings => settings.WithDeviceSettings(id, value));
        CloseDeviceEditor();
    }

    private void CancelDeviceEdit(object sender, RoutedEventArgs args) => CloseDeviceEditor();

    private void CloseDeviceEditor()
    {
        editingDevice = null;
        DeviceEditor.Visibility = Visibility.Collapsed;
    }

    private void RefreshDiagnostics(object sender, RoutedEventArgs args)
    {
        if (refreshing || DiagnosticsRefreshRequested is null)
            return;
        refreshRequestedAt = DateTimeOffset.UtcNow;
        manualProgress = false;
        refreshing = true;
        RefreshButton.IsEnabled = RefreshList.IsEnabled = false;
        RefreshStatus.Text = "Обновляем…";
        RefreshStatus.Visibility = Visibility.Visible;
        Render(currentDevices, currentUsbInterfaces, currentSettings, hasScanned, currentTimeline);
        DiagnosticsRefreshRequested.Invoke();
    }

    public void FinishRefresh(bool success)
    {
        manualProgress = false;
        refreshing = false;
        RefreshButton.IsEnabled = RefreshList.IsEnabled = true;
        RefreshStatus.Text = $"Ручное обновление · {refreshRequestedAt?.ToLocalTime():HH:mm:ss}";
        if (success && DeviceView.Visibility != Visibility.Visible && DiagnosticView.Visibility != Visibility.Visible)
            RefreshStatus.Visibility = Visibility.Collapsed;
        if (!success)
        {
            refreshRequestedAt = null;
            RefreshStatus.Text = "Не удалось обновить показания. Повторите запрос.";
            Render(currentDevices, currentUsbInterfaces, currentSettings, hasScanned, currentTimeline);
        }
    }

    private void SaveDiagnosticsClicked(object sender, RoutedEventArgs args)
    {
        var dialog = new SaveFileDialog
        {
            Title = "Сохранить диагностику Prime Watcher",
            FileName = $"PrimeWatcher-diagnostics-{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.json",
            Filter = "Отчёт JSON (*.json)|*.json",
            DefaultExt = ".json"
        };
        if (dialog.ShowDialog(this) != true)
            return;

        try
        {
            string report = DeviceDiagnostics.Report(currentDevices, currentUsbInterfaces);
            File.WriteAllText(dialog.FileName, report);
            ShowNotice($"Диагностика сохранена в файл {Path.GetFileName(dialog.FileName)}.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Write("Сохранение диагностики", ex);
            ShowNotice("Не удалось сохранить диагностику. Выберите другую папку или имя файла.");
        }
    }
    private void AutoStartChanged(object sender, RoutedEventArgs args) =>
        SettingsChanged?.Invoke(settings => settings with { AutoStart = AutoStart.IsChecked == true });
    private void TaskbarIndicatorsChanged(object sender, RoutedEventArgs args) =>
        SettingsChanged?.Invoke(settings => settings with { ShowTaskbarIndicators = ShowTaskbarIndicators.IsChecked == true });
    private void DualSenseCompatibilityChanged(object sender, RoutedEventArgs args) =>
        SettingsChanged?.Invoke(settings => settings with { DualSenseCompatibilityMode = DualSenseCompatibility.IsChecked == true });

    private void TaskbarMonitorChanged(object sender, SelectionChangedEventArgs args)
    {
        if (settingOptions || TaskbarMonitor.SelectedItem is not MonitorOption option)
            return;
        MoveIndicatorsCancelled?.Invoke();
        SettingsChanged?.Invoke(settings =>
        {
            IndicatorPosition? position = settings.TaskbarPosition;
            if (position is { Monitor: null })
            {
                var oldScreen = Forms.Screen.FromPoint(new Point(position.X, position.Y));
                position = new IndicatorPosition(position.X - oldScreen.Bounds.Left, position.Y - oldScreen.Bounds.Top,
                    oldScreen.DeviceName);
            }
            return settings with { TaskbarMonitor = option.Name, TaskbarPosition = position };
        });
    }
    private void TaskbarOptionsChanged(object sender, RoutedEventArgs args) => SettingsChanged?.Invoke(settings => settings with
    {
        TaskbarShowOverFullscreen = TaskbarShowOverFullscreen.IsChecked == true,
        TaskbarShowValues = TaskbarShowValues.IsChecked == true,
        TaskbarOnlyWithCharge = TaskbarOnlyWithCharge.IsChecked == true,
        TaskbarOnePerKind = TaskbarOnePerKind.IsChecked == true
    });

    private void TaskbarKindChanged(object sender, RoutedEventArgs args)
    {
        var option = (CheckBox)sender;
        var kind = Enum.Parse<DeviceKind>((string)option.Tag);
        SettingsChanged?.Invoke(settings => settings with
        {
            TaskbarHiddenKinds = option.IsChecked == true
                ? settings.TaskbarHiddenKinds.Where(hidden => hidden != kind).ToArray()
                : [..settings.TaskbarHiddenKinds, kind]
        });
    }

    private void TaskbarDeviceChanged(object sender, RoutedEventArgs args)
    {
        var option = (CheckBox)sender;
        string id = (string)option.Tag;
        SetStripVisibility(id, option.IsChecked == true);
        option.GetBindingExpression(CheckBox.IsCheckedProperty)?.UpdateTarget();
    }

    private void ToggleStrip(object sender, RoutedEventArgs args)
    {
        string id = (string)((Button)sender).Tag;
        SetStripVisibility(id, !currentSettings.IsTaskbarDeviceEnabled(id));
    }

    private void SetStripVisibility(string id, bool visible) =>
        SettingsChanged?.Invoke(settings => settings with
        {
            TaskbarHiddenDevices = visible
                ? settings.TaskbarHiddenDevices.Where(hidden => !string.Equals(hidden, id, StringComparison.OrdinalIgnoreCase)).ToArray()
                : [.. settings.TaskbarHiddenDevices, id]
        });

    private void IndicatorSizeChanged(object sender, RoutedPropertyChangedEventArgs<double> args)
    {
        if (!settingOptions && IsInitialized)
            SettingsChanged?.Invoke(settings => settings with
            {
                Indicators = settings.Indicators with
                {
                    IconSize = (int)IconSize.Value, FontSize = (int)ValueSize.Value, Spacing = (int)ItemSpacing.Value,
                    ValueTransparency = (int)ValueTransparency.Value
                }
            });
    }

    private void IndicatorColorChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!settingOptions && LowColor.SelectedValue is IndicatorColor low && MediumColor.SelectedValue is IndicatorColor medium
            && HighColor.SelectedValue is IndicatorColor high && ChargingColor.SelectedValue is IndicatorColor charging)
            SettingsChanged?.Invoke(settings => settings with
            {
                Indicators = settings.Indicators with { Low = low, Medium = medium, High = high, Charging = charging }
            });
    }

    private void ColorModeChanged(object sender, RoutedEventArgs args) =>
        SettingsChanged?.Invoke(settings => settings with
        {
            Indicators = settings.Indicators with { UseColors = UseIndicatorColors.IsChecked == true }
        });

    private void ResetAppearanceClicked(object sender, RoutedEventArgs args) =>
        SettingsChanged?.Invoke(settings => settings with { Indicators = new() });

    private void TaskbarLowChargeChanged(object sender, RoutedPropertyChangedEventArgs<double> args)
    {
        if (!settingOptions)
            SettingsChanged?.Invoke(settings => settings with { TaskbarLowCharge = (int)args.NewValue });
    }

    private void MoveIndicatorUp(object sender, RoutedEventArgs args) => MoveIndicator((Button)sender, -1);
    private void MoveIndicatorDown(object sender, RoutedEventArgs args) => MoveIndicator((Button)sender, 1);

    private void MoveIndicator(Button button, int direction)
    {
        string id = (string)button.Tag;
        var ordered = deviceOptions.Where(option => option.CanOrder).Select(option => option.Id).ToArray();
        SettingsChanged?.Invoke(settings => settings.MoveTaskbarDevice(ordered, id, direction));

        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            int index = Array.FindIndex(deviceOptions, option => option.Id == id);
            if (index < 0 || DeviceOptions.ItemContainerGenerator.ContainerFromIndex(index) is not ContentPresenter item
                || item.ContentTemplate is not { } template)
                return;
            string control = direction < 0 ? "MoveEarlier" : "MoveLater";
            var target = template.FindName(control, item) as Button;
            if (target?.IsEnabled != true)
                target = template.FindName(direction < 0 ? "MoveLater" : "MoveEarlier", item) as Button;
            target?.Focus();
        }));
    }

    private void ResetIndicatorOrderClicked(object sender, RoutedEventArgs args) =>
        SettingsChanged?.Invoke(settings => settings with { TaskbarDeviceOrder = [] });

    private void MoveIndicatorPositionClicked(object sender, RoutedEventArgs args) => MoveIndicatorsRequested?.Invoke();
    private void ResetIndicatorPositionClicked(object sender, RoutedEventArgs args) => ResetIndicatorPositionRequested?.Invoke();

    private void RestartClicked(object sender, RoutedEventArgs args) => RestartRequested?.Invoke();
    private void CheckForUpdatesClicked(object sender, RoutedEventArgs args) => UpdateCheckRequested?.Invoke();

    private void DismissGuide(object sender, RoutedEventArgs args)
    {
        Guide.Visibility = Visibility.Collapsed;
        GuideDismissed?.Invoke();
    }

    private static string DiagnosticSource(DeviceState state)
    {
        string source = state.Device.Transport;
        if (state.Device.BatterySource is { } name && state.HasCurrentReading)
            source += $" · {name}";
        if (state.ObservedAt is { } time && state.Session.LastSuccess != time)
            source += $" · Замер {time.ToLocalTime():dd.MM HH:mm:ss}";
        return source;
    }

    private sealed record DiagnosticRow(string Id, string Name, string Transport, string Charge, string Summary,
        bool Unclassified, bool CanConfigure);
    private sealed record MonitorOption(string? Name, string Label);

    private sealed class DeviceOption((string Id, string Name, string Transport, bool CanOrder) device,
        bool canMoveUp, bool canMoveDown) : INotifyPropertyChanged
    {
        private bool enabled = true;
        public (string Id, string Name, string Transport, bool CanOrder) Device { get; } = device;
        public string Id => Device.Id;
        public string Name => Device.Name;
        public string Transport => Device.Transport;
        public bool CanOrder => Device.CanOrder;
        public bool CanMoveUp => CanOrder && canMoveUp;
        public bool CanMoveDown => CanOrder && canMoveDown;
        public string MoveUpLabel => $"Переместить выше {Name}";
        public string MoveDownLabel => $"Переместить ниже {Name}";
        public event PropertyChangedEventHandler? PropertyChanged;

        public bool Enabled
        {
            get => enabled;
            set
            {
                if (enabled == value)
                    return;
                enabled = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Enabled)));
            }
        }
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr handle);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr handle, IntPtr above, int x, int y, int width, int height, uint flags);
}
