using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace MovieTime.App.Common;

/// <summary>
/// Tracks one playback window per normalized media path.
/// </summary>
public sealed class PlaybackWindowRegistry<TWindow> where TWindow : class
{
    private readonly Dictionary<string, TWindow> _windows = new(StringComparer.OrdinalIgnoreCase);

    public int Count => _windows.Count;

    public bool TryAdd(string filePath, TWindow window)
    {
        ArgumentNullException.ThrowIfNull(window);
        return _windows.TryAdd(NormalizePath(filePath), window);
    }

    public bool TryGet(string filePath, out TWindow? window)
    {
        return _windows.TryGetValue(NormalizePath(filePath), out window);
    }

    public bool Remove(string filePath, TWindow window)
    {
        var key = NormalizePath(filePath);
        return _windows.TryGetValue(key, out var current)
            && ReferenceEquals(current, window)
            && _windows.Remove(key);
    }

    public IReadOnlyList<TWindow> Snapshot() => _windows.Values.ToArray();

    public static bool PathsEqual(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
        {
            return false;
        }

        return string.Equals(NormalizePath(left), NormalizePath(right), StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizePath(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return string.Empty;
        }

        var trimmedPath = filePath.Trim();
        try
        {
            return Path.GetFullPath(trimmedPath);
        }
        catch
        {
            return trimmedPath;
        }
    }
}
