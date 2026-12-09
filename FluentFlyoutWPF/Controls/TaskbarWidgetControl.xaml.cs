// Copyright (c) 2024-2026 The FluentFlyout Authors
// SPDX-License-Identifier: GPL-3.0-or-later

using FluentFlyout.Classes.Settings;
using FluentFlyout.Classes.Utils;
using FluentFlyoutWPF;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Windows.Media.Control;
using Wpf.Ui.Controls;

namespace FluentFlyout.Controls;

/// <summary>
/// Interaction logic for TaskbarWidgetControl.xaml
/// </summary>
public partial class TaskbarWidgetControl : UserControl
{
    private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

    // Constants for default and small taskbar widget sizes
    private const double DefaultTaskbarWidgetHeight = 40;
    private const double SmallTaskbarWidgetHeight = 28;

    // Constants for cover image and control button sizes
    private const double DefaultCoverImageSize = 36;
    private const double SmallCoverImageSize = 24;
    private const double DefaultCoverImageMargin = 55;
    private const double SmallCoverImageMargin = 43;
    private const double DefaultPlaceholderIconSize = 24;
    private const double SmallPlaceholderIconSize = 18;
    private const double DefaultMediaPlayerIconSize = 12;
    private const double SmallMediaPlayerIconSize = 10;
    private const double DefaultMediaPlayerCutoutSize = 18;
    private const double SmallMediaPlayerCutoutSize = 16;
    private const double MediaPlayerIconOffset = 2;
    private const double DefaultControlButtonSize = 32;
    private const double SmallControlButtonSize = 24;
    private const float TaskbarVolumeStep = 0.02f;

    private readonly double _scale = 0.9;
    private readonly int _nativeWidgetsPadding = 216;

    // Cached width calculations
    private string _cachedTitleText = string.Empty;
    private string _cachedArtistText = string.Empty;
    private double _cachedTitleWidth = 0;
    private double _cachedArtistWidth = 0;
    private double _cachedTitleContainerWidth = -1;
    private double _cachedArtistContainerWidth = -1;
    private readonly int _extraMarginForText = 6; // additional margin to avoid text clipping

    private double _cachedTitleOpacityMaskWidth = -1;
    private double _cachedArtistOpacityMaskWidth = -1;
    private LinearGradientBrush? _cachedTitleOpacityMask;
    private LinearGradientBrush? _cachedArtistOpacityMask;

    private string _actualTitle = string.Empty;
    private string _actualArtist = string.Empty;
    private string _songInfoTooltip = string.Empty;
    private float? _appVolume;

    // reference to main window for flyout functions
    private MainWindow? _mainWindow;
    private bool _isPaused;
    private bool _isVertical;
    private bool _isFlipped; // fork change: vertical with the cover at the bottom
    private bool _verticalTransformsApplied;
    private bool _isTaskbarOnLeft = true;
    private bool _isSmallTaskbar;
    private readonly DispatcherTimer _seekbarTimer;
    private TimeSpan _timelinePosition;
    private TimeSpan _timelineDuration;
    private DateTimeOffset _timelineUpdatedAt;
    private bool _timelineIsPlaying;
    private int _lastSeekbarMode = -1;

    private readonly FantCover _songCover;

