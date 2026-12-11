using System;

namespace MovieTime.App.Common;

/// <summary>
/// Hides the mouse cursor through the system display counter while one playback view owns the hide.
/// The display counter is independent of the cursor shape, so Windows or WinUI setting a new shape
/// cannot make the cursor visible again while the playback HUD is hidden.
/// </summary>
internal sealed class PlaybackCursorCoordinator<TOwner> where TOwner : class
{
    private readonly Action<bool> _setCursorVisible;
    private TOwner? _owner;
    private bool _isHidden;

    public PlaybackCursorCoordinator(Action<bool> setCursorVisible)
    {
        _setCursorVisible = setCursorVisible ?? throw new ArgumentNullException(nameof(setCursorVisible));
    }

    public void Hide(TOwner owner)
    {
        if (!_isHidden)
        {
            _setCursorVisible(false);
            _isHidden = true;
        }

        // Only the current owner may reveal the cursor, so a window that stopped owning the hide cannot restore it early.
        _owner = owner;
    }

    public void Restore(TOwner owner)
    {
        if (!ReferenceEquals(_owner, owner))
        {
            return;
        }

        if (_isHidden)
        {
            _setCursorVisible(true);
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
