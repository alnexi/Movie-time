using System;
using System.Runtime.InteropServices;

namespace MovieTime.App.Services;

/// <summary>
/// Applies native window corner rounding, so the Floating Mini Player has the same soft, premium edge as
/// the rest of River instead of a hard rectangular frame.
/// </summary>
internal static class MiniPlayerWindowChrome
{
    // 1 = DWMWCP_DONOTROUND (restore the default square corners),
    // 2 = DWMWCP_ROUND, 3 = DWMWCP_ROUNDSMALL.
    private const int DwmWindowCornerPreferenceDoNotRound = 1;
    private const int DwmWindowCornerPreferenceRound = 2;
    private const int DwmWindowAttributeWindowCornerPreference = 33;

    /// <summary>
    /// Rounds the window's corners. Best effort: older Windows builds ignore the attribute and simply keep
    /// their default corners.
    /// </summary>
    public static void ApplyRoundedCorners(IntPtr windowHandle)
    {
        SetCornerPreference(windowHandle, DwmWindowCornerPreferenceRound);
    }

    /// <summary>
    /// Restores the window's default corner treatment when it stops being a mini player.
    /// </summary>
    public static void ClearRoundedCorners(IntPtr windowHandle)
    {
        SetCornerPreference(windowHandle, DwmWindowCornerPreferenceDoNotRound);
    }

    private static void SetCornerPreference(IntPtr windowHandle, int preference)
    {
        if (windowHandle == IntPtr.Zero)
        {
            return;
        }

        try
        {
            var value = preference;
            DwmSetWindowAttribute(
                windowHandle,
                DwmWindowAttributeWindowCornerPreference,
                ref value,
                Marshal.SizeOf<int>());
        }
        catch
        {
            // DWM attributes are optional polish; a window without them still behaves correctly.
        }
    }

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmSetWindowAttribute(IntPtr windowHandle, int attribute, ref int value, int size);
}