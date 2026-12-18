using System;
using System.Runtime.InteropServices;

namespace MovieTime.App.Services;

/// <summary>
/// Applies native window corner rounding, so the Floating Mini Player has the same soft, premium edge as
/// the rest of River instead of a hard rectangular frame.
/// </summary>
internal static class MiniPlayerWindowChrome
{
    /// <summary>
    /// Corner radius of the floating mini player in device-independent pixels. The video is clipped to
    /// this same radius, so no square video corner shows inside the rounded window.
    /// </summary>
    public const double CornerRadiusDip = 8.0;

    // 1 = DWMWCP_DONOTROUND (restore the default square corners),
    // 2 = DWMWCP_ROUND, 3 = DWMWCP_ROUNDSMALL.
    private const int DwmWindowCornerPreferenceDoNotRound = 1;
    private const int DwmWindowCornerPreferenceRound = 2;
    private const int DwmWindowAttributeWindowCornerPreference = 33;

    /// <summary>First Windows 11 build, where DWM rounds top-level window corners itself.</summary>
    private const int FirstWindows11Build = 22000;

    /// <summary>
    /// Rounds the window's corners. On Windows 11 the DWM corner preference does it (including the
    /// window's content); older Windows builds apply a rounded window region as well, because DWM does
    /// not round corners there. Best effort: unsupported attributes are simply ignored.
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

    /// <summary>
    /// On Windows builds without DWM corner rounding (Windows 10), clips the window itself to a rounded
    /// rectangle, so the video and the window share the same rounded outline. The system owns the region
    /// after a successful call, so it must not be deleted here.
    /// </summary>
    public static void ApplyRoundedRegion(IntPtr windowHandle, int pixelWidth, int pixelHeight, double dpiScale)
    {
        if (windowHandle == IntPtr.Zero || pixelWidth <= 0 || pixelHeight <= 0 || !IsWindows10OrOlder())
        {
            return;
        }

        try
        {
            var scale = dpiScale > 0 ? dpiScale : 1.0;
            var radius = Math.Max(1, (int)Math.Round(CornerRadiusDip * scale));
            var region = CreateRoundRectRgn(0, 0, pixelWidth + 1, pixelHeight + 1, radius * 2, radius * 2);
            if (region == IntPtr.Zero)
            {
                return;
            }

            if (SetWindowRgn(windowHandle, region, true) == 0)
            {
                DeleteObject(region);
            }
        }
        catch
        {
            // Window regions are optional polish; the window stays usable without one.
        }
    }

    private static bool IsWindows10OrOlder()
    {
        try
        {
            return Environment.OSVersion.Version.Build < FirstWindows11Build;
        }
        catch
        {
            return false;
        }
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

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern IntPtr CreateRoundRectRgn(int left, int top, int right, int bottom, int ellipseWidth, int ellipseHeight);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int SetWindowRgn(IntPtr windowHandle, IntPtr region, [MarshalAs(UnmanagedType.Bool)] bool redraw);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr gdiObject);
}
