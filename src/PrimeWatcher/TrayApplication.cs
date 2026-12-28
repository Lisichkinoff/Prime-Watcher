using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Win32;
using Velopack;
using Velopack.Sources;
using Forms = System.Windows.Forms;
using Point = System.Drawing.Point;

namespace PrimeWatcher;

internal sealed class TrayApplication : IDisposable
{
    private const string RepositoryUrl = "https://github.com/Lisichkinoff/Prime-Watcher";
    private readonly Application application;
    private readonly TrayPanel panel = new();
    private readonly TaskbarIndicators taskbar;
    private readonly DeviceMonitor monitor = new();
    private readonly BatteryAlerts alerts = new();
    private readonly Dictionary<string, BatteryAlert> recentAlerts = new(StringComparer.OrdinalIgnoreCase);
    private bool updateAnnounced;
    private readonly Forms.ToolStripMenuItem unpin;
    private readonly UpdateManager updates = new(new GithubSource(RepositoryUrl, null, false));
    private readonly DispatcherTimer updateTimer = new();
    private readonly Forms.NotifyIcon tray = new();
    private readonly Forms.ContextMenuStrip menu = new();
    private readonly Forms.ToolStripMenuItem restart;
    private AppSettings settings = new(AutoStart: false, TrayGuideSeen: true) { NotificationsEnabled = false };
    private bool settingsLoaded, damagedSettings, storageError;
    private Icon? icon;
    private string? iconKey;
    private IReadOnlyList<DeviceState> devices;
    private IReadOnlyList<UsbInterfaceDiagnostic> usbInterfaces = [];
    private IReadOnlyList<BatteryTimelineSeries> timeline;
    private bool scanned;
    private bool checking;
    private bool disposed;

