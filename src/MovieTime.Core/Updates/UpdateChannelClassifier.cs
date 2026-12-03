using System;

namespace MovieTime.Core.Updates;

/// <summary>
/// User-selectable update channel controlling which verified GitHub releases are eligible.
/// </summary>
public enum UpdateChannel
{
    Stable = 0,
    PreRelease = 1,
    DeveloperBeta = 2
}

/// <summary>
/// Semantic classification of a parsed River release tag.
/// Unknown or unsupported prerelease identifiers are kept distinct and never treated as Stable.
/// </summary>
public enum ReleaseChannelClassification
{
    Stable = 0,
    PreRelease = 1,
    DeveloperBeta = 2,
    Unknown = 3
}

/// <summary>
/// Classifies release tags using explicit SemVer prerelease identifiers and evaluates channel eligibility:
/// - No prerelease suffix (e.g. v2.0.0) -> Stable
/// - -rc.N (e.g. v2.0.0-rc.1) -> Pre-release
/// - -beta.N (e.g. v2.0.0-beta.1) -> Developer Beta
/// </summary>
public static class UpdateChannelClassifier
{
    /// <summary>
    /// Classifies a parsed <see cref="SemanticVersion"/> according to River's release naming convention.
    /// </summary>
    public static ReleaseChannelClassification ClassifyVersion(SemanticVersion? version)
    {
        if (version == null)
        {
            return ReleaseChannelClassification.Unknown;
        }

        if (version.IsStable)
        {
            return ReleaseChannelClassification.Stable;
        }

        var prerelease = version.Prerelease;
        if (string.IsNullOrWhiteSpace(prerelease))
        {
            return ReleaseChannelClassification.Stable;
        }

        var identifiers = prerelease.Split('.');
        if (identifiers.Length != 2)
        {
            return ReleaseChannelClassification.Unknown;
        }

        // Second identifier must be a strict non-negative integer N (leading zeros already rejected by SemanticVersion.TryParse)
        if (!IsValidChannelIteration(identifiers[1]))
        {
            return ReleaseChannelClassification.Unknown;
        }

        if (string.Equals(identifiers[0], "rc", StringComparison.OrdinalIgnoreCase))
        {
            return ReleaseChannelClassification.PreRelease;
        }

        if (string.Equals(identifiers[0], "beta", StringComparison.OrdinalIgnoreCase))
        {
            return ReleaseChannelClassification.DeveloperBeta;
        }

        return ReleaseChannelClassification.Unknown;
    }

    /// <summary>
    /// Parses a version or tag string and classifies its release channel deterministically.
    /// </summary>
    public static bool TryParseAndClassify(
        string? rawVersionOrTag,
        out SemanticVersion? version,
        out ReleaseChannelClassification classification)
    {
        if (!SemanticVersion.TryParse(rawVersionOrTag, out version) || version == null)
        {
            version = null;
            classification = ReleaseChannelClassification.Unknown;
            return false;
        }

        classification = ClassifyVersion(version);
        return true;
    }

    /// <summary>
    /// Determines whether a release classification is eligible for a selected user update channel.
    /// Unknown classifications are always excluded from every channel.
    /// </summary>
    public static bool IsEligibleForChannel(
        ReleaseChannelClassification releaseClassification,
        UpdateChannel selectedChannel)
    {
        if (releaseClassification == ReleaseChannelClassification.Unknown)
        {
            return false;
        }

        return selectedChannel switch
        {
            UpdateChannel.Stable => releaseClassification == ReleaseChannelClassification.Stable,
            UpdateChannel.PreRelease => releaseClassification == ReleaseChannelClassification.Stable ||
                                        releaseClassification == ReleaseChannelClassification.PreRelease,
            UpdateChannel.DeveloperBeta => releaseClassification == ReleaseChannelClassification.Stable ||
                                           releaseClassification == ReleaseChannelClassification.DeveloperBeta,
            _ => releaseClassification == ReleaseChannelClassification.Stable
        };
    }

    /// <summary>
    /// Resolves the effective update channel from the opt-in toggle and preferred test channel,
    /// falling back safely to Stable for any invalid or non-test channel selection.
    /// </summary>
    public static UpdateChannel GetEffectiveChannel(bool receiveTestUpdates, UpdateChannel preferredTestChannel)
    {
        if (!receiveTestUpdates)
        {
            return UpdateChannel.Stable;
        }

        return IsValidTestChannel(preferredTestChannel)
            ? preferredTestChannel
            : UpdateChannel.Stable;
    }

    public static bool IsValidTestChannel(UpdateChannel channel) =>
        channel == UpdateChannel.PreRelease || channel == UpdateChannel.DeveloperBeta;

    public static UpdateChannel SanitizePreferredTestChannel(UpdateChannel channel) =>
        IsValidTestChannel(channel) ? channel : UpdateChannel.PreRelease;

    public static string GetDisplayName(UpdateChannel channel) => channel switch
    {
        UpdateChannel.PreRelease => "Pre-release",
        UpdateChannel.DeveloperBeta => "Developer Beta",
        _ => "Stable"
    };

    private static bool IsValidChannelIteration(string identifier)
    {
        if (string.IsNullOrEmpty(identifier))
        {
            return false;
        }

        if (identifier.Length > 1 && identifier[0] == '0')
        {
            return false;
        }

        foreach (char c in identifier)
        {
            if (c < '0' || c > '9')
            {
                return false;
            }
        }

        return true;
    }
}
