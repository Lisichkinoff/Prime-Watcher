using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace PrimeWatcher;

internal sealed class BatteryChart : FrameworkElement
{
    private readonly IReadOnlyList<BatteryTimelinePoint> points;
    private readonly DateTimeOffset from, to;
    private readonly bool percentages;
    private TimeSpan? forecast;
    private DateTimeOffset viewStart, viewEnd;
    internal event Action<string?>? HoverChanged;

    public BatteryChart(IReadOnlyList<BatteryTimelinePoint> points, DateTimeOffset from, DateTimeOffset to,
        bool percentages, TimeSpan? forecast = null)
    {
        this.points = points;
        this.from = viewStart = from;
        this.to = viewEnd = to;
        this.percentages = percentages;
        this.forecast = forecast;
    }

    internal (DateTimeOffset Start, DateTimeOffset End) View => (viewStart, viewEnd);

    internal void UpdateForecast(TimeSpan? value)
    {
        if (forecast == value)
            return;
        forecast = value;
        InvalidateVisual();
    }

    internal void RestoreZoom(BatteryChart previous)
    {
        if (previous.viewStart == previous.from && previous.viewEnd == previous.to)
            return;
        var span = previous.viewEnd - previous.viewStart;
        viewStart = previous.viewStart < from ? from : previous.viewStart;
        if (viewStart + span > to)
            viewStart = to - span;
        viewEnd = viewStart + span;
    }

    private double LeftMargin => percentages ? 38 : 54;
    private TimeSpan Future => forecast is { } time && viewEnd == to
        ? TimeSpan.FromTicks(Math.Min(time.Ticks, (viewEnd - viewStart).Ticks / 3)) : TimeSpan.Zero;

