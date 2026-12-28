using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;

namespace PrimeWatcher;

internal enum PanelTheme { Dark, Light, System }

internal partial class TrayPanel
{
    private bool lightPanel;
    private bool contrastPanel;
    private PanelTheme? appliedTheme;

    // Keep the taskbar preview on the taskbar's own palette, even when the app theme differs.
    internal void ApplyTheme(PanelTheme theme, bool force = false)
    {
        if (!force && appliedTheme == theme && contrastPanel == SystemParameters.HighContrast)
            return;
        bool light = theme == PanelTheme.Light;
        if (theme == PanelTheme.System)
        {
            try
            {
                light = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                    "AppsUseLightTheme", 0) is 1;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.IO.IOException or System.Security.SecurityException)
            {
                light = SystemColors.WindowColor.G > 127;
            }
        }
        appliedTheme = theme;
        SetPalette(light, SystemParameters.HighContrast);
    }

    internal void SetPalette(bool light, bool contrast)
    {
        lightPanel = light;
        contrastPanel = contrast;
        void Set(string key, int dark, int bright, Brush accessible)
        {
            int rgb = light ? bright : dark;
            var brush = contrast ? accessible : new SolidColorBrush(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
            if (!brush.IsFrozen && brush.CanFreeze)
                brush.Freeze();
            Resources[key] = brush;
            // Popups and generated tooltips can be outside the window's resource scope.
            if (Application.Current is { } app)
                app.Resources[key] = brush;
        }
        Set("Ink",         0xF5F3FC, 0x201E30, SystemColors.WindowTextBrush);
        Set("Muted",       0xBBB9CD, 0x59566D, SystemColors.WindowTextBrush);
        Set("Accent",      0xC6B4FF, 0x6034B7, SystemColors.WindowTextBrush);
        Set("OnAccent",    0x261B37, 0xFFFFFF, SystemColors.WindowBrush);
        Set("Charging",    0x82E4AA, 0x096535, SystemColors.WindowTextBrush);
        Set("Error",       0xFF9BAD, 0xA71936, SystemColors.WindowTextBrush);
        Set("Surface",     0x191923, 0xF3F3FA, SystemColors.WindowBrush);
        Set("PanelFill",   0x252632, 0xFFFFFF, SystemColors.WindowBrush);
        Set("PanelLine",   0x393A4A, 0xDADBE8, SystemColors.WindowTextBrush);
        Set("Field",       0x20212C, 0xE9EAF4, SystemColors.WindowBrush);
        Set("ButtonFill",  0x313242, 0xF1F1FA, SystemColors.WindowBrush);
        Set("ButtonLine",  0x53556A, 0xB4B4CC, SystemColors.WindowTextBrush);
        Set("Outline",     0x817E98, 0x807E95, SystemColors.WindowTextBrush);
        Set("ScrollThumb", 0x84809A, 0x807F96, SystemColors.WindowTextBrush);
        Set("Highlight",   0x413C53, 0xE4DEFA, SystemColors.WindowBrush);
        Set("Selected",    0x41345F, 0xE8DFFF, SystemColors.WindowBrush);
        Set("IconFill",    0x39324F, 0xF0EAFF, SystemColors.WindowBrush);
        Set("TrackFill",   0x48495B, 0xDFE1EF, SystemColors.WindowBrush);
        foreach (var picker in new[] { LowColor, MediumColor, HighColor, ChargingColor })
            picker.Tag = light;
        foreach (var chart in charts.Values)
            chart.InvalidateVisual();
    }

    private void ThemeChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!settingOptions && ThemePicker.SelectedIndex >= 0)
            SettingsChanged?.Invoke(settings => settings with { Theme = (PanelTheme)ThemePicker.SelectedIndex });
    }
}
