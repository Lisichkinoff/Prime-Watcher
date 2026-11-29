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

internal sealed class TaskbarIndicators : Window
{
    private const double ValueItemWidth = 66;
    private const double IconItemWidth = 30;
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
    private static readonly Brush LightLowCharge = FrozenBrush(0xA7, 0x19, 0x2B);
    private static readonly Brush DarkLowCharge = FrozenBrush(0xFF, 0x68, 0x6D);
    // A layered HWND needs nonzero alpha to receive input in the spaces between glyphs.
    private static readonly Brush DragSurface = FrozenBrush(0, 0, 0, alpha: 1);
    private static readonly Effect DarkOutline = IconShadow(Colors.Black);
    private static readonly Effect LightOutline = IconShadow(Colors.White);

    private readonly StackPanel row = new() { Orientation = Orientation.Horizontal, IsHitTestVisible = false };
    private readonly DispatcherTimer layoutTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer orderTimer = new(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(16) };
    private readonly DispatcherTimer dragTimer = new(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(16) };
    private readonly WinEventCallback orderChanged;
    private IntPtr handle;
    private HwndSource? dock;
    private IntPtr dockParent;
    private IntPtr dockRetryParent;
    private long nextDockAttempt;
    private IntPtr taskbar;
    private IntPtr reorderHook;
    private IntPtr foregroundHook;
    private Indicator[] indicators = [];
    private Indicator[] shown = [];
    private TaskbarLayout? placed;
    private IndicatorPosition? floatingPosition;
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
    private bool dragging;
    private double itemWidth = ValueItemWidth;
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
        row.MouseLeftButtonDown += BeginDrag;
        row.MouseLeftButtonUp += (_, args) =>
        {
            if (!MoveMode)
                return;
            TrackDrag(released: true, MouseMessagePosition());
            args.Handled = true;
        };
        layoutTimer.Tick += (_, _) => _ = RefreshAsync();
        orderChanged = (_, _, _, _, _, _, _) => KeepAboveShell();
        orderTimer.Tick += (_, _) => KeepAboveShell();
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
        if (closed || !IsWindowVisible(ActiveHandle))
            return false;
        SetMoveMode(true);
        return true;
    }

    public void CancelMove()
    {
        if (!MoveMode)
            return;
        bool restore = dragging;
        SetMoveMode(false);
        if (restore)
            _ = RefreshAsync();
    }

    private IntPtr ActiveHandle => dock is { IsDisposed: false } ? dock.Handle : handle;

    private void SetMoveMode(bool active)
    {
        if (MoveMode == active)
            return;
        MoveMode = active;
        row.Background = active ? DragSurface : null;
        row.IsHitTestVisible = active;
        row.Cursor = active ? Cursors.SizeAll : null;
        UpdateInputStyle(ActiveHandle);
        if (!active)
        {
            pressPoint = null;
            dragging = false;
            dragTimer.Stop();
        }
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
        enabled = settings.ShowTaskbarIndicators;
        showOverFullscreen = settings.TaskbarShowOverFullscreen;
        floatingPosition = settings.TaskbarPosition;
        itemWidth = settings.TaskbarShowValues ? ValueItemWidth : IconItemWidth;
        indicators = settings.GetTaskbarDevices(devices)
            .Select(device =>
            {
                var appearance = TrayIcon.Appearance(device);
                bool selected = string.Equals(device.Device.Id, settings.PinnedDevice, StringComparison.OrdinalIgnoreCase);
                string? value = !settings.TaskbarShowValues ? null : appearance.Percent is int percent ? $"{percent}%"
                    : appearance.Level is BatteryLevel level ? LevelSymbol(level) : "—";
                bool low = TrayIcon.IsLowCharge(appearance.Percent, appearance.Level, settings.LowChargeFor(device.Device));
                return new Indicator(device.Device.Kind, value,
                    $"{settings.DeviceName(device.Device)} · {device.Charge} · {device.Detail}",
                    selected, device.IsLastReading, low, device.IsCharging);
            }).ToArray();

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
        if (closed || !enabled || indicators.Length == 0 || dragging)
            return;
        try
        {
            if (floatingPosition is { } position)
            {
                PlaceFloating(position);
                return;
            }
            if (placed is { } layout)
            {
                if (layout.Taskbar == TaskbarLayout.FindTaskbar())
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
                var result = await Task.Run(TaskbarLayout.Read);
                ApplyLayout(result.Layout, result.Unavailable);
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

    private void ApplyLayout(TaskbarLayout? layout, bool unavailable)
    {
        if (closed || !enabled || indicators.Length == 0 || floatingPosition is not null || dragging)
            return;
        if (placed is not null && StartOrSearchWindow() != IntPtr.Zero)
            return;
        if (layout is not null)
        {
            unavailableReads = 0;
            Place(layout);
        }
        else if (!unavailable || ++unavailableReads >= 3)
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
            ClearPlacement();
            return;
        }

        int width = PixelWidth(layout.Scale);
        int height = PixelHeight(layout.Scale);
        int x = layout.Right - width;
        int y = layout.Top + (layout.Height - height) / 2;
        placed = layout;
        if (TryDock(layout.Taskbar, x, y, width, height))
        {
            if (orderTimer.IsEnabled)
                StopTrackingOrder();
            return;
        }
        ShowAt(x, y, width, height, layout.Taskbar);
    }

    private bool TryDock(IntPtr parent, int x, int y, int width, int height)
    {
        if (dock is not { IsDisposed: false } || dockParent != parent)
        {
            RemoveDock();
            if ((dockRetryParent == parent && Environment.TickCount64 < nextDockAttempt) || !AreDpiAwarenessContextsEqual(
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
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
            {
                dockRetryParent = parent;
                nextDockAttempt = Environment.TickCount64 + 5_000;
                RemoveDock();
                AppLog.Write("Размещение индикаторов на панели задач", ex);
                return false;
            }
        }

        var local = new ScreenPoint(x, y);
        if (!GetWindowRect(dock.Handle, out var current) || current.Left != x || current.Top != y
            || current.Width != width || current.Height != height || !IsWindowVisible(dock.Handle))
        {
            if (!ScreenToClient(parent, ref local)
                || !SetWindowPos(dock.Handle, IntPtr.Zero, local.X, local.Y, width, height, NoActivate | ShowWindowFlag))
            {
                RemoveDock();
                return false;
            }
        }
        return true;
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

    private void PlaceFloating(IndicatorPosition position, Forms.Screen? screen = null)
    {
        screen ??= Forms.Screen.FromPoint(new ScreenPoint(position.X, position.Y));
        if (!dragging && HideForFullscreen(screen))
            return;

        placed = null;
        unavailableReads = 0;
        RemoveDock();
        var bounds = screen.Bounds;
        int x = Math.Clamp(position.X, bounds.Left, bounds.Right - 1);
        int y = Math.Clamp(position.Y, bounds.Top, bounds.Bottom - 1);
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
        x = Math.Clamp(x, bounds.Left, Math.Max(bounds.Left, bounds.Right - width));
        y = Math.Clamp(y, bounds.Top, Math.Max(bounds.Top, bounds.Bottom - height));
        ShowAt(x, y, width, height, TaskbarLayout.FindTaskbar());
    }

    private int PixelWidth(double scale) => (int)Math.Ceiling(itemWidth * shown.Length * scale);
    private static int PixelHeight(double scale) => (int)Math.Ceiling(RowHeight * scale);

    private bool RenderRow(int capacity, bool light, bool floating)
    {
        Indicator[] visible = indicators.OrderByDescending(item => item.Selected).ThenBy(item => item.Kind)
            .ThenBy(item => item.LastReading).Take(capacity).OrderBy(item => item.Kind).ToArray();
        if (visible.Length == 0)
            return false;

        bool contrastChanged = highContrast != SystemParameters.HighContrast;
        highContrast = SystemParameters.HighContrast;
        if (renderedLight != light || renderedFloating != floating || contrastChanged || !shown.SequenceEqual(visible))
        {
            renderedLight = light;
            renderedFloating = floating;
            var foreground = highContrast ? SystemColors.WindowTextBrush : light ? Brushes.Black : Brushes.White;
            bool lightSurface = highContrast ? SystemColors.WindowColor.G > 127 : light;
            var lowCharge = lightSurface ? LightLowCharge : DarkLowCharge;
            row.Effect = floating ? lightSurface ? LightOutline : DarkOutline : null;
            row.Children.Clear();
            foreach (var indicator in visible)
                row.Children.Add(CreateItem(indicator, indicator.Low ? lowCharge : foreground, itemWidth));
            shown = visible;
        }
        return true;
    }

    private void ShowAt(int x, int y, int width, int height, IntPtr shellTaskbar)
    {
        new WindowInteropHelper(this).EnsureHandle();
        if (!IsVisible)
        {
            SetWindowPos(handle, TopmostWindow, x, y, width, height, NoActivate);
            Show();
            UpdateInputStyle(handle);
        }
        if (!GetWindowRect(handle, out var current) || current.Left != x || current.Top != y
            || current.Width != width || current.Height != height)
            SetWindowPos(handle, IntPtr.Zero, x, y, width, height, NoActivate | NoZOrder);
        TrackWindowOrder(shellTaskbar);
    }

    private void BeginDrag(object sender, MouseButtonEventArgs args)
    {
        if (!MoveMode || !GetWindowRect(ActiveHandle, out var bounds))
            return;
        var cursor = MouseMessagePosition();
        pressPoint = cursor;
        dragOffset = new ScreenPoint(cursor.X - bounds.Left, cursor.Y - bounds.Top);
        dragTimer.Start();
        args.Handled = true;
    }

    private void TrackDrag(bool released, ScreenPoint? releasePoint = null)
    {
        if (pressPoint is not { } pressed)
            return;
        var cursor = releasePoint ?? Forms.Cursor.Position;
        var dragSize = Forms.SystemInformation.DragSize;
        if (dragging || Math.Abs(cursor.X - pressed.X) >= dragSize.Width / 2
            || Math.Abs(cursor.Y - pressed.Y) >= dragSize.Height / 2)
        {
            dragging = true;
            PlaceFloating(new IndicatorPosition(cursor.X - dragOffset.X, cursor.Y - dragOffset.Y), Forms.Screen.FromPoint(cursor));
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
                PositionChanged?.Invoke(new IndicatorPosition(bounds.Left, bounds.Top));
            else
                _ = RefreshAsync();
        }
    }

    private static ScreenPoint MouseMessagePosition()
    {
        uint position = GetMessagePos();
        return new ScreenPoint(unchecked((short)position), unchecked((short)(position >> 16)));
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
        KeepAboveShell();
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

    private void KeepAboveShell()
    {
        // Explorer raises its own topmost window on interaction. Layout queries run separately
        // so an accessibility query cannot delay restoring the indicator's window order.
        if (closed || !IsVisible)
            return;
        if (TaskbarLayout.IsAbove(taskbar, handle) || TaskbarLayout.IsAbove(StartOrSearchWindow(), handle))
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

    private static FrameworkElement CreateItem(Indicator indicator, Brush foreground, double width)
    {
        var item = new StackPanel
        {
            Width = width,
            Height = RowHeight,
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Background = Brushes.Transparent,
            ToolTip = indicator.Description
        };
        AutomationProperties.SetName(item, indicator.Description);
        var glyph = new Grid
        {
            Width = 16,
            Height = 16,
            Margin = indicator.Value is null ? new Thickness(7, 0, 7, 0) : new Thickness(4, 0, 5, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        glyph.Children.Add(new Path
        {
            Data = DeviceGlyph(indicator.Kind),
            Stretch = Stretch.Uniform,
            Stroke = foreground,
            StrokeThickness = 1.25,
            StrokeLineJoin = PenLineJoin.Round,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round
        });
        if (indicator.Charging)
        {
            glyph.Children.Add(new Path
            {
                Data = ChargingGlyph,
                Fill = foreground,
                Stretch = Stretch.Uniform,
                Width = 6,
                Height = 9,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, -4, -3)
            });
        }
        item.Children.Add(glyph);
        if (indicator.Value is not null)
        {
            item.Children.Add(new TextBlock
            {
                Text = indicator.Value,
                Foreground = foreground,
                FontSize = 13,
                FontFamily = new FontFamily("Segoe UI"),
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                Opacity = indicator.LastReading ? 0.72 : 1
            });
        }
        return item;
    }

    internal static Geometry DeviceGlyph(DeviceKind kind) => Glyphs[kind];

    protected override void OnSourceInitialized(EventArgs args)
    {
        base.OnSourceInitialized(args);
        handle = new WindowInteropHelper(this).Handle;
        int style = GetWindowLong(handle, -20);
        SetWindowLong(handle, -20, style | NoActivateStyle | 0x00000080);
        UpdateInputStyle(handle);
    }

    protected override void OnClosed(EventArgs args)
    {
        closed = true;
        enabled = false;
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
    private sealed record Indicator(DeviceKind Kind, string? Value, string Description, bool Selected, bool LastReading,
        bool Low, bool Charging);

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

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ScreenToClient(IntPtr window, ref ScreenPoint point);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr window);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int virtualKey);

    [DllImport("user32.dll")]
    private static extern uint GetMessagePos();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr window, out TaskbarLayout.NativeRect rect);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr window, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong(IntPtr window, int index, int value);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
}
