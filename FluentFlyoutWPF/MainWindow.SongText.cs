// Copyright (c) 2024-2026 The FluentFlyout Authors
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Windows.Media;
using System.Windows.Media.Imaging;
using Windows.Media.Control;

namespace FluentFlyoutWPF;

/// <summary>Fork: passes media updates to the taskbar widget and keeps the flyout's song text.</summary>
public partial class MainWindow
{
    private string _flyoutSongTitle = string.Empty;
    private string _flyoutSongArtist = string.Empty;

    /// <summary>Updates the taskbar widget. Callable from any thread, like TaskbarWindow.UpdateUi.</summary>
    private void UpdateTaskbarUi(string title, string artist, BitmapImage? icon,
        GlobalSystemMediaTransportControlsSessionPlaybackStatus? playbackStatus,
        GlobalSystemMediaTransportControlsSessionPlaybackControls? playbackControls = null, ImageSource? mediaPlayerIcon = null)
    {
        taskbarWindow?.UpdateUi(title, artist, icon, playbackStatus, playbackControls, mediaPlayerIcon);
    }

    /// <summary>Sets the flyout's title and artist (from a media update).</summary>
    private void SetFlyoutSongText(string title, string artist)
    {
        _flyoutSongTitle = title;
        _flyoutSongArtist = artist;
        SongTitle.Text = title;
        SongArtist.Text = artist;
        SongArtist.Opacity = 0.5;
    }
}
