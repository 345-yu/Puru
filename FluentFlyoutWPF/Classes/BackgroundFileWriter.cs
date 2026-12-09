// Copyright (c) 2024-2026 The FluentFlyout Authors
// SPDX-License-Identifier: GPL-3.0-or-later

using System.IO;

namespace FluentFlyoutWPF.Classes;

/// <summary>
/// Fork change: writes small state files (dragged positions) off the UI thread, so a save at the moment
/// an animation starts cannot delay its first frames. Writes to the same file are coalesced: whatever text
/// is latest when the write runs is what ends up in the file.
/// </summary>
internal static class BackgroundFileWriter
{
    private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();
    private static readonly Dictionary<string, string> Pending = [];
    private static readonly object PendingGate = new();
    private static readonly object WriteGate = new();

    public static void Write(string path, string text)
    {
        lock (PendingGate)
        {
            bool alreadyScheduled = Pending.ContainsKey(path);
            Pending[path] = text;
            if (alreadyScheduled)
                return;
        }
        Task.Run(() => Flush(path));
    }

    private static void Flush(string path)
    {
        // Take the text under the write lock, so a later write can never be overtaken by an earlier one
        lock (WriteGate)
        {
            string? text;
            lock (PendingGate)
            {
                if (!Pending.Remove(path, out text))
                    return;
            }

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, text);
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "Could not save {Path}", path);
            }
        }
    }
}
