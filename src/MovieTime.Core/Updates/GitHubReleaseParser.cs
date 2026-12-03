using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace MovieTime.Core.Updates;

/// <summary>
/// Parses GitHub Releases REST API JSON responses safely into validated <see cref="UpdateReleaseInfo"/> entries.
/// Filters out drafts, prereleases, invalid tags, and releases lacking valid installer assets.
/// </summary>
public static class GitHubReleaseParser
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    /// <summary>
    /// Parses a JSON array of GitHub releases and selects the highest valid release eligible for <paramref name="channel"/>.
    /// </summary>
    public static UpdateReleaseInfo? SelectLatestReleaseForChannel(string? json, UpdateChannel channel)
    {
        var releases = ParseReleasesForChannel(json, channel);
        if (releases.Count == 0)
        {
            return null;
        }

        return releases
            .OrderByDescending(r => r.Version)
            .ThenByDescending(r => r.PublishedAtUtc)
            .FirstOrDefault();
    }

    /// <summary>
    /// Parses a JSON array of GitHub releases and selects the highest valid stable release, if any.
    /// </summary>
    public static UpdateReleaseInfo? SelectLatestStableRelease(string? json) =>
        SelectLatestReleaseForChannel(json, UpdateChannel.Stable);

    /// <summary>
    /// Parses all valid, published, non-draft releases eligible for <paramref name="channel"/>.
    /// Never throws on malformed or incomplete payloads.
    /// </summary>
    public static IReadOnlyList<UpdateReleaseInfo> ParseReleasesForChannel(string? json, UpdateChannel channel)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return Array.Empty<UpdateReleaseInfo>();
        }

        List<GitHubReleaseDto>? dtos;
        try
        {
            dtos = JsonSerializer.Deserialize<List<GitHubReleaseDto>>(json, JsonOptions);
        }
        catch
        {
            return Array.Empty<UpdateReleaseInfo>();
        }

        if (dtos == null || dtos.Count == 0)
        {
            return Array.Empty<UpdateReleaseInfo>();
        }

        var results = new List<UpdateReleaseInfo>();
        foreach (var dto in dtos)
        {
            var parsed = TryConvertRelease(dto, channel);
            if (parsed != null)
            {
                results.Add(parsed);
            }
        }

        return results;
    }

    /// <summary>
    /// Parses all valid, published, non-draft, stable releases from a GitHub Releases JSON array.
    /// Never throws on malformed or incomplete payloads.
    /// </summary>
    public static IReadOnlyList<UpdateReleaseInfo> ParseStableReleases(string? json) =>
        ParseReleasesForChannel(json, UpdateChannel.Stable);

    private static UpdateReleaseInfo? TryConvertRelease(GitHubReleaseDto? dto, UpdateChannel channel)
    {
        if (dto == null || dto.Draft)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(dto.TagName))
        {
            return null;
        }

        if (!UpdateChannelClassifier.TryParseAndClassify(dto.TagName, out var semVer, out var classification) ||
            semVer == null)
        {
            return null;
        }

        // Unknown or unsupported prerelease identifiers are never eligible on any channel.
        if (!UpdateChannelClassifier.IsEligibleForChannel(classification, channel))
        {
            return null;
        }

        // Enforce symmetric GitHub release metadata consistency:
        // Stable releases must have prerelease=false; Pre-release (-rc.N) and Developer Beta (-beta.N) must have prerelease=true.
        bool matchesPrereleaseFlag = classification switch
        {
            ReleaseChannelClassification.Stable => !dto.Prerelease,
            ReleaseChannelClassification.PreRelease => dto.Prerelease,
            ReleaseChannelClassification.DeveloperBeta => dto.Prerelease,
            _ => false
        };

        if (!matchesPrereleaseFlag)
        {
            return null;
        }

        if (dto.Assets == null || dto.Assets.Count == 0)
        {
            return null;
        }

        var installerAsset = dto.Assets.FirstOrDefault(a =>
            a != null &&
            string.Equals(a.Name, UpdateSecurityPolicy.ExpectedInstallerFileName, StringComparison.OrdinalIgnoreCase));

        if (installerAsset == null ||
            string.IsNullOrWhiteSpace(installerAsset.Name) ||
            !UpdateSecurityPolicy.IsValidOfficialAssetUrl(installerAsset.BrowserDownloadUrl, installerAsset.Name))
        {
            return null;
        }

        // Check for dedicated .sha256 asset on the same release
        var checksumAsset = dto.Assets.FirstOrDefault(a =>
            a != null &&
            string.Equals(a.Name, UpdateSecurityPolicy.ExpectedChecksumFileName, StringComparison.OrdinalIgnoreCase));

        string? checksumUrl = null;
        if (checksumAsset != null &&
            !string.IsNullOrWhiteSpace(checksumAsset.Name) &&
            UpdateSecurityPolicy.IsValidOfficialAssetUrl(checksumAsset.BrowserDownloadUrl, checksumAsset.Name) &&
            UpdateSecurityPolicy.IsSameReleaseAssetScope(installerAsset.BrowserDownloadUrl, checksumAsset.BrowserDownloadUrl))
        {
            checksumUrl = checksumAsset.BrowserDownloadUrl!.Trim();
        }

        string? apiDigest = null;
        if (UpdateSecurityPolicy.TryParseApiDigest(installerAsset.Digest, out var parsedDigest))
        {
            apiDigest = parsedDigest;
        }

        return new UpdateReleaseInfo
        {
            Version = semVer,
            TagName = dto.TagName.Trim(),
            ReleaseName = string.IsNullOrWhiteSpace(dto.Name) ? $"River {semVer.NormalizedVersion}" : dto.Name.Trim(),
            PublishedAtUtc = dto.PublishedAt ?? DateTimeOffset.UtcNow,
            ReleaseNotes = dto.Body?.Trim() ?? string.Empty,
            HtmlUrl = UpdateSecurityPolicy.SanitizeReleaseHtmlUrl(dto.HtmlUrl, dto.TagName.Trim()),
            InstallerAssetName = installerAsset.Name,
            InstallerDownloadUrl = installerAsset.BrowserDownloadUrl!.Trim(),
            InstallerSizeBytes = Math.Max(0, installerAsset.Size),
            ChecksumAssetName = checksumAsset?.Name,
            ChecksumDownloadUrl = checksumUrl,
            ApiDigestSha256 = apiDigest,
            ChannelClassification = classification
        };
    }
}