    public TrayApplication(Application application)
    {
        this.application = application;
        devices = monitor.SavedDevices;
        timeline = monitor.SavedTimeline;
        taskbar = new TaskbarIndicators();
        // Generated tooltips and scroll bars in system templates look up application resources.
        foreach (var type in new[] { typeof(System.Windows.Controls.ToolTip), typeof(System.Windows.Controls.Primitives.ScrollBar) })
            application.Resources[type] = panel.FindResource(type);
        menu.ShowImageMargin = false;
        menu.Opening += (_, _) => ApplyMenuPalette();
        menu.Items.Add("Открыть Prime Watcher", null, (_, _) => OpenPanel());
        unpin = new Forms.ToolStripMenuItem("Снять закрепление", null, (_, _) =>
            ChangeSettings(settings with { PinnedDevice = null }));
        menu.Items.Add(unpin);
        menu.Items.Add("Настройки", null, (_, _) => OpenPanel(PanelView.Settings));
        menu.Items.Add("Проверить обновления", null, (_, _) =>
        {
            OpenPanel(PanelView.Settings);
            panel.ScrollToUpdates();
            CheckUpdates();
        });
        restart = new Forms.ToolStripMenuItem("Перезапустить сейчас", null, (_, _) => ApplyUpdate()) { Visible = false };
        menu.Items.Add(restart);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Выход", null, (_, _) => application.Shutdown());
        foreach (Forms.ToolStripItem item in menu.Items)
            if (item is Forms.ToolStripMenuItem)
                item.Padding = new Forms.Padding(8, 5, 8, 5);
        tray.ContextMenuStrip = menu;
        tray.BalloonTipClicked += (_, _) =>
        {
            // NotifyIcon doesn't identify which balloon Windows activated.
            if (recentAlerts.Count == 0 && updateAnnounced)
            {
                OpenPanel(PanelView.Settings);
                panel.ScrollToUpdates();
                return;
            }
            OpenPanel();
            panel.ShowAlertChoices(recentAlerts.Values, updateAnnounced);
        };
        tray.MouseClick += (_, args) =>
        {
            if (args.Button != Forms.MouseButtons.Left)
                return;
            if (panel.IsVisible)
                panel.Hide();
            else
                OpenPanel();
        };

        panel.OpenUpdatesRequested += () =>
        {
            OpenPanel(PanelView.Settings);
            panel.ScrollToUpdates();
        };
        panel.PinRequested += id => ChangeSettings(settings with
        {
            PinnedDevice = string.Equals(id, settings.PinnedDevice, StringComparison.OrdinalIgnoreCase) ? null : id
        });
        panel.SettingsChanged += change => ChangeSettings(change(settings));
        panel.MoveIndicatorsRequested += () =>
        {
            if (taskbar.MoveMode)
                taskbar.CancelMove();
            else if (!taskbar.StartMove())
                panel.ShowIndicatorMoveUnavailable();
        };
        panel.MoveIndicatorsCancelled += taskbar.CancelMove;
        panel.ResetIndicatorPositionRequested += () =>
        {
            taskbar.CancelMove();
            ChangeSettings(settings with { TaskbarPosition = null });
        };
        panel.IsVisibleChanged += (_, _) =>
        {
            if (!panel.IsVisible)
                taskbar.CancelMove();
        };
        taskbar.MoveModeChanged += panel.SetIndicatorMoveMode;
        taskbar.PositionChanged += position => ChangeSettings(settings with
        {
            TaskbarPosition = position,
            TaskbarMonitor = settings.TaskbarMonitor is null ? null : position.Monitor
        });
        panel.GuideDismissed += () => ChangeSettings(settings with { TrayGuideSeen = true });
        panel.UpdateCheckRequested += CheckUpdates;
        panel.RestartRequested += ApplyUpdate;
        panel.DiagnosticsRefreshRequested += monitor.RequestManualRefresh;
        panel.SnoozeRequested += id => alerts.Snooze(id, DateTimeOffset.UtcNow);
        monitor.ManualRefreshFailed += () => application.Dispatcher.BeginInvoke(() =>
        {
            if (!disposed)
                panel.FinishRefresh(false);
        });
        monitor.Changed += (snapshot, usb, recorded, manual) => application.Dispatcher.BeginInvoke(() =>
        {
            if (disposed || application.Dispatcher.HasShutdownStarted)
                return;
            devices = snapshot;
            usbInterfaces = usb;
            timeline = recorded;
            scanned = true;
            if (manual)
                panel.FinishRefresh(true);
            if (!settingsLoaded)
                LoadSettings();
            settings = settings.ForConnections(devices);
            foreach (string id in recentAlerts.Keys.Where(id => !DeviceSample.IsStableId(id)
                && !devices.Any(d => d.Device.Id == id)).ToArray())
                recentAlerts.Remove(id);
            if (storageError != monitor.StorageError)
            {
                storageError = monitor.StorageError;
                panel.ShowNotice(storageError ? "Не удалось записать данные. Новые замеры пока хранятся в памяти."
                    : "Сохранение замеров восстановлено.");
            }
            Render();
            try
            {
                var alert = alerts.Check(devices, settings, timeline, DateTimeOffset.UtcNow,
                    settings.NotificationsEnabled && settings.QuietFullscreen && Forms.Screen.AllScreens.Any(TaskbarLayout.IsFullscreen));
                if (alert is not null)
                {
                    recentAlerts[alert.Id] = alert;
                    string title = alert.Name.Length > 60 ? alert.Name[..59] + "…" : alert.Name;
                    tray.ShowBalloonTip(7000, title, alert.Message + (alert.CanSnooze
                        ? "\nНажмите, чтобы отложить напоминание." : ""), Forms.ToolTipIcon.Info);
                }
            }
            catch (Exception ex) { AppLog.Write("Уведомление о заряде", ex); }
        });
        updateTimer.Tick += (_, _) => CheckUpdates();
    }

