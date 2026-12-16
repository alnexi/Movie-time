using System;
using System.IO;
using MovieTime.Core.Playback;

namespace MovieTime.App.Common;

/// <summary>
/// A session-only Continue Watching bookmark for a video that is not in River's registered library.
/// For online media <see cref="Source"/> is the original address, never a resolved CDN URL.
/// </summary>
public sealed record ExternalPlaybackBookmark(string Source, bool IsOnline, string Title, long PositionMs)
{
    public override string ToString() => nameof(ExternalPlaybackBookmark);

    public static ExternalPlaybackBookmark? TryCreate(
        string source,
        bool isOnline,
        string title,
        long positionMs,
        long durationMs,
        bool seekable,
        int libraryMediaId,
        PlayerState state)
    {
        if (libraryMediaId > 0 || !seekable || string.IsNullOrWhiteSpace(source) || durationMs <= 0)
        {
            return null;
        }

        if (positionMs <= 1_000 || positionMs >= durationMs - 1_500 || positionMs >= (long)(durationMs * 0.92))
        {
            return null;
        }

        if (state is not (PlayerState.Playing or PlayerState.Paused or PlayerState.Buffering))
        {
            return null;
        }

        return new ExternalPlaybackBookmark(source.Trim(), isOnline, string.IsNullOrWhiteSpace(title) ? Path.GetFileNameWithoutExtension(source) : title, positionMs);
    }
}

/// <summary>
/// Holds at most one external Continue Watching bookmark and raises <see cref="Changed"/> whenever it changes.
/// Offering the same source replaces the previous entry, so closing one video repeatedly never accumulates duplicates.
/// </summary>
public sealed class ExternalPlaybackBookmarkStore
{
    private readonly object _gate = new();
    private ExternalPlaybackBookmark? _current;

    public ExternalPlaybackBookmark? Current
    {
        get { lock (_gate) return _current; }
    }

    public event Action? Changed;

    public void Offer(ExternalPlaybackBookmark bookmark)
    {
        ArgumentNullException.ThrowIfNull(bookmark);

        bool changed;
        lock (_gate)
        {
            changed = _current == null || !SameSource(_current, bookmark) || _current.PositionMs != bookmark.PositionMs || _current.Title != bookmark.Title;
            _current = bookmark;
        }

        if (changed) Changed?.Invoke();
    }

    public void Remove(string source, bool isOnline)
    {
        bool changed = false;
        lock (_gate)
        {
            if (_current != null && SameSource(_current.Source, _current.IsOnline, source, isOnline))
            {
                _current = null;
                changed = true;
            }
        }

        if (changed) Changed?.Invoke();
    }

    public bool MatchesCurrent(string source, bool isOnline)
    {
        lock (_gate)
        {
            return _current != null && SameSource(_current.Source, _current.IsOnline, source, isOnline);
        }
    }

    public void Clear()
    {
        bool changed;
        lock (_gate)
        {
            changed = _current != null;
            _current = null;
        }

        if (changed) Changed?.Invoke();
    }

    private static bool SameSource(ExternalPlaybackBookmark bookmark, ExternalPlaybackBookmark other) =>
        SameSource(bookmark.Source, bookmark.IsOnline, other.Source, other.IsOnline);

    private static bool SameSource(string leftSource, bool leftOnline, string rightSource, bool rightOnline)
    {
        if (leftOnline != rightOnline) return false;
        return string.Equals(Key(leftSource, leftOnline), Key(rightSource, rightOnline), StringComparison.Ordinal);
    }

    private static string Key(string source, bool isOnline)
    {
        var trimmed = source.Trim();
        if (isOnline) return trimmed;
        try
        {
            return Path.GetFullPath(trimmed).ToLowerInvariant();
        }
        catch
        {
            return trimmed.ToLowerInvariant();
        }
    }
}
