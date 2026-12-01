using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace MovieTime.Core.Updates;

/// <summary>
/// Formats GitHub Markdown release notes into clean plain text suitable for WinUI 3 display.
/// </summary>
public static partial class ReleaseNotesFormatter
{
    public static string FormatForDisplay(string? rawMarkdown)
    {
        if (string.IsNullOrWhiteSpace(rawMarkdown))
        {
            return "No release notes were provided for this version.";
        }

        var lines = rawMarkdown.Replace("\r\n", "\n").Split('\n');
        var sb = new StringBuilder();
        bool lastWasBlank = false;

        foreach (var rawLine in lines)
        {
            var trimmed = rawLine.Trim();

            // Skip markdown horizontal rules and raw markdown checksum tables cleanly
            if (trimmed is "---" or "***" || trimmed.StartsWith("| :--", StringComparison.Ordinal) || trimmed.StartsWith("|---", StringComparison.Ordinal))
            {
                continue;
            }

            if (string.IsNullOrEmpty(trimmed))
            {
                if (!lastWasBlank && sb.Length > 0)
                {
                    sb.AppendLine();
                    lastWasBlank = true;
                }
                continue;
            }

            lastWasBlank = false;

            // Convert headings
            if (trimmed.StartsWith('#'))
            {
                trimmed = trimmed.TrimStart('#', ' ');
            }
            // Convert markdown bullets to clean Unicode bullets
            else if (trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed.StartsWith("* ", StringComparison.Ordinal))
            {
                trimmed = "• " + trimmed[2..].TrimStart();
            }

            // Strip markdown inline bold/code markers and convert [text](url) -> text
            trimmed = LinkRegex().Replace(trimmed, "$1");
            trimmed = trimmed.Replace("**", string.Empty).Replace("`", string.Empty);

            sb.AppendLine(trimmed);
        }

        var result = sb.ToString().Trim();
        return string.IsNullOrEmpty(result)
            ? "No release notes were provided for this version."
            : result;
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes < 0) return "Unknown size";
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024L * 1024L * 1024L) return $"{bytes / (1024.0 * 1024.0):F1} MB";
        return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
    }

    public static string FormatSpeed(double bytesPerSecond)
    {
        if (bytesPerSecond <= 0) return "Calculating...";
        if (bytesPerSecond < 1024) return $"{bytesPerSecond:F0} B/s";
        if (bytesPerSecond < 1024 * 1024) return $"{bytesPerSecond / 1024.0:F1} KB/s";
        return $"{bytesPerSecond / (1024.0 * 1024.0):F1} MB/s";
    }

    public static string FormatRemainingTime(TimeSpan? remaining)
    {
        if (!remaining.HasValue) return string.Empty;
        var ts = remaining.Value;
        if (ts.TotalSeconds < 2) return "Almost done...";
        if (ts.TotalMinutes < 1) return $"~{(int)Math.Ceiling(ts.TotalSeconds)}s remaining";
        if (ts.TotalHours < 1) return $"~{(int)ts.TotalMinutes}m {ts.Seconds}s remaining";
        return $"~{(int)ts.TotalHours}h {ts.Minutes}m remaining";
    }

    [GeneratedRegex(@"\[([^\]]+)\]\([^)]+\)")]
    private static partial Regex LinkRegex();
}