    private double Fraction(double x) => Math.Clamp((x - LeftMargin) / Math.Max(1, ActualWidth - LeftMargin - 8), 0, 1);

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
            return;
        e.Handled = true;
        Zoom(Fraction(e.GetPosition(this).X), e.Delta > 0);
    }

    internal void Zoom(double fraction, bool closer)
    {
        var span = viewEnd - viewStart;
        var next = TimeSpan.FromTicks(Math.Clamp(closer ? span.Ticks / 2 : span.Ticks * 2,
            Math.Min(TimeSpan.FromMinutes(30).Ticks, (to - from).Ticks), (to - from).Ticks));
        double anchor = Math.Min(1, fraction * (span + Future) / span);
        viewStart += (span - next) * anchor;
        if (viewStart < from)
            viewStart = from;
        if (viewStart + next > to)
            viewStart = to - next;
        viewEnd = viewStart + next;
        HoverChanged?.Invoke(null);
        InvalidateVisual();
    }

    internal void ResetZoom()
    {
        viewStart = from;
        viewEnd = to;
        HoverChanged?.Invoke(null);
        InvalidateVisual();
    }

    internal void GoToLatest()
    {
        var point = points.LastOrDefault(p => Value(p, percentages).HasValue);
        if (point is null)
            return;
        var span = viewEnd - viewStart;
        if (span == to - from && span > TimeSpan.FromHours(2))
            span = TimeSpan.FromHours(2);
        viewEnd = point.At + span * 0.05;
        if (viewEnd > to)
            viewEnd = to;
        if (viewEnd - span < from)
            viewEnd = from + span;
        viewStart = viewEnd - span;
        HoverChanged?.Invoke(null);
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (e.ClickCount == 2)
            ResetZoom();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var time = viewStart + (viewEnd + Future - viewStart) * Fraction(e.GetPosition(this).X);
        HoverChanged?.Invoke(Describe(time));
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        HoverChanged?.Invoke(null);
    }

    internal string Describe(DateTimeOffset time)
    {
        if (time > to && forecast is { } duration && points[^1].Percent is int level)
            return $"{time.ToLocalTime():dd.MM HH:mm} · Прогноз ≈ {Math.Max(0, level * (1 - (time - to) / duration)):0}%";
        int lo = 0, hi = points.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (points[mid].At < time)
                lo = mid + 1;
            else
                hi = mid;
        }
        if (lo > 0 && (lo == points.Count || time - points[lo - 1].At < points[lo].At - time))
            lo--;
        if (lo == points.Count || points[lo].At < viewStart || points[lo].At > viewEnd
            || !Value(points[lo], percentages).HasValue
            || (points[lo].At - time).Duration() > BatteryTimeline.MaxGap)
            return $"{time.ToLocalTime():dd.MM HH:mm} · Нет замера";
        var point = points[lo];
        var reading = new BatteryReading("", point.Percent, point.Level, IsTenPercentRange: point.IsTenPercentRange);
        return $"{point.At.ToLocalTime():dd.MM HH:mm} · {reading.Text}" + (point.Charging ? " · Зарядка" : "");
    }

    internal static int? Value(BatteryTimelinePoint point, bool percentages) =>
        percentages ? point.Percent : (int?)point.Level;

    internal static IEnumerable<(BatteryTimelinePoint Start, BatteryTimelinePoint End)> Segments(
        IReadOnlyList<BatteryTimelinePoint> points, bool percentages, bool gapsMarked = false)
    {
        BatteryTimelinePoint? previous = null;
        foreach (var point in points)
        {
            if (!Value(point, percentages).HasValue)
            {
                previous = null;
                continue;
            }
            if (previous is not null && (gapsMarked || point.At - previous.At <= BatteryTimeline.MaxGap))
                yield return (previous, point);
            previous = point;
        }
    }

    // Keep endpoints and extrema in time order within each physical pixel. Mark gaps
    // before thinning, since neighbouring screen pixels can be hours apart.
    internal List<BatteryTimelinePoint> PlotPoints(double columns)
    {
        var result = new List<BatteryTimelinePoint>();
        double scale = columns / (viewEnd + Future - viewStart).Ticks;
        int Column(int index) => (int)((points[index].At - viewStart).Ticks * scale);
        for (int i = 0; i < points.Count; )
        {
            var first = points[i];
            if (first.At > viewEnd)
                break;
            if (first.At < viewStart || !Value(first, percentages).HasValue)
            {
                if (first.At >= viewStart && result.Count > 0 && result[^1].HasLevel)
                    result.Add(new(first.At));
                i++;
                continue;
            }
            if (result.Count > 0 && result[^1].HasLevel && first.At - result[^1].At > BatteryTimeline.MaxGap)
                result.Add(new(first.At));
            int begin = i, min = i, max = i, column = Column(i);
            i++;
            while (i < points.Count && points[i].At <= viewEnd && Column(i) == column
                && points[i].At - points[i - 1].At <= BatteryTimeline.MaxGap
                && points[i].Charging == first.Charging && points[i].IsTenPercentRange == first.IsTenPercentRange
                && Value(points[i], percentages) is int value)
            {
                if (value < Value(points[min], percentages)) min = i;
                if (value > Value(points[max], percentages)) max = i;
                i++;
            }
            result.Add(first);
            if (min > max) (min, max) = (max, min);
            if (min > begin && min < i - 1) result.Add(points[min]);
            if (max > min && max < i - 1) result.Add(points[max]);
            if (i - 1 > begin) result.Add(points[i - 1]);
        }
        return result;
    }

    protected override void OnRender(DrawingContext drawing)
    {
        base.OnRender(drawing);
        double left = LeftMargin;
        double width = ActualWidth - left - 8;
        double height = ActualHeight - 32;
        if (width <= 0 || height <= 0)
            return;

        bool highContrast = SystemParameters.HighContrast;
        drawing.DrawRectangle(highContrast ? SystemColors.WindowBrush : Brushes.Transparent, null, new Rect(RenderSize));
        Brush labels = TryFindResource("Muted") as Brush ?? SystemColors.WindowTextBrush;
        Brush grid = TryFindResource("PanelLine") as Brush ?? SystemColors.GrayTextBrush;
        Brush charge = TryFindResource("Charging") as Brush ?? SystemColors.HighlightBrush;
        Brush line = TryFindResource("Accent") as Brush ?? SystemColors.WindowTextBrush;
        var gridPen = new Pen(grid, 1);
        var chargePen = new Pen(charge, 2);
        var linePen = new Pen(line, 2);
        double pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        int maximum = percentages ? 100 : 3;
        string[] levels = ["Пусто", "Низкий", "Средний", "Полный"];
        double Y(int value) => 8 + height * (1 - (double)value / maximum);
        var endTime = viewEnd + Future;
        double X(DateTimeOffset at) => left + width * ((at - viewStart) / (endTime - viewStart));
        FormattedText Text(string text) => new(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            new Typeface("Segoe UI"), 11, labels, pixelsPerDip);

        for (int value = 0; value <= maximum; value += percentages ? 25 : 1)
        {
            double y = Y(value);
            var label = Text(percentages ? $"{value}%" : levels[value]);
            drawing.DrawText(label, new Point(left - label.Width - 6, y - label.Height / 2));
            drawing.DrawLine(gridPen, new Point(left, y), new Point(left + width, y));
        }

        string format = viewEnd - viewStart > TimeSpan.FromDays(1) ? "dd.MM" : "dd.MM HH:mm";
        var startLabel = Text(viewStart.ToLocalTime().ToString(format));
        var endLabel = Text(endTime.ToLocalTime().ToString(format));
        var middleLabel = Text((viewStart + (endTime - viewStart) / 2).ToLocalTime().ToString(format));
        double bottom = Y(0) + 7;
        drawing.DrawText(startLabel, new Point(left, bottom));
        drawing.DrawText(endLabel, new Point(left + width - endLabel.Width, bottom));
        if (width > startLabel.Width + endLabel.Width + middleLabel.Width + 24)
            drawing.DrawText(middleLabel, new Point(left + (width - middleLabel.Width) / 2, bottom));

        Point Position(BatteryTimelinePoint point) => new(X(point.At), Y(Value(point, percentages)!.Value));
        if (Future > TimeSpan.Zero && forecast is { } duration && points[^1].Percent is int current)
        {
            var dashed = new Pen(line, 1.5) { DashStyle = DashStyles.Dash };
            drawing.DrawLine(gridPen, new Point(X(to), Y(0)), new Point(X(to), Y(100)));
            drawing.DrawLine(dashed, Position(points[^1]), new Point(X(endTime),
                Y((int)Math.Round(current * (1 - Future / duration)))));
        }
        var visible = PlotPoints(width * pixelsPerDip);
        var connected = new HashSet<BatteryTimelinePoint>();
        foreach (var (start, end) in Segments(visible, percentages, gapsMarked: true))
        {
            if (start.Charging && end.Charging)
            {
                drawing.PushOpacity(0.13);
                drawing.DrawRectangle(charge, null, new Rect(new Point(X(start.At), Y(maximum)), new Point(X(end.At), Y(0))));
                drawing.Pop();
            }
            if (percentages && start.IsTenPercentRange && start.Percent is int midpoint)
            {
                var band = new Rect(new Point(X(start.At), Y(midpoint + 4)), new Point(X(end.At), Y(midpoint - 5)));
                drawing.PushOpacity(0.55);
                drawing.DrawRectangle(start.Charging ? charge : line, null, band);
                drawing.Pop();
            }
            else if (!end.IsTenPercentRange)
                drawing.DrawLine(start.Charging && end.Charging ? chargePen : linePen, Position(start), Position(end));
            else
                continue;
            connected.Add(start);
            if (start.IsTenPercentRange == end.IsTenPercentRange)
                connected.Add(end);
        }
        foreach (var point in visible.Where(point => Value(point, percentages).HasValue))
        {
            if (percentages && point.IsTenPercentRange && point.Percent is int midpoint)
                drawing.DrawLine(point.Charging ? chargePen : linePen, new Point(X(point.At), Y(midpoint - 5)),
                    new Point(X(point.At), Y(midpoint + 4)));
            else if (point.Charging || !connected.Contains(point))
                drawing.DrawEllipse(point.Charging ? charge : line, null, Position(point), 2.5, 2.5);
        }
    }
}
