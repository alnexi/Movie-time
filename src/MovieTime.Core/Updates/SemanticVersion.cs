using System;
using System.Text;

namespace MovieTime.Core.Updates;

/// <summary>
/// Semantic version parser and comparator compliant with SemVer 2.0.0 rules,
/// supporting optional 'v' prefix and tolerant 4-part Windows version strings.
/// </summary>
public sealed class SemanticVersion : IComparable<SemanticVersion>, IEquatable<SemanticVersion>
{
    public int Major { get; }
    public int Minor { get; }
    public int Patch { get; }
    public string? Prerelease { get; }
    public string? BuildMetadata { get; }

    public bool IsStable => string.IsNullOrEmpty(Prerelease);

    public string NormalizedVersion => BuildCoreString();

    public SemanticVersion(int major, int minor, int patch, string? prerelease = null, string? buildMetadata = null)
    {
        if (major < 0) throw new ArgumentOutOfRangeException(nameof(major));
        if (minor < 0) throw new ArgumentOutOfRangeException(nameof(minor));
        if (patch < 0) throw new ArgumentOutOfRangeException(nameof(patch));

        string? normalizedPre = string.IsNullOrWhiteSpace(prerelease) ? null : prerelease.Trim();
        string? normalizedMeta = string.IsNullOrWhiteSpace(buildMetadata) ? null : buildMetadata.Trim();

        if (normalizedPre != null && !IsValidPrereleaseIdentifiers(normalizedPre))
        {
            throw new ArgumentException($"Invalid SemVer 2.0.0 prerelease identifier: '{prerelease}'.", nameof(prerelease));
        }

        if (normalizedMeta != null && !IsValidMetadataIdentifiers(normalizedMeta))
        {
            throw new ArgumentException($"Invalid SemVer 2.0.0 build metadata: '{buildMetadata}'.", nameof(buildMetadata));
        }

        Major = major;
        Minor = minor;
        Patch = patch;
        Prerelease = normalizedPre;
        BuildMetadata = normalizedMeta;
    }

    public static bool TryParse(string? input, out SemanticVersion? version)
    {
        version = null;
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        var raw = input.Trim();
        if (raw.StartsWith('v') || raw.StartsWith('V'))
        {
            raw = raw[1..].TrimStart();
        }

        if (string.IsNullOrEmpty(raw))
        {
            return false;
        }

        // Split build metadata (+...)
        string? buildMetadata = null;
        int plusIndex = raw.IndexOf('+');
        if (plusIndex >= 0)
        {
            buildMetadata = raw[(plusIndex + 1)..];
            if (string.IsNullOrWhiteSpace(buildMetadata) || !IsValidMetadataIdentifiers(buildMetadata))
            {
                return false;
            }
            raw = raw[..plusIndex];
        }

        // Split prerelease (-...)
        string? prerelease = null;
        int dashIndex = raw.IndexOf('-');
        if (dashIndex >= 0)
        {
            prerelease = raw[(dashIndex + 1)..];
            if (string.IsNullOrWhiteSpace(prerelease) || !IsValidPrereleaseIdentifiers(prerelease))
            {
                return false;
            }
            raw = raw[..dashIndex];
        }

        // Parse core numeric parts
        var parts = raw.Split('.');
        if (parts.Length < 2 || parts.Length > 4)
        {
            return false;
        }

        if (!TryParseNonNegativeCorePart(parts[0], out int major) ||
            !TryParseNonNegativeCorePart(parts[1], out int minor))
        {
            return false;
        }

        int patch = 0;
        if (parts.Length >= 3 && !TryParseNonNegativeCorePart(parts[2], out patch))
        {
            return false;
        }

        // Accept trailing ".0" revision cleanly if present; reject invalid non-numeric 4th component
        if (parts.Length == 4)
        {
            if (!TryParseNonNegativeCorePart(parts[3], out int revision))
            {
                return false;
            }
            if (revision != 0 && patch == 0)
            {
                // Keep strictness consistent while tolerating standard 4-segment versions whose revision is 0
                return false;
            }
            if (revision != 0)
            {
                return false;
            }
        }

        version = new SemanticVersion(major, minor, patch, prerelease, buildMetadata);
        return true;
    }

    public static SemanticVersion Parse(string input)
    {
        if (!TryParse(input, out var version) || version == null)
        {
            throw new FormatException($"Invalid semantic version string: '{input}'.");
        }
        return version;
    }

    private static bool TryParseNonNegativeCorePart(string segment, out int value)
    {
        value = 0;
        if (string.IsNullOrEmpty(segment))
        {
            return false;
        }

        // SemVer 2.0.0 prohibits leading zeros (except single "0")
        if (segment.Length > 1 && segment[0] == '0')
        {
            return false;
        }

        foreach (char c in segment)
        {
            if (c < '0' || c > '9')
            {
                return false;
            }
        }

        return int.TryParse(segment, out value) && value >= 0;
    }

