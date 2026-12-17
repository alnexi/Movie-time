using System;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace MovieTime.App.Services;

/// <summary>
/// Watches a floating mini player's window for display changes (a monitor added, removed, rearranged or a
/// resolution or DPI change) and tells its controller, so the window is pulled back onto a usable screen
/// immediately rather than waiting for the user to move it.
/// </summary>
/// <remarks>
/// Installed only while the mini player is floating and removed when it returns to the normal player, so no
/// window subclass outlives mini mode. The native message runs on the window's own thread, so the callback
/// raises a plain event that the controller handles synchronously.
/// </remarks>
internal sealed class DisplayChangeHook : IDisposable
{
    private const uint WmDisplayChange = 0x007E;
    private const uint WmDpiChanged = 0x02E0;
    private static readonly IntPtr SubclassId = new(2);
    private static readonly SubclassProcedure SubclassProcedureCallback = OnWindowMessage;

    private readonly IntPtr _windowHandle;
    private readonly Action _displayChanged;
    private GCHandle _referenceHandle;
    private bool _isInstalled;
    private bool _isDisposed;

    public DisplayChangeHook(IntPtr windowHandle, Action displayChanged, Microsoft.Extensions.Logging.ILogger? logger = null)
    {
        if (windowHandle == IntPtr.Zero)
        {
            throw new ArgumentException("A valid mini player window handle is required.", nameof(windowHandle));
        }

        _windowHandle = windowHandle;
        _displayChanged = displayChanged ?? throw new ArgumentNullException(nameof(displayChanged));
        _referenceHandle = GCHandle.Alloc(this);

        try
        {
            if (!SetWindowSubclass(_windowHandle, SubclassProcedureCallback, SubclassId, GCHandle.ToIntPtr(_referenceHandle)))
            {
                int error = Marshal.GetLastWin32Error();
                throw new Win32Exception(error, "Failed to watch for display changes for the mini player.");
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
        if (message == WmDisplayChange || message == WmDpiChanged)
        {
            try
            {
                var referenceHandle = GCHandle.FromIntPtr(referenceData);
                if (referenceHandle.Target is DisplayChangeHook hook && !hook._isDisposed)
                {
                    hook._displayChanged();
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