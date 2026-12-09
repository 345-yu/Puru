// Copyright (c) 2024-2026 The FluentFlyout Authors
// SPDX-License-Identifier: GPL-3.0-or-later

using Microsoft.Win32;
using System.IO;

namespace FluentFlyoutWPF.Classes;

/// <summary>
/// The name this personal build runs under (Puru), and the FluentFlyout names it replaces.
/// Everything that names the app on disk, in the registry or in kernel objects reads it from here.
/// </summary>
public static class AppIdentity
{
    public const string Name = "Puru";
    public const string LegacyName = "FluentFlyout";

    public const string SingleInstanceMutexName = Name;
    public const string OpenSettingsEventName = Name + "_OpenSettings";
    public const string RunValueName = Name;

    public const string RepoUrl = "https://github.com/345-yu/Puru";
    public const string UpstreamRepoUrl = "https://github.com/unchihugo/FluentFlyout";

    private const string RunKeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";

    private static readonly string[] LegacyFiles =
    [
        "settings.xml",
        "settings.xml.bak",
        "standalone-widget.txt",
        "media-flyout-position.txt",
    ];

    public static string DataFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), Name);

    public static string LegacyDataFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), LegacyName);

    public static string DataPath(params string[] parts) =>
        Path.Combine([DataFolder, .. parts]);

    /// <summary>
    /// On the first run as Puru, copies the FluentFlyout settings and widget positions
    /// into the Puru folder. The FluentFlyout folder is left as it is. Runs before logging
    /// starts, so it reports nothing and never throws.
    /// </summary>
    public static void MigrateLegacyData()
    {
        try
        {
            if (File.Exists(DataPath("settings.xml")))
                return;

            string legacy = LegacyDataFolder;
            if (!File.Exists(Path.Combine(legacy, "settings.xml")))
                return;

            Directory.CreateDirectory(DataFolder);
            foreach (string file in LegacyFiles)
            {
                string source = Path.Combine(legacy, file);
                string target = DataPath(file);
                if (File.Exists(source) && !File.Exists(target))
                    File.Copy(source, target);
            }
        }
        catch
        {
            // A failed copy only means Puru starts with default settings.
        }
    }

    /// <summary>
    /// Points the autostart entry at this exe under the Puru name, and drops a FluentFlyout entry
    /// that would start the old build too.
    /// </summary>
    public static void SetRunAtStartup(bool enable)
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKeyPath, true);
        if (key == null)
            return;

        if (key.GetValue(LegacyName) != null)
            key.DeleteValue(LegacyName, false);

        string? executablePath = Environment.ProcessPath;
        if (enable && executablePath != null)
            key.SetValue(RunValueName, executablePath);
        else if (!enable && key.GetValue(RunValueName) != null)
            key.DeleteValue(RunValueName, false);
    }
}
