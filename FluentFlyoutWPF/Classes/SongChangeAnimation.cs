// Copyright (c) 2024-2026 The FluentFlyout Authors
// SPDX-License-Identifier: GPL-3.0-or-later

using FluentFlyout.Classes.Settings;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace FluentFlyoutWPF.Classes;

/// <summary>
/// The gentle fade-and-slide played on the song text when the track changes, shared by the
/// taskbar widget and the media flyout. The text dips to the start brightness setting instead
/// of vanishing, so the change reads as a soft refresh rather than a flash.
/// </summary>
internal static class SongChangeAnimation
{
    private const double SlideDip = 4;

    /// <param name="enabled">False when the caller's own animation switch is off.</param>
    public static void Play(UIElement target, bool enabled)
    {
        int ms = SettingsManager.Current.SongChangeAnimationMs;
        if (!enabled || ms <= 0)
            return;

        var duration = TimeSpan.FromMilliseconds(ms);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        double start = Math.Clamp(SettingsManager.Current.SongChangeAnimationStartOpacity, 0, 100) / 100.0;
        double from = Math.Min(target.Opacity, start); // never jump up mid-animation

        target.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(from, 1.0, duration) { EasingFunction = ease });

        var slide = new TranslateTransform(-SlideDip, 0);
        target.RenderTransform = slide;
        slide.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(-SlideDip, 0, duration) { EasingFunction = ease });
    }
}
