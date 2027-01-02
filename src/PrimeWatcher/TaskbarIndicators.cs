using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using Forms = System.Windows.Forms;
using ScreenPoint = System.Drawing.Point;

namespace PrimeWatcher;

internal sealed class DockRetry
{
    private IntPtr taskbar;
    private long next, nextLog;
    private int lastError;
    public int Failures { get; private set; }

    public void Reset()
    {
        Failures = 0;
        next = nextLog = 0;
    }

    public bool CanAttempt(IntPtr parent, long now)
    {
        if (parent != taskbar)
        {
            taskbar = parent;
            Reset();
        }
        return now >= next;
    }

    public bool Fail(int code, long now)
    {
        Failures++;
        next = now + (Failures switch { 1 => 5_000, 2 => 30_000, 3 => 120_000, _ => 300_000 });
        if (code == lastError && now < nextLog)
            return false;
        lastError = code;
        nextLog = now + 900_000;
        return true;
    }
}

internal sealed class TaskbarIndicators : Window
{
    private const double RowHeight = 30;
    private const int NoSize = 0x0001;
    private const int NoMove = 0x0002;
    private const int NoZOrder = 0x0004;
    private const int NoActivate = 0x0010;
    private const int ShowWindowFlag = 0x0040;
    private const int ChildWindow = 0x40000000;
    private const int TransparentStyle = 0x00000020;
    private const int NoActivateStyle = 0x08000000;
    private const uint ForegroundEvent = 0x0003;
    private const uint ReorderEvent = 0x8004;
    private const uint SkipOwnProcess = 0x0002;
    private static readonly IntPtr TopmostWindow = new(-1);
    private static readonly IReadOnlyDictionary<DeviceKind, Geometry> Glyphs = new Dictionary<DeviceKind, Geometry>
    {
        [DeviceKind.Headset] = Geometry.Parse("M2,10 V8 A6,6 0 0 1 14,8 V10 M2,9 H5 V15 H3 A1,1 0 0 1 2,14 Z M14,9 H11 V15 H13 A1,1 0 0 0 14,14 Z"),
        [DeviceKind.Mouse] = Geometry.Parse("M8,1 A5,5 0 0 1 13,6 V10 A5,5 0 0 1 3,10 V6 A5,5 0 0 1 8,1 Z M8,1 V6"),
        [DeviceKind.Keyboard] = Geometry.Parse("M1,4 H15 V12 H1 Z M4,7 H5 M7,7 H8 M10,7 H11 M4,9 H5 M7,9 H12"),
        [DeviceKind.Gamepad] = Geometry.Parse("M5,4 H11 C14,4 15,8 15,11 C15,13 13,13 12,12 L10,10 H6 L4,12 C3,13 1,13 1,11 C1,8 2,4 5,4 Z M5,6 V9 M3.5,7.5 H6.5 M10,7.5 H10.2 M12.5,7.5 H12.7")
    };
    // The layered window needs an opaque hit surface while the strip is movable.
    private static readonly Brush DragSurface = FrozenBrush(0x32, 0x2A, 0x46);
    private static readonly Effect DarkOutline = IconShadow(Colors.Black);
    private static readonly Effect LightOutline = IconShadow(Colors.White);