    private static bool IsValidPrereleaseIdentifiers(string value)
    {
        var identifiers = value.Split('.');
        foreach (var id in identifiers)
        {
            if (string.IsNullOrEmpty(id))
            {
                return false;
            }

            bool allDigits = true;
            foreach (char c in id)
            {
                bool isValidChar = (c >= '0' && c <= '9') ||
                                   (c >= 'a' && c <= 'z') ||
                                   (c >= 'A' && c <= 'Z') ||
                                   c == '-';
                if (!isValidChar)
                {
                    return false;
                }
                if (c < '0' || c > '9')
                {
                    allDigits = false;
                }
            }

            if (allDigits && id.Length > 1 && id[0] == '0')
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsValidMetadataIdentifiers(string value)
    {
        var identifiers = value.Split('.');
        foreach (var id in identifiers)
        {
            if (string.IsNullOrEmpty(id))
            {
                return false;
            }

            foreach (char c in id)
            {
                bool isValidChar = (c >= '0' && c <= '9') ||
                                   (c >= 'a' && c <= 'z') ||
                                   (c >= 'A' && c <= 'Z') ||
                                   c == '-';
                if (!isValidChar)
                {
                    return false;
                }
            }
        }

        return true;
    }

    public int CompareTo(SemanticVersion? other)
    {
        if (other is null) return 1;

        int cmp = Major.CompareTo(other.Major);
        if (cmp != 0) return cmp;

        cmp = Minor.CompareTo(other.Minor);
        if (cmp != 0) return cmp;

        cmp = Patch.CompareTo(other.Patch);
        if (cmp != 0) return cmp;

        // Per SemVer 2.0.0: build metadata is ignored in precedence comparisons.
        // A normal version has higher precedence than a prerelease version.
        bool thisPre = !string.IsNullOrEmpty(Prerelease);
        bool otherPre = !string.IsNullOrEmpty(other.Prerelease);

        if (!thisPre && !otherPre) return 0;
        if (!thisPre) return 1;
        if (!otherPre) return -1;

        var leftIds = Prerelease!.Split('.');
        var rightIds = other.Prerelease!.Split('.');
        int count = Math.Min(leftIds.Length, rightIds.Length);

        for (int i = 0; i < count; i++)
        {
            string l = leftIds[i];
            string r = rightIds[i];

            bool lNumeric = IsAsciiDigits(l);
            bool rNumeric = IsAsciiDigits(r);

            if (lNumeric && rNumeric)
            {
                cmp = CompareNumericIdentifiers(l, r);
            }
            else if (lNumeric != rNumeric)
            {
                // Numeric identifiers always have lower precedence than non-numeric identifiers
                cmp = lNumeric ? -1 : 1;
            }
            else
            {
                // SemVer 2.0.0 §11.4.2: compare non-numeric identifiers lexically in ASCII sort order.
                cmp = string.CompareOrdinal(l, r);
            }

            if (cmp != 0) return cmp;
        }

        return leftIds.Length.CompareTo(rightIds.Length);
    }

    private static bool IsAsciiDigits(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        foreach (char c in value)
        {
            if (c < '0' || c > '9')
            {
                return false;
            }
        }

        return true;
    }

    private static int CompareNumericIdentifiers(string left, string right)
    {
        var lSpan = left.AsSpan().TrimStart('0');
        var rSpan = right.AsSpan().TrimStart('0');

        int lengthCmp = lSpan.Length.CompareTo(rSpan.Length);
        if (lengthCmp != 0)
        {
            return lengthCmp;
        }

        return lSpan.SequenceCompareTo(rSpan);
    }

    public bool Equals(SemanticVersion? other)
    {
        if (other is null) return false;
        return CompareTo(other) == 0;
    }

    public override bool Equals(object? obj) => obj is SemanticVersion other && Equals(other);

    public override int GetHashCode()
    {
        return HashCode.Combine(Major, Minor, Patch, Prerelease ?? string.Empty);
    }

    private string BuildCoreString()
    {
        var sb = new StringBuilder();
        sb.Append(Major).Append('.').Append(Minor).Append('.').Append(Patch);
        if (!string.IsNullOrEmpty(Prerelease))
        {
            sb.Append('-').Append(Prerelease);
        }
        return sb.ToString();
    }

    public override string ToString()
    {
        var sb = new StringBuilder(BuildCoreString());
        if (!string.IsNullOrEmpty(BuildMetadata))
        {
            sb.Append('+').Append(BuildMetadata);
        }
        return sb.ToString();
    }

    public static bool operator ==(SemanticVersion? left, SemanticVersion? right)
        => left is null ? right is null : left.Equals(right);

    public static bool operator !=(SemanticVersion? left, SemanticVersion? right) => !(left == right);
    public static bool operator <(SemanticVersion? left, SemanticVersion? right)
        => left is null ? right is not null : left.CompareTo(right) < 0;
    public static bool operator >(SemanticVersion? left, SemanticVersion? right)
        => left is not null && left.CompareTo(right) > 0;
    public static bool operator <=(SemanticVersion? left, SemanticVersion? right) => !(left > right);
    public static bool operator >=(SemanticVersion? left, SemanticVersion? right) => !(left < right);
}
