using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Linq;
using System.Runtime.InteropServices;

namespace PrimeWatcher;

internal static class TrayIcon
{
    public static (string Key, BatteryReading? Reading, bool Offline) Appearance(DeviceState? state)
    {
        if (state is null)
            return ("idle", null, false);
        if (!state.Connected && !state.KeepLastChargeVisible)
            return ("offline", null, true);

        var readings = state.DisplayReadings;
        BatteryReading? reading = readings.FirstOrDefault(value => value.Label is "" or "Основной" && value.Percent.HasValue)
            ?? readings.Where(value => value.Percent.HasValue).OrderBy(value => value.Percent).FirstOrDefault()
            ?? readings.FirstOrDefault(value => value.Level.HasValue);
        string key = reading?.Text ?? "unknown";
        return (state.IsLastReading ? $"last:{key}" : key, reading, false);
    }

    public static Icon Create(BatteryReading? reading, bool offline, bool lastReading, IndicatorColor color)
    {
        using var bitmap = new Bitmap(32, 32);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        Color tile = Color.FromArgb(0x36, 0x18, 0x4A);
        var swatch = IndicatorSwatch.Resolve(color, light: false).Color;
        Color battery = offline || lastReading ? Color.FromArgb(0xB6, 0xAF, 0xC7)
            : color == IndicatorColor.Auto ? Color.FromArgb(0xD1, 0xBF, 0xFF)
            : Color.FromArgb(swatch.R, swatch.G, swatch.B);
        using var background = new SolidBrush(tile);
        using var foreground = new SolidBrush(battery);
        graphics.FillRoundedRectangle(background, new RectangleF(1, 1, 30, 30), new SizeF(7, 7));
        graphics.FillRoundedRectangle(foreground, new RectangleF(5, 7, 21, 18), new SizeF(3, 3));
        graphics.FillRectangle(foreground, 26, 13, 3, 6);
        if (reading is { IsTenPercentRange: true, Minimum: int minimum })
        {
            // A range will not fit in a tray icon. Fill only the confirmed portion.
            graphics.FillRectangle(background, 7, 9, 17, 14);
            graphics.FillRectangle(foreground, 8, 10, 15 * minimum / 100f, 12);
        }
        else if (reading?.Percent is int percent)
        {
            string compactPercent = percent.ToString();
            using var text = new SolidBrush(tile);
            using var font = new Font("Segoe UI", compactPercent.Length >= 3 ? 11 : 15, FontStyle.Bold, GraphicsUnit.Pixel);
            using var format = StringFormat.GenericTypographic;
            format.Alignment = StringAlignment.Center;
            format.LineAlignment = StringAlignment.Center;
            format.FormatFlags |= StringFormatFlags.NoWrap;
            graphics.DrawString(compactPercent, font, text, new RectangleF(4, 6, 23, 18), format);
        }
        else if (offline)
        {
            using var stroke = new Pen(tile, 2.6f);
            graphics.DrawLine(stroke, 11, 11, 21, 21);
            graphics.DrawLine(stroke, 21, 11, 11, 21);
        }
        else
        {
            using var bars = new SolidBrush(tile);
            int count = reading?.Level switch { BatteryLevel.Full => 3, BatteryLevel.Medium => 2, BatteryLevel.Low => 1, _ => 0 };
            for (int i = 0; i < count; i++)
                graphics.FillRectangle(bars, 8 + 5 * i, 11, 4, 10);
            if (count == 0)
                graphics.FillRectangle(bars, 12, 15, 7, 2);
        }

        IntPtr handle = bitmap.GetHicon();
        try
        {
            return (Icon)Icon.FromHandle(handle).Clone();
        }
        finally
        {
            DestroyIcon(handle);
        }
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr handle);
}
