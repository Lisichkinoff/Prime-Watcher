using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Media;

namespace PrimeWatcher;

internal sealed class BatteryChart(IReadOnlyList<BatteryTimelinePoint> points, DateTimeOffset from,
    DateTimeOffset to, bool percentages) : FrameworkElement
{
    internal static int? Value(BatteryTimelinePoint point, bool percentages) =>
        percentages ? point.Percent : (int?)point.Level;

    internal static IEnumerable<(BatteryTimelinePoint Start, BatteryTimelinePoint End)> Segments(
        IReadOnlyList<BatteryTimelinePoint> points, bool percentages)
    {
        BatteryTimelinePoint? previous = null;
        foreach (var point in points)
        {
            if (!Value(point, percentages).HasValue)
            {
                previous = null;
                continue;
            }
            if (previous is not null && point.At - previous.At <= BatteryTimeline.MaxGap)
                yield return (previous, point);
            previous = point;
        }
    }

    protected override void OnRender(DrawingContext drawing)
    {
        base.OnRender(drawing);
        double left = percentages ? 38 : 54;
        double width = ActualWidth - left - 8;
        double height = ActualHeight - 32;
        if (width <= 0 || height <= 0)
            return;

        bool highContrast = SystemParameters.HighContrast;
        if (highContrast)
            drawing.DrawRectangle(SystemColors.WindowBrush, null, new Rect(RenderSize));
        Brush labels = highContrast ? SystemColors.WindowTextBrush : new SolidColorBrush(Color.FromRgb(0xB4, 0xB1, 0xC6));
        Brush grid = highContrast ? SystemColors.GrayTextBrush : new SolidColorBrush(Color.FromRgb(0x45, 0x46, 0x58));
        Brush charge = highContrast ? SystemColors.HighlightBrush : new SolidColorBrush(Color.FromRgb(0x82, 0xE4, 0xAA));
        Brush line = highContrast ? SystemColors.WindowTextBrush : new SolidColorBrush(Color.FromRgb(0xC4, 0xB4, 0xFF));
        var gridPen = new Pen(grid, 1);
        var chargePen = new Pen(charge, 2);
        var linePen = new Pen(line, 2);
        double pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        int maximum = percentages ? 100 : 3;
        string[] levels = ["Пусто", "Низкий", "Средний", "Полный"];
        double Y(int value) => 8 + height * (1 - (double)value / maximum);
        double X(DateTimeOffset at) => left + width * ((at - from) / (to - from));
        FormattedText Text(string text) => new(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            new Typeface("Segoe UI"), 11, labels, pixelsPerDip);

        for (int value = 0; value <= maximum; value += percentages ? 25 : 1)
        {
            double y = Y(value);
            var label = Text(percentages ? $"{value}%" : levels[value]);
            drawing.DrawText(label, new Point(left - label.Width - 6, y - label.Height / 2));
            drawing.DrawLine(gridPen, new Point(left, y), new Point(left + width, y));
        }

        string format = to - from > TimeSpan.FromDays(1) ? "dd.MM" : "dd.MM HH:mm";
        var startLabel = Text(from.ToLocalTime().ToString(format));
        var endLabel = Text(to.ToLocalTime().ToString(format));
        var middleLabel = Text((from + (to - from) / 2).ToLocalTime().ToString(format));
        double bottom = Y(0) + 7;
        drawing.DrawText(startLabel, new Point(left, bottom));
        drawing.DrawText(endLabel, new Point(left + width - endLabel.Width, bottom));
        if (width > startLabel.Width + endLabel.Width + middleLabel.Width + 24)
            drawing.DrawText(middleLabel, new Point(left + (width - middleLabel.Width) / 2, bottom));

        Point Position(BatteryTimelinePoint point) => new(X(point.At), Y(Value(point, percentages)!.Value));
        var connected = new HashSet<BatteryTimelinePoint>();
        foreach (var (start, end) in Segments(points, percentages))
        {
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
        foreach (var point in points.Where(point => Value(point, percentages).HasValue))
        {
            if (percentages && point.IsTenPercentRange && point.Percent is int midpoint)
                drawing.DrawLine(point.Charging ? chargePen : linePen, new Point(X(point.At), Y(midpoint - 5)),
                    new Point(X(point.At), Y(midpoint + 4)));
            else if (point.Charging || !connected.Contains(point))
                drawing.DrawEllipse(point.Charging ? charge : line, null, Position(point), 2.5, 2.5);
        }
    }
}
