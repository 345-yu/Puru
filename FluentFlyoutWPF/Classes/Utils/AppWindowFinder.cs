// Copyright (c) 2024-2026 The FluentFlyout Authors
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using System.Runtime.InteropServices;
using static FluentFlyout.Classes.NativeMethods;

namespace FluentFlyout.Classes.Utils;

/// <summary>
/// Fork: finds a window by its AppUserModelID. An installed web app (e.g. YouTube Music installed from
/// Chrome) plays in its own browser window, not in a tab; its media session's id (e.g.
/// "Chrome._crx_...") is the AppUserModelID Windows has on that window.
/// </summary>
internal static class AppWindowFinder
{
    // PKEY_AppUserModel_ID
    private static readonly Guid AppUserModelFormatId = new("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3");
    private const uint AppUserModelIdPid = 5;
    private const ushort VT_LPWSTR = 31;

    /// <summary>The visible top-level window of the named process(es) with this AppUserModelID, or zero.</summary>
    public static IntPtr Find(string processName, string appUserModelId)
    {
        var processIds = new HashSet<uint>();
        foreach (var process in Process.GetProcessesByName(processName))
        {
            processIds.Add((uint)process.Id);
            process.Dispose();
        }
        if (processIds.Count == 0)
            return IntPtr.Zero;

        IntPtr found = IntPtr.Zero;
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd) || GetWindowProcessId(hwnd, out uint pid) == 0 || !processIds.Contains(pid))
                return true;
            if (!string.Equals(GetAppUserModelId(hwnd), appUserModelId, StringComparison.OrdinalIgnoreCase))
                return true;
            found = hwnd;
            return false;
        }, IntPtr.Zero);
        return found;
    }

    public static string? GetAppUserModelId(IntPtr hwnd)
    {
        Guid iid = typeof(IPropertyStore).GUID;
        if (SHGetPropertyStoreForWindow(hwnd, ref iid, out IPropertyStore? store) != 0 || store == null)
            return null;
        try
        {
            var key = new PropertyKey { FormatId = AppUserModelFormatId, PropertyId = AppUserModelIdPid };
            if (store.GetValue(ref key, out PropVariant value) != 0)
                return null;
            try
            {
                return value.Type == VT_LPWSTR ? Marshal.PtrToStringUni(value.Pointer) : null;
            }
            finally
            {
                PropVariantClear(ref value);
            }
        }
        finally
        {
            Marshal.ReleaseComObject(store);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey
    {
        public Guid FormatId;
        public uint PropertyId;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public IntPtr Pointer;
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
        [PreserveSig] int SetValue(ref PropertyKey key, ref PropVariant value);
        [PreserveSig] int Commit();
    }

    [DllImport("shell32.dll")]
    private static extern int SHGetPropertyStoreForWindow(IntPtr hwnd, ref Guid iid, out IPropertyStore? store);

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant value);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hwnd);
}