    private readonly StackPanel row = new()
    {
        Orientation = Orientation.Horizontal, IsHitTestVisible = false, UseLayoutRounding = true,
        HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top
    };
    private readonly DispatcherTimer layoutTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer hoverTimer = new() { Interval = TimeSpan.FromMilliseconds(80) };
    private readonly DispatcherTimer orderTimer = new(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly DispatcherTimer dragTimer = new(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(16) };
    private readonly WinEventCallback orderChanged;
    private IntPtr handle;
    private HwndSource? dock;
    private IntPtr dockParent;
    private readonly DockRetry dockRetry = new();
    public void ResetDockRetry() => dockRetry.Reset();
    private IntPtr taskbar;
    private IntPtr reorderHook;
    private IntPtr foregroundHook;
    private Indicator[] indicators = [];
    private Indicator[] shown = [];
    private TaskbarLayout? placed;
    private IndicatorPosition? floatingPosition;
    private string? selectedMonitor;
    private ScreenPoint? pressPoint;
    private ScreenPoint dragOffset;
    private IntPtr lastForeground;
    private IntPtr startOrSearchWindow;
    private bool checking;
    private bool enabled;
    private bool showOverFullscreen;
    private bool closed;
    private bool highContrast;
    private bool renderedLight;
    private bool renderedFloating;
    private double renderedWidth;
    private bool dragging;
    private double itemWidth;
    private IndicatorOptions options = new();
    private IndicatorOptions? renderedOptions;
    private int unavailableReads;

    public TaskbarIndicators()
    {
        WindowStyle = WindowStyle.None;
        WindowStartupLocation = WindowStartupLocation.Manual;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        SizeToContent = SizeToContent.WidthAndHeight;
        UseLayoutRounding = true;
        Title = "Prime Watcher · Индикаторы заряда";
        Content = row;
        layoutTimer.Tick += (_, _) => _ = RefreshAsync();
        hoverTimer.Tick += (_, _) => UpdateHover();
        orderChanged = (_, _, _, _, _, _, _) => KeepWindowAbove();
        orderTimer.Tick += (_, _) => KeepWindowAbove();
        dragTimer.Tick += (_, _) =>
        {
            // The strip does not activate, so Windows can stop delivering mouse events outside it.
            int button = Forms.SystemInformation.MouseButtonsSwapped ? 0x02 : 0x01;
            TrackDrag(released: GetAsyncKeyState(button) >= 0);
        };
    }

    public event Action<IndicatorPosition>? PositionChanged;
    public event Action<bool>? MoveModeChanged;
    public bool MoveMode { get; private set; }

    public bool StartMove()
    {
        if (closed || !enabled || indicators.Length == 0)
            return false;
        bool wasVisible = GetWindowRect(ActiveHandle, out var bounds) && IsWindowVisible(ActiveHandle);
        SetMoveMode(true);
        if (!wasVisible)
        {
            PlaceNearTaskbar(ResolveScreen());
            return true;
        }
        RemoveDock();
        ShowAt(bounds.Left, bounds.Top, bounds.Width, bounds.Height, TaskbarLayout.FindTaskbar(Forms.Screen.FromPoint(
            new ScreenPoint(bounds.Left, bounds.Top))));
        return true;
    }

    public void CancelMove()
    {
        if (!MoveMode)
            return;
        SetMoveMode(false);
        _ = RefreshAsync();
    }

    private IntPtr ActiveHandle => dock is { IsDisposed: false } ? dock.Handle : handle;

    private void SetMoveMode(bool active)
    {
        if (MoveMode == active)
            return;
        MoveMode = active;
        row.Background = active ? SystemParameters.HighContrast ? SystemColors.WindowBrush : DragSurface : null;
        row.IsHitTestVisible = active;
        row.Cursor = active ? Cursors.SizeAll : null;
        UpdateInputStyle(ActiveHandle);
        if (!active)
        {
            pressPoint = null;
            dragging = false;
            dragTimer.Stop();
        }
        if (!RenderRow(shown.Length, renderedLight, renderedFloating, force: true))
            shown = [];
        MoveModeChanged?.Invoke(active);
    }

    private void UpdateInputStyle(IntPtr window)
    {
        if (window == IntPtr.Zero)
            return;
        int style = GetWindowLong(window, -20);
        int next = MoveMode ? style & ~TransparentStyle : style | TransparentStyle;
        if (next != style)
            SetWindowLong(window, -20, next);
    }

    public void Render(IReadOnlyList<DeviceState> devices, AppSettings settings)
    {
        var next = settings.ShowTaskbarIndicators ? GetIndicators(devices, settings) : [];
        if (enabled == settings.ShowTaskbarIndicators && showOverFullscreen == settings.TaskbarShowOverFullscreen
            && selectedMonitor == settings.TaskbarMonitor && floatingPosition == settings.TaskbarPosition
            && options == settings.Indicators && indicators.AsSpan().SequenceEqual(next))
            return;
        enabled = settings.ShowTaskbarIndicators;
        showOverFullscreen = settings.TaskbarShowOverFullscreen;
        floatingPosition = settings.TaskbarPosition;
        if (selectedMonitor != settings.TaskbarMonitor)
            dockRetry.Reset();
        selectedMonitor = settings.TaskbarMonitor;
        indicators = next;
        options = settings.Indicators;
        itemWidth = ItemWidth(indicators, settings);

        if (!enabled || indicators.Length == 0)
        {
            layoutTimer.Stop();
            ClearPlacement();
            return;
        }

        layoutTimer.Start();
        _ = RefreshAsync();
    }

    internal static string LevelSymbol(BatteryLevel level) => level switch
    {
        BatteryLevel.Empty => "▱",
        BatteryLevel.Low => "▰▱▱",
        BatteryLevel.Medium => "▰▰▱",
        _ => "▰▰▰"
    };

    private async Task RefreshAsync()
    {
        if (closed || !enabled || indicators.Length == 0 || MoveMode)
            return;
        try
        {
            Forms.Screen screen = ResolveScreen();
            IntPtr shellTaskbar = TaskbarLayout.FindTaskbar(screen);
            if (floatingPosition is { } position)
            {
                int x = position.Monitor is null ? position.X : screen.Bounds.Left + position.X;
                int y = position.Monitor is null ? position.Y : screen.Bounds.Top + position.Y;
                PlaceFloating(x, y, screen);
                return;
            }
            if (HideForFullscreen(screen))
                return;
            if (placed is { } layout)
            {
                if (layout.Taskbar == shellTaskbar)
                {
                    Place(layout);
                    if (placed is not null && StartOrSearchWindow() != IntPtr.Zero)
                        return;
                }
                else
                {
                    ClearPlacement();
                }
            }
            if (checking)
                return;
            checking = true;
            try
            {
                var result = await Task.Run(() => TaskbarLayout.Read(shellTaskbar));
                if (screen.Equals(ResolveScreen()) && shellTaskbar == TaskbarLayout.FindTaskbar(screen))
                    ApplyLayout(result.Layout, result.Unavailable, screen);
            }
            finally
            {
                checking = false;
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("Обновление расположения индикаторов", ex);
        }
    }

    private Forms.Screen ResolveScreen()
    {
        string? name = selectedMonitor ?? floatingPosition?.Monitor;
        if (name is not null)
        {
            var screen = Forms.Screen.AllScreens.FirstOrDefault(item =>
                string.Equals(item.DeviceName, name, StringComparison.OrdinalIgnoreCase));
            if (screen is not null)
                return screen;
        }
        if (name is null && floatingPosition is { } oldPosition)
            return Forms.Screen.FromPoint(new ScreenPoint(oldPosition.X, oldPosition.Y));
        return Forms.Screen.PrimaryScreen ?? Forms.Screen.FromPoint(ScreenPoint.Empty);
    }

    private void ApplyLayout(TaskbarLayout? layout, bool unavailable, Forms.Screen screen)
    {
        if (closed || !enabled || indicators.Length == 0 || floatingPosition is not null || MoveMode
            || HideForFullscreen(screen))
            return;
        if (placed is not null && StartOrSearchWindow() != IntPtr.Zero)
            return;
        if (layout is not null)
        {
            unavailableReads = 0;
            Place(layout);
        }
        else if (!screen.Primary || (showOverFullscreen && TaskbarLayout.IsFullscreen(screen)))
        {
            PlaceNearTaskbar(screen);
        }
        else if (!unavailable || placed is null || ++unavailableReads >= 3)
        {
            ClearPlacement();
        }
    }

    private void ClearPlacement()
    {
        StopTrackingOrder();
        placed = null;
        unavailableReads = 0;
        SetMoveMode(false);
        hoverTimer.Stop();
        RemoveDock();
        Hide();
    }

    private void Place(TaskbarLayout layout)
    {
        var screen = Forms.Screen.FromHandle(layout.Taskbar);
        if (HideForFullscreen(screen))
            return;

        int perItem = (int)Math.Ceiling(itemWidth * layout.Scale);
        int capacity = Math.Max(0, (layout.Right - layout.Left) / perItem);
        if (!RenderRow(capacity, layout.Light, floating: false))
        {
            if (!screen.Primary || (showOverFullscreen && TaskbarLayout.IsFullscreen(screen)))
                PlaceNearTaskbar(screen);
            else
                ClearPlacement();
            return;
        }

        int width = PixelWidth(layout.Scale);
        int height = PixelHeight(layout.Scale);
        int x = layout.Right - width;
        int y = layout.Top + (layout.Height - height + 1) / 2;
        placed = layout;
        // Start can put Explorer above ordinary topmost windows. Keep the strip in the
        // taskbar's own window hierarchy unless a full-screen app needs an overlay.
        bool overlay = showOverFullscreen && StartOrSearchWindow() == IntPtr.Zero && TaskbarLayout.IsFullscreen(screen);
        if (!overlay && TryDock(layout.Taskbar, x, y, width, height))
        {
            if (orderTimer.IsEnabled)
                StopTrackingOrder();
            return;
        }
        RemoveDock();
        ShowAt(x, y, width, height, layout.Taskbar);
    }

    private bool TryDock(IntPtr parent, int x, int y, int width, int height)
    {
        if (dock is not { IsDisposed: false } || dockParent != parent)
        {
            RemoveDock();
            if (!dockRetry.CanAttempt(parent, Environment.TickCount64) || !AreDpiAwarenessContextsEqual(
                    GetThreadDpiAwarenessContext(), GetWindowDpiAwarenessContext(parent)))
                return false;
            try
            {
                var parameters = new HwndSourceParameters(Title, width, height)
                {
                    ParentWindow = parent,
                    WindowStyle = ChildWindow,
                    ExtendedWindowStyle = NoActivateStyle | (MoveMode ? 0 : TransparentStyle),
                    UsesPerPixelTransparency = true
                };
                dock = new HwndSource(parameters);
                dockParent = parent;
                if (IsVisible)
                    Hide();
                Content = null;
                dock.RootVisual = row;
                dock.AddHook(DockWindowMessage);
                UpdateInputStyle(dock.Handle);
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or ExternalException)
            {
                return DockFailed(ex);
            }
        }

        var local = new ScreenPoint(x, y);
        if (!GetWindowRect(dock.Handle, out var current) || current.Left != x || current.Top != y
            || current.Width != width || current.Height != height || !IsWindowVisible(dock.Handle))
        {
            if (!ScreenToClient(parent, ref local)
                || !SetWindowPos(dock.Handle, IntPtr.Zero, local.X, local.Y, width, height, NoActivate | ShowWindowFlag))
            {
                return DockFailed(new Win32Exception(Marshal.GetLastWin32Error()));
            }
        }
        if (dockRetry.Failures > 0)
        {
            AppLog.Write($"Встраивание в панель задач восстановлено. Неудачных попыток: {dockRetry.Failures}.");
            dockRetry.Reset();
        }
        return true;
    }

    private bool DockFailed(Exception ex)
    {
        RemoveDock();
        int code = ex is Win32Exception win32 ? win32.NativeErrorCode : ex.HResult;
        if (dockRetry.Fail(code, Environment.TickCount64))
            AppLog.Write($"Индикаторы в отдельном окне. Код: {code}, попыток: {dockRetry.Failures}.", ex);
        return false;
    }

    private void RemoveDock()
    {
        if (dock is null)
            return;
        if (!dock.IsDisposed)
            dock.Dispose();
        dock = null;
        dockParent = IntPtr.Zero;
        if (!closed)
            Content = row;
    }

    private static IntPtr DockWindowMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message != 0x0021) // WM_MOUSEACTIVATE
            return IntPtr.Zero;
        handled = true;
        return new IntPtr(3); // MA_NOACTIVATE
    }

