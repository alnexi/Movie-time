using System;

namespace MovieTime.App.Common;

/// <summary>
/// Coordinates the shared native cursor state across playback views.
/// </summary>
internal sealed class PlaybackCursorCoordinator<TOwner> where TOwner : class
{
    private readonly Func<IntPtr, IntPtr> _setCursor;
    private readonly Func<IntPtr> _loadFallbackCursor;
    private TOwner? _owner;
    private bool _isHidden;
    private IntPtr _cursorBeforeHidden;

    public PlaybackCursorCoordinator(
        Func<IntPtr, IntPtr> setCursor,
        Func<IntPtr> loadFallbackCursor)
    {
        _setCursor = setCursor;
        _loadFallbackCursor = loadFallbackCursor;
    }

    public void Hide(TOwner owner)
    {
        if (ReferenceEquals(_owner, owner))
        {
            return;
        }

        if (!_isHidden)
        {
            IntPtr fallbackCursor = _loadFallbackCursor();
            if (fallbackCursor == IntPtr.Zero)
            {
                return;
            }

            _cursorBeforeHidden = _setCursor(IntPtr.Zero);
            if (_cursorBeforeHidden == IntPtr.Zero)
            {
                _cursorBeforeHidden = fallbackCursor;
            }
            _isHidden = true;
        }

        // SetCursor affects the current UI thread's windows, so only the current owner may restore it.
        _owner = owner;
    }

    public bool ReassertHidden(TOwner owner)
    {
        if (!_isHidden || !ReferenceEquals(_owner, owner))
        {
            return false;
        }

        _setCursor(IntPtr.Zero);
        return true;
    }

    public void Restore(TOwner owner)
    {
        if (!ReferenceEquals(_owner, owner))
        {
            return;
        }

        if (_isHidden)
        {
            if (_cursorBeforeHidden != IntPtr.Zero)
            {
                _setCursor(_cursorBeforeHidden);
            }

            _cursorBeforeHidden = IntPtr.Zero;
            _isHidden = false;
        }

        _owner = null;
    }

    public void RestoreCurrent()
    {
        if (_owner is { } owner)
        {
            Restore(owner);
        }
    }
}
