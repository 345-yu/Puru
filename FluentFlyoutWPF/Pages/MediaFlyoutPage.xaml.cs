// Copyright (c) 2024-2026 The FluentFlyout Authors
// SPDX-License-Identifier: GPL-3.0-or-later

using FluentFlyout.Classes.Settings;
using FluentFlyoutWPF.Classes;
using System.Windows.Controls;
using System.Windows.Input;

namespace FluentFlyoutWPF.Pages;

public partial class MediaFlyoutPage : Page
{
    public MediaFlyoutPage()
    {
        InitializeComponent();
        DataContext = SettingsManager.Current;
    }

    private void AppFiltering_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        SettingsWindow.NavigateToPage(typeof(AppFilteringPage));
    }

    // fork: a shortcut box records the next key combination with Ctrl or Alt; Backspace or Delete
    // clears it, Esc leaves it as it was, Tab moves on. While a box has the focus, the shortcuts are off.
    private void HotkeyBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox box)
            return;

        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        ModifierKeys modifiers = Keyboard.Modifiers;
        if (key == Key.Tab && modifiers is ModifierKeys.None or ModifierKeys.Shift)
            return; // focus moves on

        e.Handled = true;
        if (modifiers == ModifierKeys.None && key == Key.Escape)
        {
            Keyboard.ClearFocus();
            return;
        }
        if (modifiers == ModifierKeys.None && key is Key.Back or Key.Delete)
        {
            box.Text = string.Empty;
            return;
        }
        if (MediaHotkeys.Format(modifiers, key) is string shortcut)
            box.Text = shortcut; // saved through the binding
    }

    private void HotkeyBox_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) => MediaHotkeys.IsRecording = true;

    private void HotkeyBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) => MediaHotkeys.IsRecording = false;
}