    private void PlaceNearTaskbar(Forms.Screen screen)
    {
        var area = screen.WorkingArea;
        PlaceFloating(area.Right, area.Bottom, screen, anchor: true);
    }

    private void PlaceFloating(int x, int y, Forms.Screen screen, bool anchor = false)
    {
        if (!MoveMode && HideForFullscreen(screen))
            return;

        placed = null;
        unavailableReads = 0;
        RemoveDock();
        var bounds = screen.Bounds;
        x = Math.Clamp(x, bounds.Left, bounds.Right - 1);
        y = Math.Clamp(y, bounds.Top, bounds.Bottom - 1);
        new WindowInteropHelper(this).EnsureHandle();
        // Move to the new monitor before measuring. The HWND then reports that monitor's DPI.
        if (!screen.Equals(Forms.Screen.FromHandle(handle)))
            SetWindowPos(handle, IntPtr.Zero, x, y, 1, 1, NoActivate | NoZOrder);
        double scale = Math.Max(96, GetDpiForWindow(handle)) / 96.0;
        int capacity = Math.Max(1, bounds.Width / (int)Math.Ceiling(itemWidth * scale));
        if (!RenderRow(capacity, light: false, floating: true))
            return;

        int width = PixelWidth(scale);
        int height = PixelHeight(scale);
        if (anchor)
        {
            int margin = (int)Math.Ceiling(8 * scale);
            x -= width + margin;
            y -= height + margin;
        }
        x = Math.Clamp(x, bounds.Left, Math.Max(bounds.Left, bounds.Right - width));
        y = Math.Clamp(y, bounds.Top, Math.Max(bounds.Top, bounds.Bottom - height));
        ShowAt(x, y, width, height, TaskbarLayout.FindTaskbar(screen));
    }