    private void LoadSettings()
    {
        var loaded = AppSettings.TryLoad(out damagedSettings);
        if (loaded is null)
        {
            if (!scanned)
                panel.ShowNotice("Настройки недоступны. Повторим чтение при следующем опросе. Автозапуск не изменён.");
            return;
        }
        settings = loaded;
        settingsLoaded = true;
        monitor.SetDualSenseCompatibility(settings.DualSenseCompatibilityMode);
        if (damagedSettings)
            panel.ShowNotice("Файл настроек повреждён. Исходник сохранён отдельно. Проверьте настройки автозапуска.");
        else
        {
            if (scanned)
                panel.ShowNotice("Настройки восстановлены.");
            if (updates.IsInstalled)
            {
                try { AppSettings.RegisterAutoStart(settings.AutoStart); }
                catch (Exception ex)
                {
                    AppLog.Write("Автозапуск", ex);
                    panel.ShowAutoStartError();
                }
            }
        }
        panel.SetOptions(settings);
    }

    public void Start()
    {
        string version = updates.CurrentVersion?.ToString()
            ?? typeof(TrayApplication).Assembly.GetName().Version?.ToString(3) ?? "—";
        panel.SetUpdateVersion(version, updates.IsInstalled);
        panel.SetOptions(settings);
        LoadSettings();
        if (updates.IsInstalled)
        {
            panel.ShowUpdate("Новые релизы скачиваются автоматически.");
        }
        else
        {
            panel.ShowUpdate("Автообновление доступно после установки Prime Watcher.");
        }
        Render();
        tray.Visible = true;
        HwndSource.FromHwnd(new WindowInteropHelper(panel).EnsureHandle()).AddHook(OnWindowMessage);
        monitor.Start();
        SystemEvents.PowerModeChanged += PowerModeChanged;
        SystemEvents.UserPreferenceChanged += PreferenceChanged;

        application.Dispatcher.BeginInvoke(() =>
        {
            if (!settings.TrayGuideSeen)
            {
                panel.ShowGuide();
                var screen = Forms.Screen.PrimaryScreen;
                if (screen is null)
                    OpenPanel();
                else
                {
                    var area = screen.WorkingArea;
                    int y = area.Top > screen.Bounds.Top ? area.Top : area.Bottom;
                    panel.Open(new Point(area.Right - 10, y - 1));
                }
            }
            CheckUpdates();
        });
    }

    private void PreferenceChanged(object sender, UserPreferenceChangedEventArgs args) =>
        application.Dispatcher.BeginInvoke(() =>
        {
            if (disposed)
                return;
            panel.ApplyTheme(settings.Theme, force: true);
            Render();
        });

    private void ApplyMenuPalette()
    {
        Color Lookup(string key)
        {
            var color = ((System.Windows.Media.SolidColorBrush)panel.FindResource(key)).Color;
            return Color.FromArgb(color.R, color.G, color.B);
        }
        menu.BackColor = Lookup("PanelFill");
        menu.ForeColor = Lookup("Ink");
        menu.Renderer = SystemParameters.HighContrast ? new Forms.ToolStripSystemRenderer()
            : new Forms.ToolStripProfessionalRenderer(new TrayMenuColors(menu.BackColor, Lookup("Outline"), Lookup("Highlight")));
    }

