// Copyright (c) 2024-2026 The FluentFlyout Authors
// SPDX-License-Identifier: GPL-3.0-or-later

using FluentFlyout.Classes.Settings;
using System.Runtime.InteropServices;
using System.Windows.Input;

namespace FluentFlyoutWPF.Classes;

/// <summary>
/// Fork: user-set global shortcuts for play/pause, previous and next track. A shortcut is written like
/// "Ctrl+Alt+Space": the modifiers Ctrl, Alt and Shift in that order, then a WPF <see cref="Key"/> name.
/// It needs Ctrl or Alt, so plain typing never fires it. An empty text means no shortcut.
/// </summary>
internal static class MediaHotkeys
{
    public enum Action { None, PlayPause, Previous, Next }

    /// <summary>Set while a settings box records a shortcut: the keys then reach the box instead.</summary>
    public static bool IsRecording { get; set; }

    private static readonly Dictionary<string, (ModifierKeys modifiers, int vk)?> _parsed = [];

    /// <summary>The action whose shortcut is this key with exactly these modifiers, if any.</summary>
    public static Action Match(int vk, ModifierKeys modifiers)
    {
        var s = SettingsManager.Current;
        if (!s.MediaHotkeysEnabled || IsRecording)
            return Action.None;
        if (Is(s.MediaHotkeyPlayPause, vk, modifiers)) return Action.PlayPause;
        if (Is(s.MediaHotkeyPrevious, vk, modifiers)) return Action.Previous;
        if (Is(s.MediaHotkeyNext, vk, modifiers)) return Action.Next;
        return Action.None;
    }

    private static bool Is(string? shortcut, int vk, ModifierKeys modifiers)
        => Parse(shortcut) is { } p && p.vk == vk && p.modifiers == modifiers;

    /// <summary>The modifiers and virtual-key code of a shortcut text, or null if it is empty or invalid.</summary>
    public static (ModifierKeys modifiers, int vk)? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        if (_parsed.TryGetValue(text, out var cached))
            return cached;

        (ModifierKeys, int)? result = null;
        var parts = text.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var modifiers = ModifierKeys.None;
        bool valid = parts.Length >= 2;
        for (int i = 0; valid && i < parts.Length - 1; i++)
        {
            switch (parts[i].ToLowerInvariant())
            {
                case "ctrl": modifiers |= ModifierKeys.Control; break;
                case "alt": modifiers |= ModifierKeys.Alt; break;
                case "shift": modifiers |= ModifierKeys.Shift; break;
                default: valid = false; break;
            }
        }
        if (valid && (modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) != 0
            && Enum.TryParse(parts[^1], ignoreCase: true, out Key key) && !IsModifierKey(key))
        {
            int vk = KeyInterop.VirtualKeyFromKey(key);
            if (vk != 0)
                result = (modifiers, vk);
        }

        _parsed[text] = result;
        return result;
    }

    /// <summary>The shortcut text for a key press, or null if it is not a valid shortcut (needs Ctrl or Alt).</summary>
    public static string? Format(ModifierKeys modifiers, Key key)
    {
        if (IsModifierKey(key) || (modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) == 0
            || (modifiers & ModifierKeys.Windows) != 0)
            return null;

        var parts = new List<string>();
        if (modifiers.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (modifiers.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (modifiers.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        parts.Add(key.ToString());
        return string.Join("+", parts);
    }

    public static bool IsModifierKey(Key key) => key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
        or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin or Key.System;

    /// <summary>The modifiers held now, read in the keyboard hook (where WPF's keyboard state lags).</summary>
    public static ModifierKeys CurrentModifiers()
    {
        var m = ModifierKeys.None;
        if ((GetAsyncKeyState(0x11) & 0x8000) != 0) m |= ModifierKeys.Control;
        if ((GetAsyncKeyState(0x12) & 0x8000) != 0) m |= ModifierKeys.Alt;
        if ((GetAsyncKeyState(0x10) & 0x8000) != 0) m |= ModifierKeys.Shift;
        if ((GetAsyncKeyState(0x5B) & 0x8000) != 0 || (GetAsyncKeyState(0x5C) & 0x8000) != 0) m |= ModifierKeys.Windows;
        return m;
    }

    /// <summary>
    /// After swallowing a key pressed with Alt but not Ctrl, the app in front would see Alt pressed and
    /// released on its own and open its menu bar. A press of an unassigned key in between prevents that.
    /// </summary>
    public static void MaskAltRelease(ModifierKeys modifiers)
    {
        if (modifiers.HasFlag(ModifierKeys.Alt) && !modifiers.HasFlag(ModifierKeys.Control))
        {
            keybd_event(0xE8, 0, 0, 0);
            keybd_event(0xE8, 0, KEYEVENTF_KEYUP, 0);
        }
    }

    private const uint KEYEVENTF_KEYUP = 0x0002;

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte vk, byte scan, uint flags, nuint extraInfo);
}