    private int PixelWidth(double scale) => (int)Math.Ceiling(itemWidth * shown.Length * scale);
    private static int PixelHeight(double scale) => (int)Math.Ceiling(RowHeight * scale);

    private bool RenderRow(int capacity, bool light, bool floating, bool force = false)
    {
        Indicator[] visible = VisibleIndicators(indicators, capacity);
        if (visible.Length == 0)
            return false;

        bool contrastChanged = highContrast != SystemParameters.HighContrast;
        highContrast = SystemParameters.HighContrast;
        if (force || renderedOptions != options || renderedWidth != itemWidth || renderedLight != light || renderedFloating != floating
            || contrastChanged || !shown.SequenceEqual(visible))
        {
            renderedLight = light;
            renderedFloating = floating;
            renderedWidth = itemWidth;
            renderedOptions = options;
            DrawRow(row, visible, itemWidth, options, light, floating, MoveMode);
            shown = visible;
        }
        hoverTimer.IsEnabled = !highContrast && !MoveMode && row.Children.OfType<IndicatorCell>().Any(cell => cell.CanReveal);
        return true;
    }

    // Both strip windows pass mouse input through to Explorer. Check screen coordinates
    // without enabling hit testing or intercepting clicks on the taskbar.
    private void UpdateHover()
    {
        var window = ActiveHandle;
        if (window == IntPtr.Zero || !IsWindowVisible(window) || !GetWindowRect(window, out var bounds))
            return;
        var cursor = Forms.Cursor.Position;
        int index = HoveredIndex(cursor.X - bounds.Left, cursor.Y - bounds.Top,
            bounds.Width, bounds.Height, row.Children.Count);
        for (int i = 0; i < row.Children.Count; i++)
            if (row.Children[i] is IndicatorCell cell)
                cell.Reveal(i == index);
    }

