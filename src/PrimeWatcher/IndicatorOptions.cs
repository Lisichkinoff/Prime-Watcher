using System;
using System.Windows.Media;

namespace PrimeWatcher;

internal enum IndicatorColor { Auto, Red, Amber, Green, Blue, Lilac, Pink }

internal sealed record IndicatorOptions
{
    public int IconSize { get; init; } = 16;
    public int FontSize { get; init; } = 13;
    public int Spacing { get; init; } = 8;
    public int ValueTransparency { get; init; }
    public bool UseColors { get; init; } = true;
    public IndicatorColor Low { get; init; } = IndicatorColor.Red;
    public IndicatorColor Medium { get; init; } = IndicatorColor.Amber;
    public IndicatorColor High { get; init; } = IndicatorColor.Green;
    public IndicatorColor Charging { get; init; } = IndicatorColor.Blue;

    public IndicatorOptions Normalize() => this with
    {
        IconSize = Math.Clamp(IconSize, 12, 22),
        FontSize = Math.Clamp(FontSize, 10, 17),
        Spacing = Math.Clamp(Spacing, 4, 24),
        ValueTransparency = Math.Clamp(ValueTransparency, 0, 100),
        Low = Enum.IsDefined(Low) ? Low : IndicatorColor.Red,
        Medium = Enum.IsDefined(Medium) ? Medium : IndicatorColor.Amber,
        High = Enum.IsDefined(High) ? High : IndicatorColor.Green,
        Charging = Enum.IsDefined(Charging) ? Charging : IndicatorColor.Blue
    };

    public IndicatorColor ColorFor(BatteryReading? reading, bool isCharging, bool saved, int threshold)
    {
        if (saved)
            return IndicatorColor.Auto;
        if (!UseColors)
            return reading?.IsLow(threshold) == true ? IndicatorColor.Red : IndicatorColor.Auto;
        if (isCharging)
            return Charging;
        if (reading?.HasLevel != true)
            return IndicatorColor.Auto;
        if (reading.IsLow(threshold))
            return Low;
        return reading.Minimum <= 50 || reading.Level == BatteryLevel.Medium ? Medium : High;
    }

    public double ItemWidth(bool values, bool ranges)
    {
        // Reserve room for a lightning bolt even when it isn't currently visible.
        double label = values ? 6 + Math.Ceiling(FontSize * (ranges ? 3.6 : 2.5)) + 9 : 6;
        return IconSize + label + Spacing;
    }
}

internal sealed record IndicatorSwatch(IndicatorColor Id, string Name, SolidColorBrush Dark, SolidColorBrush Light)
{
    public static readonly IndicatorSwatch[] All =
    [
        new(IndicatorColor.Auto, "Авто", Brushes.White, Brushes.Black),
        new(IndicatorColor.Red, "Красный", Brush(0xFF747C), Brush(0xAB1B32)),
        new(IndicatorColor.Amber, "Янтарный", Brush(0xFFC665), Brush(0x8B5000)),
        new(IndicatorColor.Green, "Зелёный", Brush(0x82E4AA), Brush(0x0C6936)),
        new(IndicatorColor.Blue, "Голубой", Brush(0x80CFFF), Brush(0x005B9E)),
        new(IndicatorColor.Lilac, "Сиреневый", Brush(0xC4B4FF), Brush(0x603DA7)),
        new(IndicatorColor.Pink, "Розовый", Brush(0xFF9FCF), Brush(0x96225E))
    ];

    public static SolidColorBrush Resolve(IndicatorColor color, bool light) =>
        light ? All[(int)color].Light : All[(int)color].Dark;

    private static SolidColorBrush Brush(int rgb)
    {
        var brush = new SolidColorBrush(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
        brush.Freeze();
        return brush;
    }
}
