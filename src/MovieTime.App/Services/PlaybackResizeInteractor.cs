using System;
using System.Runtime.InteropServices;
using MovieTime.Core.Playback;

namespace MovieTime.App.Services;

/// <summary>
/// Gives a borderless mini-player window its window behaviour: dragging it by the video, and resizing it
/// from its edges while preserving the video's aspect ratio.
/// </summary>
/// <remarks>
/// <para>
/// Dragging is handed to Windows through the non-client caption message, which gives the same smooth,
/// system-driven movement every other window has without polling the pointer or running a timer.
/// </para>
/// <para>
/// Resizing is done here rather than by the window manager, because the operating system would let the
/// window take any shape and the picture would then be letterboxed or stretched. The controller fits every
/// step to the video's aspect ratio and to the mini player's size limits.
/// </para>
/// <para>
/// Each playback window owns its own interactor, so one window's drag never affects another.
/// </para>
/// </remarks>
public sealed class PlaybackResizeInteractor : IDisposable
{
    private const int WmNcLButtonDown = 0x00A1;
    private const int HtCaption = 0x0002;

    private readonly IntPtr _windowHandle;
    private readonly MiniPlayerWindowController _controller;
    private readonly Func<double> _aspectRatioProvider;

    private MiniPlayerResizeEdge _activeEdge = MiniPlayerResizeEdge.None;
    private MiniPlayerBounds _startBounds;
    private int _startCursorX;
    private int _startCursorY;
    private bool _isResizing;
    private bool _isDisposed;

    public PlaybackResizeInteractor(
        IntPtr windowHandle,
        MiniPlayerWindowController controller,
        Func<double> aspectRatioProvider)
    {
        if (windowHandle == IntPtr.Zero)
        {
            throw new ArgumentException("A valid mini player window handle is required.", nameof(windowHandle));
        }

        _windowHandle = windowHandle;
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
        _aspectRatioProvider = aspectRatioProvider ?? throw new ArgumentNullException(nameof(aspectRatioProvider));
    }

    /// <summary>Which edge the pointer is currently over, so the view can show the matching cursor.</summary>
    public MiniPlayerResizeEdge ActiveEdge => _activeEdge;

    /// <summary>True while a resize drag is in progress.</summary>
    public bool IsResizing => _isResizing;

    /// <summary>
    /// Records which edge the pointer is over. Only the cursor changes; no window work is done here, so
    /// hovering over an edge costs nothing.
    /// </summary>
    public void SetActiveEdge(MiniPlayerResizeEdge edge)
    {
        if (_isResizing)
        {
            return;
        }

        _activeEdge = edge;
    }

    /// <summary>
    /// Starts a resize drag from <paramref name="edge"/>. The pointer's screen position is recorded, so
    /// every later step is computed from the drag's origin rather than accumulated, which keeps the resize
    /// stable even as the window moves underneath the pointer.
    /// </summary>
    public bool BeginResize(MiniPlayerResizeEdge edge)
    {
        if (_isDisposed || _isResizing || edge == MiniPlayerResizeEdge.None || !_controller.IsActive)
        {
            return false;
        }

        if (!TryGetCursorPosition(out var cursorX, out var cursorY))
        {
            return false;
        }

        _startBounds = _controller.CurrentBounds;
        if (_startBounds.IsEmpty)
        {
            return false;
        }

        _activeEdge = edge;
        _startCursorX = cursorX;
        _startCursorY = cursorY;
        _isResizing = true;
        return true;
    }

    /// <summary>
    /// Continues a resize drag to the pointer's current position. Returns the bounds that were applied.
    /// </summary>
    public MiniPlayerBounds UpdateResize()
    {
        if (_isDisposed || !_isResizing)
        {
            return _startBounds;
        }

        if (!TryGetCursorPosition(out var cursorX, out var cursorY))
        {
            return _startBounds;
        }

        return _controller.Resize(
            _startBounds,
            _activeEdge,
            cursorX - _startCursorX,
            cursorY - _startCursorY,
            _aspectRatioProvider());
    }

    /// <summary>Ends a resize drag. Safe to call when no drag is in progress.</summary>
    public void EndResize()
    {
        _isResizing = false;
        _activeEdge = MiniPlayerResizeEdge.None;
    }

    /// <summary>
    /// Starts a system-driven window drag, so the mini player can be moved by its video. The window
    /// manager owns the pointer until the user releases it, and nothing polls while that happens.
    /// </summary>
    public bool BeginDrag()
    {
        if (_isDisposed || _isResizing || !_controller.IsActive)
        {
            return false;
        }

        try
        {
            ReleaseCapture();
            SendMessage(_windowHandle, WmNcLButtonDown, (IntPtr)HtCaption, IntPtr.Zero);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        _isDisposed = true;
        _isResizing = false;
        _activeEdge = MiniPlayerResizeEdge.None;
    }

    private static bool TryGetCursorPosition(out int x, out int y)
    {
        if (GetCursorPos(out var point))
        {
            x = point.X;
            y = point.Y;
            return true;
        }

        x = 0;
        y = 0;
        return false;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint point);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr SendMessage(IntPtr windowHandle, int message, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }
}