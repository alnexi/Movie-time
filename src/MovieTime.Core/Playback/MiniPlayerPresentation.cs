using System;

namespace MovieTime.Core.Playback;

/// <summary>
/// Why the Floating Mini Player is being left, which decides whether the video returns to the
/// original playback window or ends with it.
/// </summary>
public enum MiniPlayerExitReason
{
    /// <summary>The user asked to restore (the Restore button, Shift+M, Escape or a double-click).</summary>
    RestoreRequested,

    /// <summary>The mini player window itself was closed (Alt+F4 or the taskbar).</summary>
    MiniPlayerClosed,

    /// <summary>The original playback window that owns the session is closing.</summary>
    OwnerClosing,

    /// <summary>The media reached its end while the mini player was presenting it.</summary>
    PlaybackEnded,

    /// <summary>Playback failed while the mini player was presenting it.</summary>
    PlaybackError,

    /// <summary>The application is shutting down.</summary>
    ApplicationShutdown
}

/// <summary>
/// What leaving mini mode does with the video presentation.
/// </summary>
public enum MiniPlayerExitOutcome
{
    /// <summary>The mini player was not active, so nothing is done.</summary>
    None,

    /// <summary>The video returns to the original playback window, which is still open and keeps playing.</summary>
    RestoreToOwner,

    /// <summary>The original playback window is closing or gone, so only the mini player window is closed.</summary>
    CloseMiniPlayerAndStop
}

/// <summary>
/// The state of one playback window's Floating Mini Player: whether its video is presented in the
/// separate mini player window, and whether the original playback window is still available to return
/// the video to.
/// </summary>
/// <remarks>
/// <para>
/// Pure state, so every transition — entering, restoring, closing either window, media ending,
/// playback errors, application shutdown and repeated toggles — is decided here and can be verified
/// without a native window. The window controller performs the window and surface work and asks this
/// type what the transition should do, so every playback window follows the same rules.
/// </para>
/// <para>
/// The original playback window is never closed by entering mini mode: it stays the owner of the
/// playback session, and only its presentation of the video moves to the mini player window.
/// </para>
/// </remarks>
public sealed class MiniPlayerPresentation
{
    private bool _isMiniPlayerActive;
    private bool _isOwnerClosed;

    /// <summary>True while the video is presented in the separate mini player window.</summary>
    public bool IsMiniPlayerActive => _isMiniPlayerActive;

    /// <summary>True while the original playback window is still open and can take the video back.</summary>
    public bool IsOwnerAvailable => !_isOwnerClosed;

    /// <summary>
    /// True when entering the mini player is allowed: the session is in its normal presentation and
    /// the original playback window is open. A repeated enter request is refused, so only one mini
    /// player window is ever created for a session.
    /// </summary>
    public bool CanEnter => !_isOwnerClosed && !_isMiniPlayerActive;

    /// <summary>
    /// Records that the mini player window is now presenting the video. Returns false when entering
    /// was not allowed, leaving the state untouched.
    /// </summary>
    public bool MarkEntered()
    {
        if (!CanEnter)
        {
            return false;
        }

        _isMiniPlayerActive = true;
        return true;
    }

    /// <summary>
    /// Decides what leaving mini mode should do for <paramref name="reason"/>. The video only returns
    /// to the original playback window while that window is still open; when the original window is
    /// closing, the mini player window closes and playback ends with the owner.
    /// </summary>
    public MiniPlayerExitOutcome DecideExit(MiniPlayerExitReason reason)
    {
        var ownerClosing = reason is MiniPlayerExitReason.OwnerClosing or MiniPlayerExitReason.ApplicationShutdown;

        if (!_isMiniPlayerActive)
        {
            if (ownerClosing)
            {
                _isOwnerClosed = true;
            }

            return MiniPlayerExitOutcome.None;
        }

        _isMiniPlayerActive = false;

        if (ownerClosing)
        {
            _isOwnerClosed = true;
        }

        return _isOwnerClosed
            ? MiniPlayerExitOutcome.CloseMiniPlayerAndStop
            : MiniPlayerExitOutcome.RestoreToOwner;
    }

    /// <summary>
    /// Marks the original playback window closed. Whatever happens to the mini player afterwards
    /// closes it instead of returning the video to a window that no longer exists.
    /// </summary>
    public void MarkOwnerClosed()
    {
        _isOwnerClosed = true;
        _isMiniPlayerActive = false;
    }
}