    private sealed class TrayMenuColors(Color surface, Color border, Color highlight) : Forms.ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground => surface;
        public override Color MenuBorder => border;
        public override Color MenuItemSelected => highlight;
        public override Color MenuItemBorder => MenuItemSelected;
        public override Color SeparatorDark => MenuBorder;
        public override Color SeparatorLight => surface;
    }

    private void OpenPanel(PanelView view = PanelView.Devices) => panel.Open(Forms.Cursor.Position, view);

    private void ChangeSettings(AppSettings next)
    {
        if (!settingsLoaded)
        {
            panel.SetOptions(settings);
            panel.ShowNotice("Изменения недоступны до восстановления чтения настроек.");
            Render();
            return;
        }
        var previous = settings;
        try
        {
            if (updates.IsInstalled && next.AutoStart != previous.AutoStart)
                AppSettings.RegisterAutoStart(next.AutoStart);
            next.Save(backup: !damagedSettings);
            damagedSettings = false;
            if (next.AutoStart != previous.AutoStart)
                panel.ClearAutoStartError();
            settings = next;
            if (!settings.NotificationsEnabled)
            {
                alerts.Reset();
                recentAlerts.Clear();
            }
            if (settings.DualSenseCompatibilityMode != previous.DualSenseCompatibilityMode)
                monitor.SetDualSenseCompatibility(settings.DualSenseCompatibilityMode);
        }
        catch (Exception ex)
        {
            Trace.WriteLine(ex);
            if (updates.IsInstalled && next.AutoStart != previous.AutoStart)
            {
                try { AppSettings.RegisterAutoStart(previous.AutoStart); }
                catch (Exception rollback) { Trace.WriteLine(rollback); }
            }
            panel.ShowNotice("Не удалось сохранить настройки.");
        }
        panel.SetOptions(settings);
        Render();
    }

    private void Render()
    {
        unpin.Enabled = settings.PinnedDevice is not null;
        panel.Render(devices, usbInterfaces, settings, scanned, timeline);
        taskbar.Render(devices, settings);
        try { RenderTrayIcon(); }
        catch (Exception ex) when (ex is ExternalException or Win32Exception or ArgumentException or InvalidOperationException)
        {
            AppLog.Write("Обновление значка в трее", ex);
        }
    }

    private void RenderTrayIcon()
    {
        var supported = devices.Where(device => device.Device.Kind != DeviceKind.Other);
        DeviceState? focus = settings.PinnedDevice is string id
            ? supported.FirstOrDefault(device => string.Equals(device.Device.Id, id, StringComparison.OrdinalIgnoreCase))
            : supported.FirstOrDefault(device => device.HasCurrentReading)
                ?? supported.FirstOrDefault(device => device.KeepLastChargeVisible)
                ?? supported.FirstOrDefault(device => device.Connected);
        var appearance = TrayIcon.Appearance(focus);
        if (focus is null && settings.PinnedDevice is not null && scanned)
            appearance = ("offline", null, true);
        bool showAppIcon = settings.PinnedDevice is null
            || appearance is { Reading: null, Offline: false };
        var color = focus is null ? IndicatorColor.Auto : settings.Indicators.ColorFor(appearance.Reading,
            focus.IsCharging, focus.IsLastReading, settings.LowChargeFor(focus.Device));
        string nextIconKey = showAppIcon ? "app" : $"{appearance.Key}:{color}";
        if (nextIconKey != iconKey)
        {
            var next = showAppIcon ? LoadAppIcon()
                : TrayIcon.Create(appearance.Reading, appearance.Offline, focus?.IsLastReading == true, color);
            try { tray.Icon = next; }
            catch
            {
                next.Dispose();
                throw;
            }
            icon?.Dispose();
            icon = next;
            iconKey = nextIconKey;
        }

        string tooltip = focus is not null
            ? $"{settings.DeviceName(focus.Device)} · {(focus.Connected || focus.IsLastReading ? focus.Charge : "Отключено")}"
            : appearance.Offline ? "Prime Watcher · Устройство отключено" : "Prime Watcher";
        tray.Text = tooltip.Length <= 127 ? tooltip : tooltip[..126] + "…";
    }

    private static Icon LoadAppIcon()
    {
        using var stream = Application.GetResourceStream(new Uri("PrimeWatcher.ico", UriKind.Relative)).Stream;
        var size = Forms.SystemInformation.SmallIconSize;
        return new Icon(stream, size.Width, size.Height);
    }

    private bool ReadyToRestart => updates.IsInstalled && updates.UpdatePendingRestart is not null;

    private async void CheckUpdates()
    {
        if (checking || !updates.IsInstalled)
            return;

        updateTimer.Stop();
        checking = true;
        bool downloading = false;
        TimeSpan interval = TimeSpan.FromDays(1);
        try
        {
            if (updates.UpdatePendingRestart is { } pending)
            {
                ShowReadyUpdate(pending, ReleaseNotes.Summarize(pending.NotesMarkdown));
                return;
            }
            restart.Visible = false;
            panel.ShowReleaseNotes("");
            panel.ShowUpdate("Проверка обновлений…", busy: true);
            UpdateInfo? available = await updates.CheckForUpdatesAsync();
            if (disposed)
                return;
            if (available is null)
            {
                panel.ShowUpdate("Установлена актуальная версия. Проверка повторится автоматически.");
                return;
            }

            string version = available.TargetFullRelease.Version.ToString();
            string notes = ReleaseNotes.Summarize(available.TargetFullRelease.NotesMarkdown);
            panel.ShowReleaseNotes(notes);
            downloading = true;
            panel.ShowUpdate($"Скачивание версии {version}…", busy: true, progress: 0);
            IProgress<int> progress = new Progress<int>(percent =>
            {
                if (downloading && !disposed)
                    panel.ShowUpdate($"Скачивание версии {version} · {percent}%", busy: true, progress: percent);
            });
            await updates.DownloadUpdatesAsync(available, progress.Report);
            downloading = false;
            if (disposed)
                return;
            ShowReadyUpdate(available.TargetFullRelease, notes);
            string balloon = notes.Length == 0 ? $"Версия {version} установится при следующем запуске." : notes;
            if (balloon.Length > 240)
                balloon = balloon[..239].TrimEnd() + "…";
            if (settings.NotificationsEnabled && settings.UpdateNotifications
                && !(settings.QuietFullscreen && Forms.Screen.AllScreens.Any(TaskbarLayout.IsFullscreen)))
            {
                updateAnnounced = true;
                tray.ShowBalloonTip(5000, $"Prime Watcher {version}", balloon, Forms.ToolTipIcon.Info);
            }
        }
        catch (Exception ex)
        {
            Trace.WriteLine(ex);
            interval = TimeSpan.FromHours(1);
            if (!disposed)
                panel.ShowUpdate("Проверить или скачать обновление не удалось. Повторим через час.");
        }
        finally
        {
            downloading = false;
            checking = false;
            if (!disposed)
            {
                updateTimer.Interval = interval;
                updateTimer.Start();
            }
        }
    }

    private void ShowReadyUpdate(VelopackAsset update, string notes)
    {
        restart.Visible = true;
        panel.ShowReleaseNotes(notes);
        panel.ShowUpdate($"Версия {update.Version} скачана. Обновление установится при следующем запуске.", ready: true);
    }

    private void ApplyUpdate()
    {
        try
        {
            if (ReadyToRestart)
                updates.ApplyUpdatesAndRestart(updates.UpdatePendingRestart!);
        }
        catch (Exception ex)
        {
            Trace.WriteLine(ex);
            OpenPanel(PanelView.Settings);
            panel.ScrollToUpdates();
            panel.ShowUpdate("Перезапуск не удался. Обновление установится при следующем запуске.", ready: true);
        }
    }

    private void PowerModeChanged(object sender, PowerModeChangedEventArgs args)
    {
        if (args.Mode == PowerModes.Resume)
            monitor.RequestRefresh();
    }

    private IntPtr OnWindowMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == 0x0219) // WM_DEVICECHANGE
            monitor.RequestRefresh();
        else if (message == 0x007E) // WM_DISPLAYCHANGE
        {
            taskbar.ResetDockRetry();
            application.Dispatcher.BeginInvoke(panel.RefreshMonitorOptions);
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        disposed = true;
        SystemEvents.PowerModeChanged -= PowerModeChanged;
        SystemEvents.UserPreferenceChanged -= PreferenceChanged;
        updateTimer.Stop();
        monitor.Dispose();
        tray.Dispose();
        menu.Dispose();
        icon?.Dispose();
    }
}
