using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace MovieTime.App.Common;

/// <summary>
/// Tracks one playback window per normalized media path or online URL.
/// </summary>
public sealed class PlaybackWindowRegistry<TWindow> where TWindow : class
{
    private readonly Dictionary<string, TWindow> _windows = new(MediaKeyComparer.Instance);

    public int Count => _windows.Count;

    public bool TryAdd(string filePath, TWindow window)
    {
        ArgumentNullException.ThrowIfNull(window);
        return _windows.TryAdd(NormalizeKey(filePath), window);
    }

    public bool TryGet(string filePath, out TWindow? window)
    {
        return _windows.TryGetValue(NormalizeKey(filePath), out window);
    }

    public bool Remove(string filePath, TWindow window)
    {
        var key = NormalizeKey(filePath);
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

        return MediaKeyComparer.Instance.Equals(NormalizeKey(left), NormalizeKey(right));
    }

    private static string NormalizeKey(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var trimmedValue = value.Trim();
        if (TryGetHttpUri(trimmedValue, out var uri))
        {
            return uri.AbsoluteUri;
        }

        try
        {
            return Path.GetFullPath(trimmedValue);
        }
        catch
        {
            return trimmedValue;
        }
    }

    private static bool TryGetHttpUri(string value, out Uri uri)
    {
        if (Uri.TryCreate(value, UriKind.Absolute, out var parsed)
            && (parsed.Scheme == Uri.UriSchemeHttp || parsed.Scheme == Uri.UriSchemeHttps))
        {
            uri = parsed;
            return true;
        }

        uri = null!;
        return false;
    }

    private sealed class MediaKeyComparer : IEqualityComparer<string>
    {
        public static MediaKeyComparer Instance { get; } = new();

        public bool Equals(string? left, string? right)
        {
            if (ReferenceEquals(left, right))
            {
                return true;
            }
            if (left == null || right == null)
            {
                return false;
            }

            bool leftIsUri = TryGetHttpUri(left, out var leftUri);
            bool rightIsUri = TryGetHttpUri(right, out var rightUri);
            if (leftIsUri || rightIsUri)
            {
                return leftIsUri && rightIsUri
                    && string.Equals(leftUri.AbsoluteUri, rightUri.AbsoluteUri, StringComparison.Ordinal);
            }

            return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
        }

        public int GetHashCode(string value)
        {
            return TryGetHttpUri(value, out var uri)
                ? StringComparer.Ordinal.GetHashCode(uri.AbsoluteUri)
                : StringComparer.OrdinalIgnoreCase.GetHashCode(value);
        }
    }
}
