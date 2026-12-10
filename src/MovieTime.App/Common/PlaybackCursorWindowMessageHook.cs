using System;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace MovieTime.App.Common;

/// <summary>
/// Keeps a playback window's client-area cursor hidden when Windows or WinUI processes WM_SETCURSOR.
/// </summary>
internal sealed class PlaybackCursorWindowMessageHook : IDisposable
{
    private const uint WmSetCursor = 0x0020;
    private const short HtClient = 1;
    private static readonly IntPtr SubclassId = new(1);
    private static readonly SubclassProcedure SubclassProcedureCallback = OnWindowMessage;

    private readonly IntPtr _windowHandle;
    private readonly Func<bool> _reassertHiddenCursor;
    private GCHandle _referenceHandle;
    private bool _isInstalled;
    private bool _isDisposed;

    public PlaybackCursorWindowMessageHook(IntPtr windowHandle, Func<bool> reassertHiddenCursor)
    {
        if (windowHandle == IntPtr.Zero)
        {
            throw new ArgumentException("A valid playback window handle is required.", nameof(windowHandle));
        }

        _windowHandle = windowHandle;
        _reassertHiddenCursor = reassertHiddenCursor ?? throw new ArgumentNullException(nameof(reassertHiddenCursor));
        _referenceHandle = GCHandle.Alloc(this);
        try
        {
            if (!SetWindowSubclass(_windowHandle, SubclassProcedureCallback, SubclassId, GCHandle.ToIntPtr(_referenceHandle)))
            {
                int error = Marshal.GetLastWin32Error();
                throw new Win32Exception(error, "Failed to install the playback cursor window-message hook.");
            }

            _isInstalled = true;
        }
        catch
        {
            _referenceHandle.Free();
            throw;
        }
    }

    public void Dispose()
    {
        if (_isDisposed)
        {
            return;
        }

        _isDisposed = true;
        if (_isInstalled && RemoveWindowSubclass(_windowHandle, SubclassProcedureCallback, SubclassId))
        {
            _isInstalled = false;
            _referenceHandle.Free();
        }
    }

    private static IntPtr OnWindowMessage(
        IntPtr windowHandle,
        uint message,
        IntPtr wParam,
        IntPtr lParam,
        IntPtr subclassId,
        IntPtr referenceData)
    {
        if (message == WmSetCursor && unchecked((short)(lParam.ToInt64() & 0xFFFF)) == HtClient)
        {
            try
            {
                var referenceHandle = GCHandle.FromIntPtr(referenceData);
                if (referenceHandle.Target is PlaybackCursorWindowMessageHook hook &&
                    !hook._isDisposed &&
                    hook._reassertHiddenCursor())
                {
                    return new IntPtr(1);
                }
            }
            catch
            {
                // Never allow a managed exception to cross the native window-procedure boundary.
            }
        }

        return DefSubclassProc(windowHandle, message, wParam, lParam);
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate IntPtr SubclassProcedure(
        IntPtr windowHandle,
        uint message,
        IntPtr wParam,
        IntPtr lParam,
        IntPtr subclassId,
        IntPtr referenceData);

    [DllImport("comctl32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowSubclass(
        IntPtr windowHandle,
        SubclassProcedure subclassProcedure,
        IntPtr subclassId,
        IntPtr referenceData);

    [DllImport("comctl32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveWindowSubclass(
        IntPtr windowHandle,
        SubclassProcedure subclassProcedure,
        IntPtr subclassId);

    [DllImport("comctl32.dll", ExactSpelling = true)]
    private static extern IntPtr DefSubclassProc(
        IntPtr windowHandle,
        uint message,
        IntPtr wParam,
        IntPtr lParam);
}