    internal static int HoveredIndex(int x, int y, int width, int height, int count) =>
        x >= 0 && x < width && y >= 0 && y < height && count > 0 ? x * count / width : -1;

    private void ShowAt(int x, int y, int width, int height, IntPtr shellTaskbar)
    {
        new WindowInteropHelper(this).EnsureHandle();
        if (!IsVisible)
        {
            Show();
            UpdateInputStyle(handle);
            SetWindowPos(handle, TopmostWindow, x, y, width, height, NoActivate);
        }
        if (!GetWindowRect(handle, out var current) || current.Left != x || current.Top != y
            || current.Width != width || current.Height != height)
            SetWindowPos(handle, IntPtr.Zero, x, y, width, height, NoActivate | NoZOrder);
        TrackWindowOrder(shellTaskbar);
    }

    private IntPtr StripWindowMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == 0x0021) // WM_MOUSEACTIVATE
        {
            handled = true;
            return new IntPtr(3); // MA_NOACTIVATE
        }
        if (!MoveMode)
            return IntPtr.Zero;
        if (message == 0x0201 && GetWindowRect(window, out var bounds)) // WM_LBUTTONDOWN
        {
            var cursor = MouseMessagePosition(window, lParam);
            pressPoint = cursor;
            dragOffset = new ScreenPoint(cursor.X - bounds.Left, cursor.Y - bounds.Top);
            dragTimer.Start();
            handled = true;
        }
        else if (message == 0x0202) // WM_LBUTTONUP
        {
            TrackDrag(released: true, MouseMessagePosition(window, lParam));
            handled = true;
        }
        return IntPtr.Zero;
    }

    private void TrackDrag(bool released, ScreenPoint? releasePoint = null)
    {
        if (pressPoint is not { } pressed)
            return;
        var cursor = releasePoint ?? Forms.Cursor.Position;
        var screen = Forms.Screen.FromPoint(cursor);
        var dragSize = Forms.SystemInformation.DragSize;
        if (dragging || Math.Abs(cursor.X - pressed.X) >= dragSize.Width / 2
            || Math.Abs(cursor.Y - pressed.Y) >= dragSize.Height / 2)
        {
            dragging = true;
            PlaceFloating(cursor.X - dragOffset.X, cursor.Y - dragOffset.Y, screen);
        }
        if (!released)
            return;
        bool moved = dragging;
        pressPoint = null;
        dragging = false;
        dragTimer.Stop();
        if (moved)
        {
            SetMoveMode(false);
            if (GetWindowRect(handle, out var bounds))
                PositionChanged?.Invoke(new IndicatorPosition(bounds.Left - screen.Bounds.Left,
                    bounds.Top - screen.Bounds.Top, screen.DeviceName));
            else
                _ = RefreshAsync();
        }
    }

    private static ScreenPoint MouseMessagePosition(IntPtr window, IntPtr lParam)
    {
        long position = lParam.ToInt64();
        var point = new ScreenPoint(unchecked((short)position), unchecked((short)(position >> 16)));
        return ClientToScreen(window, ref point) ? point : Forms.Cursor.Position;
    }

    private void TrackWindowOrder(IntPtr shellTaskbar)
    {
        if (taskbar != shellTaskbar || !orderTimer.IsEnabled)
        {
            StopTrackingOrder();
            taskbar = shellTaskbar;
            GetWindowThreadProcessId(taskbar, out uint explorerProcess);
            if (explorerProcess != 0)
                reorderHook = SetWinEventHook(ReorderEvent, ReorderEvent, IntPtr.Zero, orderChanged,
                    explorerProcess, 0, SkipOwnProcess);
            foregroundHook = SetWinEventHook(ForegroundEvent, ForegroundEvent, IntPtr.Zero, orderChanged,
                0, 0, SkipOwnProcess);
            orderTimer.Start();
        }
        KeepWindowAbove();
    }

    private IntPtr StartOrSearchWindow()
    {
        IntPtr foreground = TaskbarLayout.GetForegroundWindow();
        if (lastForeground != foreground)
        {
            lastForeground = foreground;
            startOrSearchWindow = TaskbarLayout.IsStartOrSearchWindow(foreground) ? foreground : IntPtr.Zero;
        }
        return startOrSearchWindow;
    }

    private bool HideForFullscreen(Forms.Screen screen)
    {
        if (showOverFullscreen || StartOrSearchWindow() != IntPtr.Zero || !TaskbarLayout.IsFullscreen(screen))
            return false;
        ClearPlacement();
        return true;
    }

    private void KeepWindowAbove()
    {
        // Explorer raises its own topmost window on interaction. Layout queries run separately
        // so an accessibility query cannot delay restoring the indicator's window order.
        if (closed || !IsVisible)
            return;
        if (TaskbarLayout.IsAbove(taskbar, handle) || TaskbarLayout.IsAbove(StartOrSearchWindow(), handle)
            || (showOverFullscreen && TaskbarLayout.IsCoveredByOtherWindow(handle))
            || (MoveMode && TaskbarLayout.IsAbove(TaskbarLayout.GetForegroundWindow(), handle)))
            SetWindowPos(handle, TopmostWindow, 0, 0, 0, 0, NoActivate | NoSize | NoMove);
    }

    private void StopTrackingOrder()
    {
        orderTimer.Stop();
        if (reorderHook != IntPtr.Zero)
            UnhookWinEvent(reorderHook);
        if (foregroundHook != IntPtr.Zero)
            UnhookWinEvent(foregroundHook);
        reorderHook = foregroundHook = taskbar = IntPtr.Zero;
        lastForeground = startOrSearchWindow = IntPtr.Zero;
    }

    internal static Indicator[] GetIndicators(IReadOnlyList<DeviceState> devices, AppSettings settings) =>
        settings.GetTaskbarDevices(devices).Select(device =>
        {
            var appearance = TrayIcon.Appearance(device);
            bool selected = string.Equals(device.Device.Id, settings.PinnedDevice, StringComparison.OrdinalIgnoreCase);
            string? value = !settings.TaskbarShowValues ? null : appearance.Reading?.Percent is not null ? appearance.Reading.Text
                : appearance.Reading?.Level is BatteryLevel level ? LevelSymbol(level) : "—";
            var color = settings.Indicators.ColorFor(appearance.Reading, device.IsCharging, device.IsLastReading,
                settings.LowChargeFor(device.Device));
            return new Indicator(device.Device.Kind, value,
                $"{settings.DeviceName(device.Device)} · {device.Charge} · {device.Detail}",
                selected, device.IsLastReading, color, device.IsCharging, settings.TaskbarOrderIndex(device.Device.Id),
                appearance.Reading?.IsLow(settings.LowChargeFor(device.Device)) == true);
        }).ToArray();

    private static double ItemWidth(Indicator[] items, AppSettings settings) =>
        settings.Indicators.ItemWidth(settings.TaskbarShowValues, items.Any(item => item.Value?.Length > 4));

    internal static Indicator[] VisibleIndicators(Indicator[] source, int capacity) =>
        source.OrderBy(item => item.Order).ThenByDescending(item => item.Selected).ThenBy(item => item.Kind)
            .ThenBy(item => item.LastReading).Take(capacity).OrderBy(item => item.Order).ThenBy(item => item.Kind).ToArray();

    internal static bool RenderPreview(StackPanel preview, IReadOnlyList<DeviceState> devices, AppSettings settings)
    {
        var visible = VisibleIndicators(GetIndicators(devices, settings), int.MaxValue);
        bool floating = settings.TaskbarPosition is not null;
        bool light = !floating && TaskbarLayout.ReadLightTheme();
        var state = new PreviewState(light, floating, SystemParameters.HighContrast, settings.TaskbarShowValues, settings.Indicators);
        if (preview.Tag is not ValueTuple<PreviewState, Indicator[]> previous
            || previous.Item1 != state || !previous.Item2.SequenceEqual(visible))
        {
            preview.Tag = (state, visible);
            preview.Background = state.HighContrast ? SystemColors.WindowBrush : light ? Brushes.WhiteSmoke : DragSurface;
            DrawRow(preview, visible, ItemWidth(visible, settings), settings.Indicators, light, floating);
        }
        return visible.Length > 0;
    }

    private static void DrawRow(StackPanel target, Indicator[] visible, double width, IndicatorOptions options, bool light, bool floating,
        bool moving = false)
    {
        bool highContrast = SystemParameters.HighContrast;
        bool lightSurface = highContrast ? SystemColors.WindowColor.G > 127 : light && !moving;
        var foreground = highContrast ? SystemColors.WindowTextBrush : lightSurface ? Brushes.Black : Brushes.White;
        var charging = highContrast ? foreground : IndicatorSwatch.Resolve(
            options.UseColors ? options.Charging : IndicatorColor.Green, lightSurface);
        target.Effect = floating && !moving ? lightSurface ? LightOutline : DarkOutline : null;
        target.Children.Clear();
        foreach (var indicator in visible)
            target.Children.Add(CreateItem(indicator, highContrast ? foreground : IndicatorSwatch.Resolve(indicator.Color, lightSurface),
                charging, width, options));
    }

    private static FrameworkElement CreateItem(Indicator indicator, Brush foreground, Brush charging, double width, IndicatorOptions options)
    {
        var item = new IndicatorCell
        {
            Width = width,
            Height = RowHeight,
            VerticalAlignment = VerticalAlignment.Center,
            Background = Brushes.Transparent,
            ToolTip = indicator.Description
        };
        AutomationProperties.SetName(item, indicator.Description);
        var group = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Height = RowHeight,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        item.Children.Add(group);
        var glyph = new Grid
        {
            Width = options.IconSize,
            Height = options.IconSize,
            Margin = new Thickness(0, 0, indicator.Value is null ? 0 : 6, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        glyph.Children.Add(new Path
        {
            Data = DeviceGlyph(indicator.Kind),
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Stroke = foreground,
            StrokeThickness = Math.Max(1, options.IconSize * 1.25 / 16),
            StrokeLineJoin = PenLineJoin.Round,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round
        });
        group.Children.Add(glyph);
        if (indicator.Value is not null)
        {
            var label = new TextBlock
            {
                Text = indicator.Value,
                Foreground = foreground,
                FontSize = options.FontSize,
                FontFamily = new FontFamily("Segoe UI"),
                FontWeight = FontWeights.SemiBold,
                // Centre the visible Segoe UI digits with the glyph, accounting for line spacing.
                UseLayoutRounding = false,
                Margin = new Thickness(0, 0, 0, 2.0 * options.FontSize / 13),
                VerticalAlignment = VerticalAlignment.Center
            };
            group.Children.Add(label);
        }
        if (indicator.Charging)
        {
            var bolt = new Path
            {
                Data = ChargingGlyph, Fill = charging, Stretch = Stretch.Uniform, Width = 7, Height = 11,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 0, 0)
            };
            if (indicator.Value is null || indicator.Value.StartsWith('▱') || indicator.Value.StartsWith('▰'))
            {
                bolt.HorizontalAlignment = HorizontalAlignment.Right;
                bolt.VerticalAlignment = VerticalAlignment.Bottom;
                bolt.Margin = new Thickness(0, 0, -5, -3);
                glyph.Children.Add(bolt);
            }
            else
                group.Children.Add(bolt);
        }
        if (!indicator.Low && !SystemParameters.HighContrast)
            item.SetRestingOpacity((indicator.LastReading ? 0.72 : 1) * (100 - options.ValueTransparency) / 100);
        return item;
    }

    internal sealed class IndicatorCell : Grid
    {
        private double restingOpacity = 1;
        public bool CanReveal => restingOpacity < 1;

        public void SetRestingOpacity(double opacity)
        {
            if (opacity >= 1)
                return;
            Opacity = restingOpacity = opacity;
            // Settings preview receives native WPF hover events.
            MouseEnter += (_, _) => Reveal(true);
            MouseLeave += (_, _) => Reveal(false);
        }

        public void Reveal(bool hovered)
        {
            double opacity = hovered ? 1 : restingOpacity;
            if (Opacity != opacity)
                Opacity = opacity;
        }
    }

    internal static Geometry DeviceGlyph(DeviceKind kind) => Glyphs[kind];

    protected override void OnSourceInitialized(EventArgs args)
    {
        base.OnSourceInitialized(args);
        handle = new WindowInteropHelper(this).Handle;
        HwndSource.FromHwnd(handle).AddHook(StripWindowMessage);
        int style = GetWindowLong(handle, -20);
        SetWindowLong(handle, -20, style | NoActivateStyle | 0x00000080);
        UpdateInputStyle(handle);
    }

    protected override void OnClosed(EventArgs args)
    {
        closed = true;
        enabled = false;
        hoverTimer.Stop();
        layoutTimer.Stop();
        dragTimer.Stop();
        StopTrackingOrder();
        RemoveDock();
        base.OnClosed(args);
    }

    private static Brush FrozenBrush(byte red, byte green, byte blue, byte alpha = 255)
    {
        var brush = new SolidColorBrush(Color.FromArgb(alpha, red, green, blue));
        brush.Freeze();
        return brush;
    }

    private static Effect IconShadow(Color color)
    {
        var shadow = new DropShadowEffect { Color = color, BlurRadius = 3, ShadowDepth = 0, Opacity = 0.85 };
        shadow.Freeze();
        return shadow;
    }

    private static readonly Geometry ChargingGlyph = Geometry.Parse("M 4,0 L 0,5 3,5 2,9 6,3 3,3 Z");
    internal sealed record Indicator(DeviceKind Kind, string? Value, string Description, bool Selected, bool LastReading,
        IndicatorColor Color, bool Charging, int Order, bool Low);
    private sealed record PreviewState(bool Light, bool Floating, bool HighContrast, bool ShowValues, IndicatorOptions Options);

    private delegate void WinEventCallback(IntPtr hook, uint eventType, IntPtr window, int objectId, int childId,
        uint eventThread, uint eventTime);

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr module, WinEventCallback callback,
        uint processId, uint threadId, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWinEvent(IntPtr hook);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr window);

    [DllImport("user32.dll")]
    private static extern IntPtr GetThreadDpiAwarenessContext();

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindowDpiAwarenessContext(IntPtr window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AreDpiAwarenessContextsEqual(IntPtr first, IntPtr second);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ScreenToClient(IntPtr window, ref ScreenPoint point);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr window);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int virtualKey);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClientToScreen(IntPtr window, ref ScreenPoint point);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr window, out TaskbarLayout.NativeRect rect);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr window, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong(IntPtr window, int index, int value);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
}
