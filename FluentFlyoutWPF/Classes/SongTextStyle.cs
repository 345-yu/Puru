// Copyright (c) 2024-2026 The FluentFlyout Authors
// SPDX-License-Identifier: GPL-3.0-or-later

using FluentFlyout.Classes.Settings;
using System.Runtime.CompilerServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FluentFlyoutWPF.Classes;

/// <summary>
/// Fork: the color of the song text (title, artist) on the taskbar widget and the media
/// flyout. Mode 0 keeps the theme color, 1 takes the cover's most vivid color and adjusts its
/// brightness so it stays readable against the theme, 2 uses the user's own color as given.
/// </summary>
internal static class SongTextStyle
{
    private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

    public const int ModeTheme = 0;
    public const int ModeCover = 1;
    public const int ModeCustom = 2;

    // text luminance limits (linear): dark text stays at or below the first, light text at or above the second
    private const double DarkTextMaxLuminance = 0.12;
    private const double LightTextMinLuminance = 0.55;

    private sealed class CoverColor(Color? color) { public readonly Color? Color = color; }
    private static readonly ConditionalWeakTable<BitmapSource, CoverColor> _coverColors = new();

    /// <summary>
    /// The brush for the song text, or null to keep <paramref name="themeText"/>.
    /// </summary>
    public static SolidColorBrush? GetBrush(BitmapSource? cover, Color themeText)
    {
        Color? color = SettingsManager.Current.SongTextColorMode switch
        {
            ModeCover when cover != null => GetCoverColor(cover) is Color c ? Readable(c, themeText) : null,
            ModeCustom => TryParseColor(SettingsManager.Current.SongTextCustomColor),
            _ => null,
        };
        if (color == null)
            return null;

        var brush = new SolidColorBrush(color.Value);
        brush.Freeze();
        return brush;
    }

    public static Color? TryParseColor(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        try
        {
            return ColorConverter.ConvertFromString(text.Trim()) is Color c ? Color.FromRgb(c.R, c.G, c.B) : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>The cover's most vivid color (null for grey or unreadable covers), cached per bitmap.</summary>
    private static Color? GetCoverColor(BitmapSource cover)
    {
        if (_coverColors.TryGetValue(cover, out var cached))
            return cached.Color;

        Color? color = null;
        try
        {
            color = FindVividColor(cover);
            Logger.Info("Song text color from the cover: {Color}", color?.ToString() ?? "none (grey cover, theme color kept)");
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "Could not read the cover for the song text color"); // the theme color stays
        }
        _coverColors.AddOrUpdate(cover, new CoverColor(color));
        return color;
    }

    // Histogram peak weighted by chroma, skipping near-greys and near-black/white pixels
    // (the same idea as BitmapHelper.GetDominantColors, without its accent-color setting gate).
    private static Color? FindVividColor(BitmapSource cover)
    {
        var bitmap = new FormatConvertedBitmap(cover, PixelFormats.Bgra32, null, 0);
        int width = bitmap.PixelWidth, height = bitmap.PixelHeight, stride = width * 4;
        if (width == 0 || height == 0)
            return null;

        byte[] pixels = new byte[height * stride];
        bitmap.CopyPixels(pixels, stride, 0);

        const int quantBits = 4, bins = 1 << quantBits;
        var histogram = new double[bins * bins * bins];
        int step = Math.Max(1, width * height / 20000) * 4; // about 20k samples

        for (int i = 0; i + 3 < pixels.Length; i += step)
        {
            if (pixels[i + 3] < 128) continue;
            byte b = pixels[i], g = pixels[i + 1], r = pixels[i + 2];
            float max = Math.Max(r, Math.Max(g, b)) / 255f;
            float min = Math.Min(r, Math.Min(g, b)) / 255f;
            float chroma = max - min, lightness = (max + min) / 2f;
            if (chroma < 0.15f || lightness < 0.15f || lightness > 0.85f) continue;

            int index = ((r >> (8 - quantBits)) * bins + (g >> (8 - quantBits))) * bins + (b >> (8 - quantBits));
            histogram[index] += chroma * chroma;
        }

        int peak = 0;
        for (int i = 1; i < histogram.Length; i++)
            if (histogram[i] > histogram[peak]) peak = i;
        if (histogram[peak] <= 0)
            return null;

        const int half = 1 << (8 - quantBits - 1);
        return Color.FromRgb(
            (byte)(((peak / (bins * bins)) << (8 - quantBits)) + half),
            (byte)((((peak / bins) % bins) << (8 - quantBits)) + half),
            (byte)(((peak % bins) << (8 - quantBits)) + half));
    }

    /// <summary>
    /// Keeps the hue but moves the brightness to the theme's side: darker than
    /// <see cref="DarkTextMaxLuminance"/> under dark theme text, brighter than
    /// <see cref="LightTextMinLuminance"/> under light theme text.
    /// </summary>
    private static Color Readable(Color color, Color themeText)
    {
        double r = ToLinear(color.R), g = ToLinear(color.G), b = ToLinear(color.B);
        double luminance = Luminance(r, g, b);
        bool themeTextIsDark = Luminance(ToLinear(themeText.R), ToLinear(themeText.G), ToLinear(themeText.B)) < 0.5;

        if (themeTextIsDark)
        {
            if (luminance > DarkTextMaxLuminance)
            {
                double scale = DarkTextMaxLuminance / luminance;
                r *= scale; g *= scale; b *= scale;
            }
        }
        else if (luminance < LightTextMinLuminance)
        {
            double scale = LightTextMinLuminance / Math.Max(luminance, 0.0001);
            r = Math.Min(1, r * scale); g = Math.Min(1, g * scale); b = Math.Min(1, b * scale);

            // channels that hit 1 can't carry more light: blend toward white for the rest
            luminance = Luminance(r, g, b);
            if (luminance < LightTextMinLuminance)
            {
                double t = (LightTextMinLuminance - luminance) / (1 - luminance);
                r += (1 - r) * t; g += (1 - g) * t; b += (1 - b) * t;
            }
        }

        return Color.FromRgb(ToGamma(r), ToGamma(g), ToGamma(b));
    }

    private static double Luminance(double r, double g, double b) => 0.2126 * r + 0.7152 * g + 0.0722 * b;

    private static double ToLinear(byte c)
    {
        double v = c / 255.0;
        return v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
    }

    private static byte ToGamma(double v)
    {
        v = Math.Clamp(v, 0, 1);
        double c = v <= 0.0031308 ? v * 12.92 : 1.055 * Math.Pow(v, 1 / 2.4) - 0.055;
        return (byte)Math.Round(c * 255);
    }
}