    public TaskbarWidgetControl()
    {
        InitializeComponent();
        // fork: sized to the cover border, which is inset when the cover is round
        _songCover = new FantCover(AlbumArtBorder, SongImage, _scale);
        SongImage.RelativeTransform = _coverRotation; // fork: spins the round cover inside its fixed mask
        IsVisibleChanged += (_, _) => UpdateCoverSpin();

        // Apply Windows theme colors (independent of the app theme setting)
        ApplyWindowsTheme();

        // Set DataContext for bindings
        DataContext = SettingsManager.Current;

        MainBorder.SizeChanged += (s, e) =>
        {
            var rect = new RectangleGeometry(new Rect(0, 0, MainBorder.ActualWidth, MainBorder.ActualHeight), 6, 6);
            MainBorder.Clip = rect;
            RefreshSeekbarProgress();
        };

        SongImageBorder.SizeChanged += (_, _) => RefreshSeekbarProgress();

        // for hover animation
        if (MainBorder.Background is not SolidColorBrush)
        {
            MainBorder.Background = new SolidColorBrush(Colors.Transparent);
            MainBorder.Background.Opacity = 0;
        }

        Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0));

        _seekbarTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(100)
        };
        _seekbarTimer.Tick += (_, _) => RefreshSeekbarProgress();

        // Initialize control order
        ReorderControls();
    }

    public void ReorderControls()
    {
        // Remove ControlsStackPanel from MainStackPanel
        MainStackPanel.Children.Remove(ControlsStackPanel);

        // Reorder based on position setting.
        // Fork change: a flipped vertical widget swaps the cover and the controls end for end
        // (the buttons themselves keep their order).
        int controlsPosition = SettingsManager.Current.TaskbarWidgetControlsPosition;
        if (_isVertical && _isFlipped)
            controlsPosition = controlsPosition == 0 ? 1 : 0;

        if (controlsPosition == 0)
        {
            // Left: Controls, Image, Info
            MainStackPanel.Children.Insert(0, ControlsStackPanel);
            ControlsStackPanel.Margin = new Thickness(2, 0, 6, 0); // for some reason margins are weird on left side
        }
        else
        {
            // Right: Image, Info, Controls
            MainStackPanel.Children.Add(ControlsStackPanel);
            ControlsStackPanel.Margin = new Thickness(8, 0, 0, 0);
        }
    }

    /// <param name="flipped">Fork change: vertical with the cover at the far end (bottom) and the controls,
    /// in their usual order, at the near end.</param>
    /// <param name="isTaskbarOnLeftOrKeep">Null keeps the current side.</param>
    public void SetVerticalMode(bool isVertical, bool flipped = false, bool? isTaskbarOnLeftOrKeep = null)
    {
        bool wasFlipped = _isVertical && _isFlipped;
        bool wasVertical = _isVertical;
        bool wasTaskbarOnLeft = _isTaskbarOnLeft;
        bool isTaskbarOnLeft = isTaskbarOnLeftOrKeep ?? _isTaskbarOnLeft;
        _isVertical = isVertical;
        _isFlipped = flipped;
        _isTaskbarOnLeft = isTaskbarOnLeft;
        SongInfoStackPanel.Visibility = isVertical ? Visibility.Collapsed : Visibility.Visible;
        SongArtistContainer.Visibility = !_isSmallTaskbar && !isVertical && !string.IsNullOrEmpty(_actualArtist)
            ? Visibility.Visible
            : Visibility.Collapsed;

        if ((isVertical && flipped) != wasFlipped)
            ReorderControls();

        // Nothing else changes: skip re-creating the transforms (called on every follow step)
        if (isVertical == wasVertical && isTaskbarOnLeft == wasTaskbarOnLeft && _verticalTransformsApplied)
            return;
        _verticalTransformsApplied = true;

        var counterRotate = isVertical ? new RotateTransform(-90) : null;

        SongImageBorder.RenderTransformOrigin = new System.Windows.Point(0.5, 0.5);
        SongImageBorder.RenderTransform = (Transform?)counterRotate ?? Transform.Identity;

        // fork: JellyEffect owns the buttons' RenderTransform; it adds the rotation next to its scale
        foreach (var button in new Wpf.Ui.Controls.Button[] { PreviousButton, PlayPauseButton, NextButton })
            FluentFlyoutWPF.Classes.JellyEffect.SetRotation(button, isVertical ? -90 : null);

        // The widget itself is rotated by TaskbarWindow on vertical taskbars.
        // Its local bottom edge becomes the visual left edge after rotation;
        // use the local top edge on a right-side taskbar so the seekbar appears on the right.
        BottomProgressContainer.VerticalAlignment = !isVertical || isTaskbarOnLeft
            ? VerticalAlignment.Bottom
            : VerticalAlignment.Top;

        UpdateSeekbarPresentation();
    }

    public void SetSmallTaskbarMode(bool isSmallTaskbar)
    {
        _isSmallTaskbar = isSmallTaskbar;
        SongArtistContainer.Visibility = !isSmallTaskbar && !_isVertical && !string.IsNullOrEmpty(_actualArtist)
            ? Visibility.Visible
            : Visibility.Collapsed;

        double coverImageSize = isSmallTaskbar ? SmallCoverImageSize : DefaultCoverImageSize;
        SongImageBorder.Width = coverImageSize;
        SongImageBorder.Height = coverImageSize;
        double mediaPlayerIconSize = isSmallTaskbar ? SmallMediaPlayerIconSize : DefaultMediaPlayerIconSize;
        MediaPlayerIconImage.Width = mediaPlayerIconSize;
        MediaPlayerIconImage.Height = mediaPlayerIconSize;
        MediaPlayerIconImage.Margin = new Thickness(0, 0, -MediaPlayerIconOffset, -MediaPlayerIconOffset);
        MediaPlayerIconImage.Clip = new EllipseGeometry(
            new System.Windows.Point(mediaPlayerIconSize / 2, mediaPlayerIconSize / 2),
            mediaPlayerIconSize / 2,
            mediaPlayerIconSize / 2);
        ApplyCoverShape();

        double controlButtonSize = isSmallTaskbar ? SmallControlButtonSize : DefaultControlButtonSize;
        foreach (var button in new Wpf.Ui.Controls.Button[] { PreviousButton, PlayPauseButton, NextButton })
        {
            button.Width = controlButtonSize;
            button.Height = controlButtonSize;
        }

        UpdateSeekbarPresentation();
    }

    private void UpdateAlbumArtCutoutMask(bool showCutout)
    {
        double coverImageSize = _isSmallTaskbar ? SmallCoverImageSize : DefaultCoverImageSize;
        double inset = CoverInset;            // fork: a round cover is inset to leave room for the ring
        double coverSize = coverImageSize - 2 * inset;
        Geometry maskGeometry = IsRoundCover
            ? new EllipseGeometry(new Point(coverSize / 2, coverSize / 2), coverSize / 2, coverSize / 2)
            : new RectangleGeometry(new Rect(0, 0, coverSize, coverSize), 5, 5);
        EllipseGeometry? cutoutGeometry = null;
        if (showCutout)
        {
            double mediaPlayerIconSize = _isSmallTaskbar ? SmallMediaPlayerIconSize : DefaultMediaPlayerIconSize;
            double cutoutSize = _isSmallTaskbar ? SmallMediaPlayerCutoutSize : DefaultMediaPlayerCutoutSize;
            double cutoutCenter = coverImageSize - mediaPlayerIconSize / 2 + MediaPlayerIconOffset;
            cutoutGeometry = new EllipseGeometry(
                new System.Windows.Point(cutoutCenter, cutoutCenter),
                cutoutSize / 2,
                cutoutSize / 2);
            var cutoutInCover = new EllipseGeometry(
                new Point(cutoutCenter - inset, cutoutCenter - inset), cutoutSize / 2, cutoutSize / 2);
            maskGeometry = new CombinedGeometry(GeometryCombineMode.Exclude, maskGeometry, cutoutInCover);
        }

        var mask = new DrawingBrush(new GeometryDrawing(Brushes.White, null, maskGeometry))
        {
            Stretch = Stretch.Fill,
            Viewbox = new Rect(0, 0, coverSize, coverSize),
            ViewboxUnits = BrushMappingMode.Absolute,
            Viewport = new Rect(0, 0, 1, 1),
            ViewportUnits = BrushMappingMode.RelativeToBoundingBox
        };
        mask.Freeze();
        AlbumArtBorder.OpacityMask = mask;

        // fork: the ring is no longer inside the cover border, so it gets the icon cutout on its own
        if (cutoutGeometry == null)
        {
            CoverProgressRing.ClearValue(OpacityMaskProperty);
            return;
        }
        var full = new RectangleGeometry(new Rect(0, 0, coverImageSize, coverImageSize));
        var ringMask = new DrawingBrush(new GeometryDrawing(Brushes.White, null,
            new CombinedGeometry(GeometryCombineMode.Exclude, full, cutoutGeometry)))
        {
            Stretch = Stretch.Fill,
            Viewbox = new Rect(0, 0, coverImageSize, coverImageSize),
            ViewboxUnits = BrushMappingMode.Absolute,
            Viewport = new Rect(0, 0, coverImageSize, coverImageSize),
            ViewportUnits = BrushMappingMode.Absolute
        };
        ringMask.Freeze();
        CoverProgressRing.OpacityMask = ringMask;
    }

    // ---- Fork: round, spinning cover (like a record) with the progress ring around it ----

    public const int CoverStyleSquare = 0;
    public const int CoverStyleRoundClockwise = 1;
    public const int CoverStyleRoundCounterClockwise = 2;

    private const double RoundCoverRingGap = 1.5;  // between the round cover and the progress ring
    private const double CoverSecondsPerTurn = 20; // slow, so the artwork stays recognizable
    private const int CoverSpinFrameRate = 15;     // 1.2 degrees a step: under half a pixel at the cover edge

    private readonly RotateTransform _coverRotation = new(0, 0.5, 0.5);
    private bool _coverSpinning;
    private int _coverSpinDirection;

    private static bool IsRoundCover => SettingsManager.Current.TaskbarWidgetCoverStyle != CoverStyleSquare;

    private double CoverInset => IsRoundCover ? CoverProgressRing.StrokeThickness + RoundCoverRingGap : 0;

    /// <summary>Cover shape, mask, ring size and progress, and spinning, for the current style and size.</summary>
    public void ApplyCoverShape()
    {
        double coverImageSize = _isSmallTaskbar ? SmallCoverImageSize : DefaultCoverImageSize;
        double inset = CoverInset;
        AlbumArtBorder.Margin = new Thickness(inset);
        AlbumArtBorder.CornerRadius = new CornerRadius(IsRoundCover ? (coverImageSize - 2 * inset) / 2 : 5);
        // the pause / music note icon over the cover: half of the smaller round cover, as the square one fills it
        SongImagePlaceholder.FontSize = IsRoundCover
            ? Math.Round((coverImageSize - 2 * inset) / 2)
            : _isSmallTaskbar ? SmallPlaceholderIconSize : DefaultPlaceholderIconSize;
        CoverProgressRing.Width = coverImageSize;
        CoverProgressRing.Height = coverImageSize;
        UpdateAlbumArtCutoutMask(MediaPlayerIconImage.Visibility == Visibility.Visible);
        RefreshSeekbarProgress();
        UpdateCoverSpin();
    }

    /// <summary>Spins a round cover while a song plays and the widget is shown; holds the angle otherwise.</summary>
    private void UpdateCoverSpin()
    {
        int direction = SettingsManager.Current.TaskbarWidgetCoverStyle == CoverStyleRoundCounterClockwise ? -1 : 1;
        bool spin = IsRoundCover && !_isPaused && IsVisible && _songCover.Source != null;
        if (spin == _coverSpinning && (!spin || direction == _coverSpinDirection))
            return;

        double angle = IsRoundCover ? _coverRotation.Angle % 360 : 0; // the animated value, if spinning
        _coverRotation.BeginAnimation(RotateTransform.AngleProperty, null);
        _coverRotation.Angle = angle;
        _coverSpinning = spin;
        _coverSpinDirection = direction;
        if (!spin)
            return;

        var turn = new DoubleAnimation(angle, angle + 360 * direction, TimeSpan.FromSeconds(CoverSecondsPerTurn))
        {
            RepeatBehavior = RepeatBehavior.Forever,
        };
        Timeline.SetDesiredFrameRate(turn, CoverSpinFrameRate);
        _coverRotation.BeginAnimation(RotateTransform.AngleProperty, turn);
    }

    public void SetMainWindow(MainWindow mainWindow)
    {
        _mainWindow = mainWindow;
    }

    public void UpdatePlaybackProgress(TimeSpan position, TimeSpan duration, DateTimeOffset lastUpdatedAt, bool isPlaying)
    {
        Dispatcher.Invoke(() =>
        {
            _timelinePosition = position < TimeSpan.Zero ? TimeSpan.Zero : position;
            _timelineDuration = duration > TimeSpan.Zero ? duration : TimeSpan.Zero;
            _timelineUpdatedAt = lastUpdatedAt;
            _timelineIsPlaying = isPlaying;
            if (_timelineDuration > TimeSpan.Zero && _timelineIsPlaying)
            {
                if (!_seekbarTimer.IsEnabled)
                    _seekbarTimer.Start();
            }
            else
            {
                _seekbarTimer.Stop();
            }

            UpdateSeekbarPresentation();
            RefreshSeekbarProgress();
        });
    }

    public void StopPlaybackProgress()
    {
        if (Dispatcher.CheckAccess())
            _seekbarTimer.Stop();
        else
            Dispatcher.BeginInvoke(() => _seekbarTimer.Stop());
    }

    private void UpdateSeekbarPresentation()
    {
        int mode = SettingsManager.Current.TaskbarWidgetSeekbarMode;
        if (mode is < 0 or > 2)
            mode = 0;

        bool hasProgress = _timelineDuration > TimeSpan.Zero;
        bool presentationChanged = mode != _lastSeekbarMode;
        _lastSeekbarMode = mode;
        bool showBottomLine = mode == 1 && !_isVertical;
        MainStackPanel.Margin = new Thickness(4, showBottomLine ? -2 : 0, -100, 0);

        SongArtistContainer.Visibility = !_isSmallTaskbar && !_isVertical && !string.IsNullOrEmpty(_actualArtist)
            ? Visibility.Visible
            : Visibility.Collapsed;
        BottomProgressContainer.Visibility = showBottomLine && hasProgress ? Visibility.Visible : Visibility.Collapsed;
        CoverProgressRing.Visibility = mode == 2 && hasProgress ? Visibility.Visible : Visibility.Collapsed;

        if (presentationChanged)
            UpdateMarquees();
    }

    private void RefreshSeekbarProgress()
    {
        if (_timelineDuration <= TimeSpan.Zero)
        {
            UpdateProgressVisuals(0);
            return;
        }

        TimeSpan position = _timelinePosition;
        if (_timelineIsPlaying && _timelineUpdatedAt != default)
            position += DateTimeOffset.Now - _timelineUpdatedAt;

        double ratio = Math.Clamp(position.TotalSeconds / _timelineDuration.TotalSeconds, 0, 1);

        UpdateProgressVisuals(ratio);
    }

    private void UpdateProgressVisuals(double ratio)
    {
        ratio = Math.Clamp(ratio, 0, 1);

        double bottomWidth = MainBorder.ActualWidth;
        if (bottomWidth > 0)
            BottomProgressFill.Width = bottomWidth * ratio;

        UpdateCoverProgressRing(ratio);
    }

    private void UpdateCoverProgressRing(double ratio)
    {
        double size = SongImageBorder.ActualWidth;
        if (size <= 0 || ratio <= 0)
        {
            CoverProgressRing.Data = Geometry.Empty;
            return;
        }

        // fork: a round cover gets a circular ring around it, clockwise from 12 o'clock
        if (IsRoundCover)
        {
            double r = (size - CoverProgressRing.StrokeThickness) / 2;
            var center = new Point(size / 2, size / 2);
            if (ratio >= 0.9999)
            {
                CoverProgressRing.Data = new EllipseGeometry(center, r, r);
                return;
            }
            double a = ratio * 2 * Math.PI;
            var arc = new PathFigure { StartPoint = new Point(center.X, center.Y - r), IsClosed = false };
            arc.Segments.Add(new ArcSegment(new Point(center.X + r * Math.Sin(a), center.Y - r * Math.Cos(a)),
                new Size(r, r), 0, ratio > 0.5, SweepDirection.Clockwise, true));
            var ring = new PathGeometry();
            ring.Figures.Add(arc);
            CoverProgressRing.Data = ring;
            return;
        }

        // Album artwork is square, so the progress indicator follows its rounded-square outline.
        double stroke = CoverProgressRing.StrokeThickness;
        double inset = stroke / 2;
        double edge = size - inset;
        double cornerRadius = Math.Max(0, Math.Min(5, size / 2) - inset);
        double straight = Math.Max(0, edge - inset - 2 * cornerRadius);
        double arcLength = Math.PI * cornerRadius / 2;
        double perimeter = straight * 4 + arcLength * 4;
        if (perimeter <= 0)
            return;

        var points = new List<Point>();
        void AddLine(Point start, Point end, double length)
        {
            int steps = Math.Max(1, (int)Math.Ceiling(length / 1.5));
            for (int i = 0; i <= steps; i++)
            {
                double t = (double)i / steps;
                points.Add(new Point(start.X + (end.X - start.X) * t, start.Y + (end.Y - start.Y) * t));
            }
        }
        void AddCorner(Point center, double startAngle)
        {
            int steps = Math.Max(4, (int)Math.Ceiling(90 * cornerRadius / 1.5));
            for (int i = 0; i <= steps; i++)
            {
                double angle = (startAngle + 90.0 * i / steps) * Math.PI / 180;
                points.Add(new Point(center.X + cornerRadius * Math.Cos(angle), center.Y + cornerRadius * Math.Sin(angle)));
            }
        }

        double left = inset;
        double top = inset;
        double right = edge;
        double bottom = edge;
        AddLine(new Point(left + cornerRadius, top), new Point(right - cornerRadius, top), straight);
        AddCorner(new Point(right - cornerRadius, top + cornerRadius), -90);
        AddLine(new Point(right, top + cornerRadius), new Point(right, bottom - cornerRadius), straight);
        AddCorner(new Point(right - cornerRadius, bottom - cornerRadius), 0);
        AddLine(new Point(right - cornerRadius, bottom), new Point(left + cornerRadius, bottom), straight);
        AddCorner(new Point(left + cornerRadius, bottom - cornerRadius), 90);
        AddLine(new Point(left, bottom - cornerRadius), new Point(left, top + cornerRadius), straight);
        AddCorner(new Point(left + cornerRadius, top + cornerRadius), 180);

        var sampled = new List<Point>();
        double targetLength = perimeter * ratio;
        double travelled = 0;
        Point previous = points[0];
        sampled.Add(previous);
        for (int i = 1; i < points.Count && travelled < targetLength; i++)
        {
            Point next = points[i];
            double segmentLength = (next - previous).Length;
            if (travelled + segmentLength >= targetLength)
            {
                double t = segmentLength <= 0 ? 0 : (targetLength - travelled) / segmentLength;
                sampled.Add(new Point(previous.X + (next.X - previous.X) * t, previous.Y + (next.Y - previous.Y) * t));
                break;
            }

            travelled += segmentLength;
            sampled.Add(next);
            previous = next;
        }

        if (ratio >= 0.9999)
            sampled.Add(points[0]);

        PathFigure figure = new() { StartPoint = sampled[0], IsClosed = false };
        if (sampled.Count > 1)
            figure.Segments.Add(new PolyLineSegment(sampled.Skip(1), true));
        PathGeometry geometry = new();
        geometry.Figures.Add(figure);
        CoverProgressRing.Data = geometry;
    }

    public void UpdateCoverProgressColor()
    {
        if (_songColor != null) // fork: the song color setting wins over the accent color
        {
            BottomProgressFill.Background = _songColor;
            CoverProgressRing.Stroke = _songColor;
        }
        else if (SettingsManager.Current.UseAlbumArtAsAccentColor && BitmapHelper.SavedDominantColors.Count > 0)
        {
            SolidColorBrush brush = BitmapHelper.SavedDominantColors.Last();
            BottomProgressFill.Background = brush;
            CoverProgressRing.Stroke = brush;
        }
        else
        {
            // Restore the XAML DynamicResource values so Windows accent changes keep flowing through.
            BottomProgressFill.ClearValue(Border.BackgroundProperty);
            CoverProgressRing.ClearValue(Shape.StrokeProperty);
        }
    }

    public void ApplyWindowsTheme()
    {
        WindowsThemeDetector.GetWindowsTheme(out _, out var systemTheme);
        bool isDark = systemTheme == WindowsThemeDetector.ThemeMode.Dark;

        var foreground = new SolidColorBrush(isDark
            ? Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF)
            : Color.FromArgb(0xE4, 0x1C, 0x1C, 0x1C));

        var progressTrackBrush = new SolidColorBrush(Color.FromArgb(0x40,
            isDark ? (byte)255 : (byte)0,
            isDark ? (byte)255 : (byte)0,
            isDark ? (byte)255 : (byte)0));
        BottomProgressTrack.Background = progressTrackBrush;

        _themeForeground = foreground;
        ApplySongTextColor();
    }

    // fork: song text color (theme, from the cover, or custom; see SongTextStyle)
    private SolidColorBrush _themeForeground = new(Colors.White);
    private SolidColorBrush? _songColor; // null: the theme / accent colors apply
    private BitmapSource? _songTextCover;

    /// <summary>Colors the title, artist, the media buttons and the progress.</summary>
    public void ApplySongTextColor()
    {
        _songColor = FluentFlyoutWPF.Classes.SongTextStyle.GetBrush(_songTextCover, _themeForeground.Color);
        Brush foreground = _songColor ?? _themeForeground;
        SongTitle.Foreground = foreground;
        SongArtist.Foreground = foreground;
        PreviousButton.Foreground = foreground;
        PlayPauseButton.Foreground = foreground;
        NextButton.Foreground = foreground;
        if (_songColor != null)
            SongImagePlaceholder.Foreground = _songColor; // the pause icon over the cover, like the buttons
        UpdateCoverProgressColor();
        if (_hoverSelf || _hoverPartner)
            UpdateHoverGlow(); // the song changed while hovered
    }

    // fork: hover glow. A thin line on one edge plus, with a song color, a glow fading inward from it.
    // The edge is the top, or the edge facing the media flyout while the widget is attached to it;
    // then hovering either of the two lights both.
    private bool _hoverSelf;
    private bool _hoverPartner;
    private static readonly Thickness LineAtTop = new(0, 1.25, 0, 0);
    private static readonly Thickness LineAtBottom = new(0, 0, 0, 1.25);
    private const double LineSpotPeak = 2.0; // the outline under the pointer, of the line's former strength


    /// <summary>
    /// Alpha of the outline spot for a line that used to be an even <paramref name="lineAlpha"/>: with the line
    /// now at the base level underneath, the two together reach <see cref="LineSpotPeak"/> times it.
    /// </summary>
    private static byte SpotRingAlpha(double lineAlpha)
    {
        double target = Math.Min(1, lineAlpha * LineSpotPeak);
        double under = lineAlpha * FluentFlyoutWPF.Classes.GlowSpot.BaseLevel;
        return (byte)Math.Round(255 * (1 - (1 - target) / (1 - under)));
    }

    private static byte ToAlpha(double value) => (byte)Math.Clamp(Math.Round(value), 0, 255);

    private static Brush BaseLine(Color c, double lineAlpha)
        => new SolidColorBrush(Color.FromArgb((byte)Math.Round(255 * lineAlpha * FluentFlyoutWPF.Classes.GlowSpot.BaseLevel), c.R, c.G, c.B));
    private readonly FluentFlyoutWPF.Classes.GlowSpot _glowSpot = new();

    /// <summary>The media flyout tells the widget whether the mouse is over it.</summary>
    internal void SetPartnerHover(bool hovered)
    {
        if (_hoverPartner == hovered) return;
        _hoverPartner = hovered;
        UpdateHoverGlow();
    }

    /// <summary>Side of the media flyout the widget is attached to, or null.</summary>
    private string? AttachedSide => (Window.GetWindow(this) as FluentFlyout.Windows.TaskbarWindow)?.AttachedSide;

    private void Grid_MouseEnter(object sender, MouseEventArgs e)
    {
        if (string.IsNullOrEmpty(SongTitle.Text + SongArtist.Text)) return;

        RefreshAppVolumeTooltip();
        _hoverLeaveTimer?.Stop();
        _hoverSelf = true;
        UpdateHoverGlow();
        _mainWindow?.SetPartnerHover(true);
    }

    // While attached, leaving waits a moment: crossing the gap to the flyout should not blink the glow.
    private const int AttachedHoverLeaveDelayMs = 150;
    private DispatcherTimer? _hoverLeaveTimer;

    private void Grid_MouseLeave(object sender, MouseEventArgs e)
    {
        if (AttachedSide == null)
        {
            EndSelfHover();
            return;
        }
        if (_hoverLeaveTimer == null)
        {
            _hoverLeaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(AttachedHoverLeaveDelayMs) };
            _hoverLeaveTimer.Tick += (_, _) => EndSelfHover();
        }
        _hoverLeaveTimer.Stop();
        _hoverLeaveTimer.Start();
    }

    private void EndSelfHover()
    {
        _hoverLeaveTimer?.Stop();
        _hoverSelf = false;
        UpdateHoverGlow();
        _mainWindow?.SetPartnerHover(false);
    }

    private void UpdateHoverGlow()
    {
        string? side = AttachedSide;
        bool on = !string.IsNullOrEmpty(SongTitle.Text + SongArtist.Text)
            && (_hoverSelf || (_hoverPartner && side != null));
        if (!on)
        {
            _glowSpot.Stop();
            AnimateHoverOff();
            return;
        }

        // The widget is rotated 90° clockwise when vertical: its local top is then the visual right.
        bool lineAtBottom = side is "top" or "right";
        SpotRing.BorderThickness = new Thickness(Math.Clamp(SettingsManager.Current.HoverLightWidgetRingWidth, 0.25, 6));
        AnimateHoverBackground(lineAtBottom);
        AnimateOpacity(SpotRing, 1);
        _glowSpot.Start();
    }

    private void AnimateHoverBackground(bool lineAtBottom)
    {
        Thickness line = lineAtBottom ? LineAtBottom : LineAtTop;
        if (TopBorder.BorderThickness != line)
        {
            TopBorder.BorderThickness = line;
            TopBorder.Margin = lineAtBottom ? new Thickness(0, 1.25, 0, 0) : new Thickness(0, 0, 0, 1.25);
        }

        SolidColorBrush targetBackgroundBrush;
        // hover effects with animations, hard-coded colors because I can't find the resource brushes
        WindowsThemeDetector.GetWindowsTheme(out _, out var systemTheme);
        bool isDark = systemTheme == WindowsThemeDetector.ThemeMode.Dark;

        if (_songColor != null)
        { // fork: a song-colored glow fading in from the line, instead of a flat tint
            Color c = _songColor.Color;
            targetBackgroundBrush = new SolidColorBrush(Colors.Transparent) { Opacity = 0 };
            var light = SettingsManager.Current;
            TopBorder.BorderBrush = new SolidColorBrush(Color.FromArgb(ToAlpha(light.HoverLightWidgetLineAlpha), c.R, c.G, c.B));
            // the lighter backdrop of light mode needs a little more glow (it was 0x5C against 0x4D)
            byte glowAlpha = ToAlpha(light.HoverLightWidgetGlowAlpha * (isDark ? 1 : 0x5C / (double)0x4D));
            _glowSpot.TrackRing(SpotRing, Color.FromArgb(ToAlpha(light.HoverLightWidgetRingAlpha), c.R, c.G, c.B), light.HoverLightWidgetRingRadius,
                SpotGlow, Color.FromArgb(glowAlpha, c.R, c.G, c.B), light.HoverLightWidgetGlowRadius);
            GlowLayer.Background = new LinearGradientBrush( // the seam edge's even glow, at the base level
                new GradientStopCollection
                {
                    new GradientStop(Color.FromArgb((byte)Math.Round(glowAlpha * FluentFlyoutWPF.Classes.GlowSpot.BaseLevel), c.R, c.G, c.B), 0),
                    new GradientStop(Color.FromArgb(0, c.R, c.G, c.B), 1),
                },
                new Point(0.5, lineAtBottom ? 1 : 0),
                new Point(0.5, lineAtBottom ? 0.45 : 0.55));
            AnimateOpacity(GlowLayer, 1);
            AnimateOpacity(SpotGlow, 1);
        }
        else if (isDark)
        { // dark mode
            targetBackgroundBrush = new SolidColorBrush(Color.FromArgb(197, 255, 255, 255)) { Opacity = 0.075 };
            TopBorder.BorderBrush = BaseLine(Colors.White, 23 / 255.0); // was 93 at 25%
            _glowSpot.TrackRing(SpotRing, Color.FromArgb(SpotRingAlpha(23 / 255.0), 255, 255, 255), SettingsManager.Current.HoverLightWidgetRingRadius);
            AnimateOpacity(GlowLayer, 0);
            AnimateOpacity(SpotGlow, 0);
        }
        else
        { // light mode
            targetBackgroundBrush = new SolidColorBrush(Color.FromArgb(255, 255, 255, 255)) { Opacity = 0.6 };
            TopBorder.BorderBrush = BaseLine(Colors.White, 93 / 255.0);
            _glowSpot.TrackRing(SpotRing, Color.FromArgb(SpotRingAlpha(93 / 255.0), 255, 255, 255), SettingsManager.Current.HoverLightWidgetRingRadius);
            AnimateOpacity(GlowLayer, 0);
            AnimateOpacity(SpotGlow, 0);
        }

        // Animate background
        var backgroundAnimation = new ColorAnimation
        {
            To = targetBackgroundBrush.Color,
            Duration = TimeSpan.FromMilliseconds(200),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };

        var backgroundOpacityAnimation = new DoubleAnimation
        {
            To = targetBackgroundBrush.Opacity,
            Duration = TimeSpan.FromMilliseconds(200),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };

        // rare case where background is not a SolidColorBrush after SetupWindow
        if (MainBorder.Background is not SolidColorBrush)
        {
            MainBorder.Background = new SolidColorBrush(Colors.Transparent);
            MainBorder.Background.Opacity = 0;
        }

        MainBorder.Background.BeginAnimation(SolidColorBrush.ColorProperty, backgroundAnimation);
        MainBorder.Background.BeginAnimation(SolidColorBrush.OpacityProperty, backgroundOpacityAnimation);
    }

    private void AnimateHoverOff()
    {
        // Animate back to transparent
        var backgroundAnimation = new ColorAnimation
        {
            To = Colors.Transparent,
            Duration = TimeSpan.FromMilliseconds(200),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut }
        };

        var backgroundOpacityAnimation = new DoubleAnimation
        {
            To = 0,
            Duration = TimeSpan.FromMilliseconds(200),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut }
        };

        MainBorder.Background?.BeginAnimation(SolidColorBrush.ColorProperty, backgroundAnimation);
        MainBorder.Background?.BeginAnimation(SolidColorBrush.OpacityProperty, backgroundOpacityAnimation);
        AnimateOpacity(GlowLayer, 0);
        AnimateOpacity(SpotGlow, 0);

        AnimateOpacity(SpotRing, 0);
        TopBorder.BorderBrush = Brushes.Transparent;
    }

    private static void AnimateOpacity(UIElement element, double to)
    {
        element.BeginAnimation(OpacityProperty, new DoubleAnimation
        {
            To = to,
            Duration = TimeSpan.FromMilliseconds(200),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        });
    }

    private void Grid_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_mainWindow == null) return;

        // toggle main flyout when clicked
        _mainWindow.ShowMediaFlyout(toggleMode: true, forceShow: true, withVolume: true);
    }

    private void MainBorder_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (SettingsManager.Current.TaskbarWidgetScrollVolumeMode != 0 && _mainWindow != null)
        {
            float volumeDelta = Math.Clamp(e.Delta / 120f * TaskbarVolumeStep, -1f, 1f);
            _mainWindow.AdjustTaskbarVolume(volumeDelta);
        }

        e.Handled = true;
    }

    public (double logicalWidth, double logicalHeight) CalculateSize(double dpiScale)
    {
        double coverImageMargin = _isSmallTaskbar ? SmallCoverImageMargin : DefaultCoverImageMargin;

        // calculate widget width - use cached values if text hasn't changed
        string currentTitle = _actualTitle;
        string currentArtist = _actualArtist;

        bool textChanged = false;

        if (!string.Equals(currentTitle, _cachedTitleText, StringComparison.Ordinal))
        {
            _cachedTitleWidth = Math.Round(StringWidth.GetStringWidth(currentTitle, 400), 2);
            _cachedTitleText = currentTitle;
            textChanged = true;
        }
        if (!string.Equals(currentArtist, _cachedArtistText, StringComparison.Ordinal))
        {
            _cachedArtistWidth = Math.Round(StringWidth.GetStringWidth(currentArtist, 400), 2);
            _cachedArtistText = currentArtist;
            textChanged = true;
        }

        // maximum width limit, same as Windows native widget
        double maxLogicalWidth = _nativeWidgetsPadding / _scale;
        double logicalWidth;

        if (_isVertical)
        {
            logicalWidth = coverImageMargin;
        }
        else if (SettingsManager.Current.TaskbarWidgetFixedWidth)
        {
            // pin to maximum width so right-aligned controls don't shift between songs
            logicalWidth = maxLogicalWidth;
        }
        else
        {
            double contentWidth = _isSmallTaskbar ? _cachedTitleWidth : Math.Max(_cachedTitleWidth, _cachedArtistWidth);
            logicalWidth = contentWidth + coverImageMargin + _extraMarginForText; // add margin for cover image
            logicalWidth = Math.Min(logicalWidth, maxLogicalWidth);
        }

        double newTitleContainerWidth = Math.Max(logicalWidth - coverImageMargin, 0);
        double newArtistContainerWidth = Math.Max(logicalWidth - coverImageMargin, 0);
        bool widthChanged = false;

        if (_cachedTitleContainerWidth != newTitleContainerWidth)
        {
            SongTitleContainer.Width = newTitleContainerWidth;
            _cachedTitleContainerWidth = newTitleContainerWidth;
            widthChanged = true;
        }

        if (_cachedArtistContainerWidth != newArtistContainerWidth)
        {
            SongArtistContainer.Width = newArtistContainerWidth;
            _cachedArtistContainerWidth = newArtistContainerWidth;
            widthChanged = true;
        }

        // Refresh animations if layout bounds or text contents change
        if (textChanged || widthChanged)
        {
            UpdateMarquees();
        }

        // add space for playback controls if enabled and visible
        if (SettingsManager.Current.TaskbarWidgetControlsEnabled && ControlsStackPanel.Visibility == Visibility.Visible)
        {
            double controlsWidth = PreviousButton.Width + PlayPauseButton.Width + NextButton.Width;
            if (!_isVertical)
                controlsWidth += ControlsStackPanel.Margin.Left + ControlsStackPanel.Margin.Right;

            logicalWidth += controlsWidth;
        }

        double logicalHeight = _isSmallTaskbar ? SmallTaskbarWidgetHeight : DefaultTaskbarWidgetHeight;

        return (logicalWidth, logicalHeight);
    }

    public void UpdateMarquees()
    {
        double titleAvailableWidth = double.IsNaN(SongTitleContainer.Width) ? 0 : SongTitleContainer.Width;
        double artistAvailableWidth = double.IsNaN(SongArtistContainer.Width) ? 0 : SongArtistContainer.Width;

        bool isScrollingEnabled = SettingsManager.Current.TaskbarWidgetScrollingEnabled;

        UpdateMarquee(SongTitle, SongTitleContainer, _cachedTitleWidth, titleAvailableWidth, isScrollingEnabled);
        UpdateMarquee(SongArtist, SongArtistContainer, _cachedArtistWidth, artistAvailableWidth, isScrollingEnabled);
    }

    private void UpdateMarquee(System.Windows.Controls.TextBlock textBlock, Canvas container, double textWidth, double availableWidth, bool isEnabled)
    {
        if (textBlock.RenderTransform as TranslateTransform is not { } transform) return;

        int speed = SettingsManager.Current.TaskbarWidgetScrollingTextSpeed;
        bool loopForever = SettingsManager.Current.TaskbarWidgetScrollingTextLoopForever;
        bool isTitle = textBlock == SongTitle;
        double containerWidth = container.Width;

        // references moved outside so they may be called in the else block later
        ref double cachedMaskWidth = ref (isTitle ? ref _cachedTitleOpacityMaskWidth : ref _cachedArtistOpacityMaskWidth);
        ref LinearGradientBrush? cachedMask = ref (isTitle ? ref _cachedTitleOpacityMask : ref _cachedArtistOpacityMask);

        if (isEnabled && textWidth > availableWidth && containerWidth > 0 && !double.IsNaN(containerWidth))
        {
            textBlock.Width = double.NaN;
            textBlock.TextTrimming = TextTrimming.None;

            string origText = isTitle ? _actualTitle : _actualArtist;

            if (cachedMask == null || Math.Abs(containerWidth - cachedMaskWidth) > 0.5)
            {
                // 12.0 is the width in pixels of the gradient fade on the left and right hand edges of the 
                // text container.
                double fadeFraction = 12.0 / containerWidth;
                if (fadeFraction > 0.5) fadeFraction = 0.5;

                cachedMask = new LinearGradientBrush
                {
                    StartPoint = new Point(0, 0),
                    EndPoint = new Point(containerWidth, 0),
                    MappingMode = BrushMappingMode.Absolute
                };

                cachedMask.GradientStops.Add(new GradientStop(Color.FromArgb(0, 255, 255, 255), 0.0));
                cachedMask.GradientStops.Add(new GradientStop(Color.FromArgb(255, 255, 255, 255), fadeFraction));
                cachedMask.GradientStops.Add(new GradientStop(Color.FromArgb(255, 255, 255, 255), 1.0 - fadeFraction));
                cachedMask.GradientStops.Add(new GradientStop(Color.FromArgb(0, 255, 255, 255), 1.0));
                cachedMaskWidth = containerWidth;
            }

            container.OpacityMask = cachedMask;

            if (loopForever)
            {
                // continuous looping should have the fades constantly active (as its infinite)
                cachedMask.GradientStops[0].BeginAnimation(GradientStop.ColorProperty, null);
                cachedMask.GradientStops[3].BeginAnimation(GradientStop.ColorProperty, null);
                cachedMask.GradientStops[0].Color = Color.FromArgb(0, 255, 255, 255);
                cachedMask.GradientStops[3].Color = Color.FromArgb(0, 255, 255, 255);

                // \u00A0 are non-breaking spaces, which prevents WPF from collapsing and/or trimming
                // them
                string spacer = "\u00A0\u00A0\u00A0\u00A0\u00A0";
                textBlock.Text = origText + spacer + origText;

                double spacerWidth = StringWidth.GetStringWidth(spacer, 400);
                double scrollDistance = textWidth + spacerWidth;

                double durationToScroll = scrollDistance / speed;
                var animation = new DoubleAnimation
                {
                    From = 0,
                    To = -scrollDistance,
                    Duration = TimeSpan.FromSeconds(durationToScroll),
                    RepeatBehavior = RepeatBehavior.Forever
                };

                transform.BeginAnimation(TranslateTransform.XProperty, animation);
            }
            else
            {
                // Adding 10 pixels gives extra padding so the text scrolls past the container's edge before
                // resetting or reversing; this prevents abrupt cutoffs
                double scrollDistance = textWidth - containerWidth + 10;
                textBlock.Text = origText;

                double durationSeconds = scrollDistance / speed;
                double pauseDuration = 2.0; // wait 2 seconds at the start and end of the scroll
                double tWaitStart = pauseDuration;
                double tScrollEnd = tWaitStart + durationSeconds;
                double tWaitEnd = tScrollEnd + pauseDuration;
                double tScrollBackEnd = tWaitEnd + durationSeconds;
                double tTotalCycle = tScrollBackEnd + pauseDuration;

                var animation = new DoubleAnimationUsingKeyFrames { RepeatBehavior = RepeatBehavior.Forever };
                animation.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
                animation.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(tWaitStart))));
                animation.KeyFrames.Add(new LinearDoubleKeyFrame(-scrollDistance, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(tScrollEnd))));
                animation.KeyFrames.Add(new LinearDoubleKeyFrame(-scrollDistance, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(tWaitEnd))));
                animation.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(tScrollBackEnd))));
                animation.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(tTotalCycle))));

                // sync fades with the "ping pong" movement
                Color transparentWhite = Color.FromArgb(0, 255, 255, 255);
                Color solidWhite = Color.FromArgb(255, 255, 255, 255);

                // 300 ms is the capped duration for the fade transition; we clamp it so that the fade animation
                // doesn't overlap with the scroll animation on certain shorter texts
                TimeSpan fadeTime = TimeSpan.FromMilliseconds(Math.Min(300, durationSeconds * 1000 / 2.0));

                var leftColorAnim = new ColorAnimationUsingKeyFrames { RepeatBehavior = RepeatBehavior.Forever };
                leftColorAnim.KeyFrames.Add(new DiscreteColorKeyFrame(solidWhite, KeyTime.FromTimeSpan(TimeSpan.Zero)));
                leftColorAnim.KeyFrames.Add(new LinearColorKeyFrame(solidWhite, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(tWaitStart))));
                leftColorAnim.KeyFrames.Add(new LinearColorKeyFrame(transparentWhite, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(tWaitStart) + fadeTime)));
                leftColorAnim.KeyFrames.Add(new LinearColorKeyFrame(transparentWhite, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(tScrollBackEnd) - fadeTime)));
                leftColorAnim.KeyFrames.Add(new LinearColorKeyFrame(solidWhite, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(tScrollBackEnd))));
                leftColorAnim.KeyFrames.Add(new LinearColorKeyFrame(solidWhite, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(tTotalCycle))));

                var rightColorAnim = new ColorAnimationUsingKeyFrames { RepeatBehavior = RepeatBehavior.Forever };
                rightColorAnim.KeyFrames.Add(new DiscreteColorKeyFrame(transparentWhite, KeyTime.FromTimeSpan(TimeSpan.Zero)));
                rightColorAnim.KeyFrames.Add(new LinearColorKeyFrame(transparentWhite, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(tScrollEnd) - fadeTime)));
                rightColorAnim.KeyFrames.Add(new LinearColorKeyFrame(solidWhite, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(tScrollEnd))));
                rightColorAnim.KeyFrames.Add(new LinearColorKeyFrame(solidWhite, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(tWaitEnd))));
                rightColorAnim.KeyFrames.Add(new LinearColorKeyFrame(transparentWhite, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(tWaitEnd) + fadeTime)));
                rightColorAnim.KeyFrames.Add(new LinearColorKeyFrame(transparentWhite, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(tTotalCycle))));

                cachedMask.GradientStops[0].BeginAnimation(GradientStop.ColorProperty, leftColorAnim);
                cachedMask.GradientStops[3].BeginAnimation(GradientStop.ColorProperty, rightColorAnim);

                transform.BeginAnimation(TranslateTransform.XProperty, animation);
            }
        }
        else
        {
            if (cachedMask != null)
            {
                // Prevent memory leaks and/or unwanted behavior by clearing the color animations when the mask is hidden
                cachedMask.GradientStops[0].BeginAnimation(GradientStop.ColorProperty, null);
                cachedMask.GradientStops[3].BeginAnimation(GradientStop.ColorProperty, null);
            }

            transform.BeginAnimation(TranslateTransform.XProperty, null);
            transform.X = 0;
            textBlock.Text = isTitle ? _actualTitle : _actualArtist;
            textBlock.Width = containerWidth;
            textBlock.TextTrimming = TextTrimming.CharacterEllipsis;
            container.OpacityMask = null;
        }
    }

    public void UpdateUi(string title, string artist, BitmapImage? icon, GlobalSystemMediaTransportControlsSessionPlaybackStatus? playbackStatus, GlobalSystemMediaTransportControlsSessionPlaybackControls? playbackControls = null, ImageSource? mediaPlayerIcon = null)
    {
        if (title == "-" && artist == "-")
        {
            // No media playing, hide UI
            Dispatcher.Invoke(() =>
            {
                _actualTitle = string.Empty;
                _actualArtist = string.Empty;
                _songInfoTooltip = string.Empty;
                _appVolume = null;
                _timelinePosition = TimeSpan.Zero;
                _timelineDuration = TimeSpan.Zero;
                _timelineIsPlaying = false;
                _seekbarTimer.Stop();
                MediaPlayerIconImage.Source = null;
                MediaPlayerIconImage.Visibility = Visibility.Collapsed;
                UpdateAlbumArtCutoutMask(false);
                _isPaused = true; // fork: stops the cover spinning
                UpdateCoverSpin();

                if (SettingsManager.Current.TaskbarWidgetHideCompletely)
                {
                    Visibility = Visibility.Collapsed;
                    return;
                }

                ControlsStackPanel.Visibility = Visibility.Collapsed;
                SongTitle.Text = string.Empty;
                SongArtist.Text = string.Empty;
                SongInfoStackPanel.Visibility = Visibility.Collapsed;
                SongInfoStackPanel.ToolTip = string.Empty;
                SongImagePlaceholder.Symbol = SymbolRegular.MusicNote220;
                SongImagePlaceholder.Visibility = Visibility.Visible;
                _songCover.Source = null;
                BackgroundImage.Source = null;
                SongImageBorder.Margin = new Thickness(0, 0, 0, -3); // align music note better when no cover

                MainBorder.Background = new SolidColorBrush(Colors.Transparent);
                MainBorder.Background.Opacity = 0;
                TopBorder.BorderBrush = Brushes.Transparent;
                UpdateSeekbarPresentation();

                Visibility = Visibility.Visible;
            });
            return;
        }

        _isPaused = false;
        if (playbackStatus != GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
        {
            _isPaused = true;
        }

        // adjust UI based on available controls
        Dispatcher.Invoke(() =>
        {
            if (SettingsManager.Current.TaskbarWidgetControlsEnabled && playbackControls != null)
            {
                PreviousButton.IsHitTestVisible = playbackControls.IsPreviousEnabled;
                PlayPauseButton.IsHitTestVisible = playbackControls.IsPauseEnabled || playbackControls.IsPlayEnabled;
                NextButton.IsHitTestVisible = playbackControls.IsNextEnabled;

                PreviousButton.Opacity = playbackControls.IsPreviousEnabled ? 1 : 0.5;
                PlayPauseButton.Opacity = (playbackControls.IsPauseEnabled || playbackControls.IsPlayEnabled) ? 1 : 0.5;
                NextButton.Opacity = playbackControls.IsNextEnabled ? 1 : 0.5;
            }
            else
            {
                PreviousButton.IsHitTestVisible = false;
                PlayPauseButton.IsHitTestVisible = false;
                NextButton.IsHitTestVisible = false;

                PreviousButton.Opacity = 0.5;
                NextButton.Opacity = 0.5;
                PlayPauseButton.Opacity = 0.5;
            }
        });

        Dispatcher.Invoke(() =>
        {
            string newTitle = !string.IsNullOrEmpty(title) ? title : "-";
            string newArtist = artist ?? string.Empty;

            if (_actualTitle != newTitle || _actualArtist != newArtist)
            {
                // changed info
                if (SettingsManager.Current.TaskbarWidgetAnimated)
                {
                    AnimateEntrance();
                }

                _actualTitle = newTitle;
                _actualArtist = newArtist;

                SongArtist.Opacity = 0.5;

                _timelinePosition = TimeSpan.Zero;
                _timelineDuration = TimeSpan.Zero;
                SongTitle.Text = _actualTitle;
                SongArtist.Text = _actualArtist;
            }

            // Update tooltip with song info and the active app volume
            _songInfoTooltip = string.Empty;
            _songInfoTooltip += !string.IsNullOrEmpty(title) ? title : string.Empty;
            _songInfoTooltip += !string.IsNullOrEmpty(artist) ? "\n\n" + artist : string.Empty;
            _appVolume = _mainWindow?.GetActiveMediaAppVolume();
            UpdateSongInfoTooltip();

            if (SettingsManager.Current.TaskbarWidgetControlsEnabled)
            {
                PlayPauseButton.Icon = _isPaused ? new SymbolIcon(SymbolRegular.Play24, filled: true) : new SymbolIcon(SymbolRegular.Pause24, filled: true);
            }

            // change color of icon
            SolidColorBrush brush = BitmapHelper.SavedDominantColors.Count > 0 ?
                BitmapHelper.SavedDominantColors.Last()
                : (SolidColorBrush)Application.Current.TryFindResource("MicaWPF.Brushes.SystemAccentColorTertiary");
            SongImagePlaceholder.Foreground = brush;
            UpdateCoverProgressColor();

            _songTextCover = icon;
            ApplySongTextColor();

            if (icon != null)
            {
                if (_isPaused && SettingsManager.Current.TaskbarWidgetShowPauseOverlay)
                { // show pause icon overlay
                    SongImagePlaceholder.Symbol = SymbolRegular.Pause24;
                    SongImagePlaceholder.Visibility = Visibility.Visible;
                    SongImage.Opacity = 0.4;
                }
                else
                {
                    SongImagePlaceholder.Visibility = Visibility.Collapsed;
                    SongImage.Opacity = 1;
                }
                _songCover.Source = icon;
                BackgroundImage.Source = icon;
                SongImageBorder.Margin = new Thickness(0, 0, 0, 0); // align image better when cover is present
            }
            else
            {
                SongImagePlaceholder.Symbol = SymbolRegular.MusicNote220;
                SongImagePlaceholder.Visibility = Visibility.Visible;
                _songCover.Source = null;
                BackgroundImage.Source = null;
            }

            bool showMediaPlayerIcon = SettingsManager.Current.TaskbarWidgetShowMediaPlayerIcon
                && icon != null
                && mediaPlayerIcon != null;
            MediaPlayerIconImage.Source = showMediaPlayerIcon ? mediaPlayerIcon : null;
            MediaPlayerIconImage.Visibility = showMediaPlayerIcon ? Visibility.Visible : Visibility.Collapsed;
            UpdateAlbumArtCutoutMask(showMediaPlayerIcon);
            UpdateCoverSpin(); // fork: spins while playing, holds its angle while paused

            SongTitle.Visibility = Visibility.Visible;
            SongArtistContainer.Visibility = !_isSmallTaskbar && !_isVertical && !string.IsNullOrEmpty(_actualArtist)
                ? Visibility.Visible
                : Visibility.Collapsed;
            SongInfoStackPanel.Visibility = _isVertical ? Visibility.Collapsed : Visibility.Visible;
            BackgroundImage.Visibility = SettingsManager.Current.TaskbarWidgetBackgroundBlur ? Visibility.Visible : Visibility.Collapsed;

            // on top of XAML visibility binding (XAML binding only hides when disabled in settings)
            ControlsStackPanel.Visibility = SettingsManager.Current.TaskbarWidgetControlsEnabled
                ? Visibility.Visible
                : Visibility.Collapsed;

            UpdateSeekbarPresentation();

            Visibility = Visibility.Visible;
        });
    }

    public void RefreshAppVolumeTooltip()
    {
        Dispatcher.Invoke(() =>
        {
            _appVolume = _mainWindow?.GetActiveMediaAppVolume();
            UpdateSongInfoTooltip();
        });
    }

    private void UpdateSongInfoTooltip()
    {
        SongInfoStackPanel.ToolTip = _songInfoTooltip;
        if (_appVolume is float appVolume)
            SongInfoStackPanel.ToolTip += $" ({appVolume:P0})";
    }

    private async void AnimateEntrance()
    {
        try
        {
            // Only the song text changes on a new track, so only the text animates; the
            // buttons stay put instead of blinking along with it.
            FluentFlyoutWPF.Classes.SongChangeAnimation.Play(SongInfoStackPanel, enabled: true);
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Taskbar Widget error during entrance animation");
        }
    }

    // event handlers for media control buttons
    private async void Previous_Click(object sender, RoutedEventArgs e)
    {
        if (_mainWindow == null) return;
        await _mainWindow.TrySkipPreviousAsync();
    }

    private async void PlayPause_Click(object sender, RoutedEventArgs e)
    {
        if (_mainWindow == null) return;
        await _mainWindow.TryTogglePlayPauseAsync();
    }

    private async void Next_Click(object sender, RoutedEventArgs e)
    {
        if (_mainWindow == null) return;
        await _mainWindow.TrySkipNextAsync();
    }

    // Event handlers for context menu items
    private async void ContextMenuMediaPlayer_Click(object sender, RoutedEventArgs e)
    {
        if (_mainWindow == null) return;

        _ = _mainWindow.TryOpenMediaPlayerAsync();
    }

    /// <summary>
    /// Fork: the right-click menu opens beside the widget instead of at the mouse, so it never covers it:
    /// away from the media flyout when attached to it, otherwise below a horizontal widget (above it
    /// when there is no room) and on the open side of a vertical one.
    /// </summary>
    private void WidgetGrid_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not FrameworkElement owner || Window.GetWindow(this) is not Window window)
            return;

        // The right-button press closed the menu (see WidgetGrid_PreviewMouseRightButtonDown): this release
        // must not open it again.
        if (Environment.TickCount64 - _menuClosedByRightClickAt < MenuReopenBlockMs)
        {
            _menuClosedByRightClickAt = 0;
            e.Handled = true;
            return;
        }

        Rect widget;
        try
        {
            // the widget may be rotated (vertical): its bounds as drawn in the window
            widget = MainBorder.TransformToAncestor(window).TransformBounds(new Rect(MainBorder.RenderSize));
        }
        catch (InvalidOperationException)
        {
            return; // not connected to the window: keep the default placement
        }
        widget.Inflate(6, 6); // a small gap between the widget and the menu

        System.Windows.Controls.Primitives.PlacementMode placement = AttachedSide switch
        {
            "top" => System.Windows.Controls.Primitives.PlacementMode.Top,
            "bottom" => System.Windows.Controls.Primitives.PlacementMode.Bottom,
            "left" => System.Windows.Controls.Primitives.PlacementMode.Left,
            "right" => System.Windows.Controls.Primitives.PlacementMode.Right,
            _ when _isVertical => _isFlipped
                ? System.Windows.Controls.Primitives.PlacementMode.Left
                : System.Windows.Controls.Primitives.PlacementMode.Right,
            _ => System.Windows.Controls.Primitives.PlacementMode.Bottom, // flips above when there is no room
        };

        ContextMenuService.SetPlacementTarget(owner, window);
        ContextMenuService.SetPlacementRectangle(owner, widget);
        ContextMenuService.SetPlacement(owner, placement);
    }

    // Measured 12-08: a right-click is held 50-150 ms, so 1 s safely covers the press-to-release time.
    private const int MenuReopenBlockMs = 1000;
    private long _menuClosedByRightClickAt;

    /// <summary>
    /// A right-click while the menu is shown closes it. The menu's own IsOpen cannot tell: the widget's
    /// window is never activated, so the menu loses the mouse capture right after it opens and WPF
    /// already reports it closed while it is still on screen (measured 12-08, no Closed event).
    /// IsVisible is the reliable signal. The popup's IsOpen is bound to the menu's, so it is only
    /// changed with SetCurrentValue: a local value replaces the binding and the menu never shows again.
    /// </summary>
    private void WidgetGrid_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!WidgetContextMenu.IsVisible)
            return;

        _menuClosedByRightClickAt = Environment.TickCount64;
        WidgetContextMenu.SetCurrentValue(ContextMenu.IsOpenProperty, false);
        (WidgetContextMenu.Parent as System.Windows.Controls.Primitives.Popup)?.SetCurrentValue(System.Windows.Controls.Primitives.Popup.IsOpenProperty, false);
        e.Handled = true;
    }

    private void TaskbarContextMenu_Opened(object sender, RoutedEventArgs e)
    {
        _mainWindow?.PopulateSessionSwitcherMenu(ContextMenuSessionSwitcher);
    }

    private void ContextMenuSettings_Click(object sender, RoutedEventArgs e)
    {
        SettingsWindow.ShowInstance();
    }
}