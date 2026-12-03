using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MovieTime.Core.Updates;

/// <summary>
/// Represents the lifecycle status of River's native update system.
/// </summary>
public enum UpdateStatus
{
    UpToDate = 0,
    UpdateAvailable = 1,
    Checking = 2,
    Downloading = 3,
    Verifying = 4,
    ReadyToInstall = 5,
    InstallationInitiated = 6,
    Failed = 7,
    Offline = 8
}

/// <summary>
/// Authenticode inspection state for a downloaded installer binary.
/// </summary>
public enum AuthenticodeStatus
{
    NotChecked = 0,
    NotSigned = 1,
    Valid = 2,
    InvalidSignature = 3,
    UntrustedPublisher = 4
}

/// <summary>
/// Outcome of launching the verified installer process.
/// </summary>
public enum InstallerLaunchStatus
{
    Launched = 0,
    UacCancelled = 1,
    FileNotFound = 2,
    Failed = 3
}

/// <summary>
/// Tolerant JSON converter for <see cref="UpdateChannel"/> that accepts string names or integers
/// and preserves an out-of-range sentinel on unrecognized values so sanitization falls back safely
/// without discarding unrelated persisted updater settings.
/// </summary>
internal sealed class TolerantUpdateChannelJsonConverter : JsonConverter<UpdateChannel>
{
    internal const UpdateChannel InvalidSentinel = (UpdateChannel)(-1);

    public override UpdateChannel Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            var raw = reader.GetString()?.Trim();
            if (string.IsNullOrEmpty(raw))
            {
                return InvalidSentinel;
            }

            if (string.Equals(raw, nameof(UpdateChannel.Stable), StringComparison.OrdinalIgnoreCase))
            {
                return UpdateChannel.Stable;
            }
            if (string.Equals(raw, nameof(UpdateChannel.PreRelease), StringComparison.OrdinalIgnoreCase) ||
                string.Equals(raw, "Pre-release", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(raw, "rc", StringComparison.OrdinalIgnoreCase))
            {
                return UpdateChannel.PreRelease;
            }
            if (string.Equals(raw, nameof(UpdateChannel.DeveloperBeta), StringComparison.OrdinalIgnoreCase) ||
                string.Equals(raw, "Developer Beta", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(raw, "Beta", StringComparison.OrdinalIgnoreCase))
            {
                return UpdateChannel.DeveloperBeta;
            }

            return InvalidSentinel;
        }

        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int num))
        {
            return Enum.IsDefined(typeof(UpdateChannel), num)
                ? (UpdateChannel)num
                : InvalidSentinel;
        }

        reader.Skip();
        return InvalidSentinel;
    }

    public override void Write(Utf8JsonWriter writer, UpdateChannel value, JsonSerializerOptions options)
    {
        if (Enum.IsDefined(typeof(UpdateChannel), value))
        {
            writer.WriteStringValue(value.ToString());
        }
        else
        {
            writer.WriteStringValue(nameof(UpdateChannel.PreRelease));
        }
    }
}

/// <summary>
/// Persisted update configuration stored under %LocalAppData%\MovieTime\Config\update_settings.json.
/// </summary>
public sealed class UpdateSettings
{
    public bool AutoCheckEnabled { get; set; } = true;
    public bool ReceiveTestUpdates { get; set; } = false;

    [JsonConverter(typeof(TolerantUpdateChannelJsonConverter))]
    public UpdateChannel PreferredTestChannel { get; set; } = UpdateChannel.PreRelease;

    public DateTimeOffset? LastCheckedUtc { get; set; }
    public DateTimeOffset? LastSuccessfulCheckUtc { get; set; }
    public string? SkippedVersion { get; set; }
    public string? CachedETag { get; set; }
    public string? CachedLastModified { get; set; }
    public string? CachedReleasesJson { get; set; }
    public string? DownloadedInstallerPath { get; set; }
    public string? DownloadedInstallerVersion { get; set; }
    public string? DownloadedInstallerSha256 { get; set; }

    [JsonIgnore]
    public UpdateChannel EffectiveChannel =>
        UpdateChannelClassifier.GetEffectiveChannel(ReceiveTestUpdates, PreferredTestChannel);

    public UpdateSettings Clone() => new()
    {
        AutoCheckEnabled = AutoCheckEnabled,
        ReceiveTestUpdates = ReceiveTestUpdates,
        PreferredTestChannel = PreferredTestChannel,
        LastCheckedUtc = LastCheckedUtc,
        LastSuccessfulCheckUtc = LastSuccessfulCheckUtc,
        SkippedVersion = SkippedVersion,
        CachedETag = CachedETag,
        CachedLastModified = CachedLastModified,
        CachedReleasesJson = CachedReleasesJson,
        DownloadedInstallerPath = DownloadedInstallerPath,
        DownloadedInstallerVersion = DownloadedInstallerVersion,
        DownloadedInstallerSha256 = DownloadedInstallerSha256
    };
}

/// <summary>
/// Raw DTO representing an asset in a GitHub Release API payload.
/// </summary>
public sealed class GitHubReleaseAssetDto
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("size")]
    public long Size { get; set; }

    [JsonPropertyName("browser_download_url")]
    public string? BrowserDownloadUrl { get; set; }

    [JsonPropertyName("content_type")]
    public string? ContentType { get; set; }

    [JsonPropertyName("digest")]
    public string? Digest { get; set; }

    [JsonPropertyName("state")]
    public string? State { get; set; }
}

/// <summary>
/// Raw DTO representing a release object in a GitHub Releases API payload.
/// </summary>
public sealed class GitHubReleaseDto
{
    [JsonPropertyName("tag_name")]
    public string? TagName { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("draft")]
    public bool Draft { get; set; }

    [JsonPropertyName("prerelease")]
    public bool Prerelease { get; set; }

    [JsonPropertyName("published_at")]
    public DateTimeOffset? PublishedAt { get; set; }

    [JsonPropertyName("body")]
    public string? Body { get; set; }

    [JsonPropertyName("html_url")]
    public string? HtmlUrl { get; set; }

    [JsonPropertyName("assets")]
    public List<GitHubReleaseAssetDto>? Assets { get; set; }
}

/// <summary>
/// Validated domain representation of an official River release discovered on GitHub.
/// </summary>
public sealed class UpdateReleaseInfo
{
    public required SemanticVersion Version { get; init; }
    public required string TagName { get; init; }
    public required string ReleaseName { get; init; }
    public required DateTimeOffset PublishedAtUtc { get; init; }
    public required string ReleaseNotes { get; init; }
    public required string HtmlUrl { get; init; }
    public required string InstallerAssetName { get; init; }
    public required string InstallerDownloadUrl { get; init; }
    public required long InstallerSizeBytes { get; init; }
    public string? ChecksumAssetName { get; init; }
    public string? ChecksumDownloadUrl { get; init; }
    public string? ApiDigestSha256 { get; init; }
    public ReleaseChannelClassification ChannelClassification { get; init; } = ReleaseChannelClassification.Stable;
}

/// <summary>
/// Result of querying GitHub Releases for new updates.
/// </summary>
public sealed class GitHubReleasesFetchResult
{
    public bool IsSuccess { get; init; }
    public bool IsOffline { get; init; }
    public bool IsNotModified { get; init; }
    public bool IsRateLimited { get; init; }
    public string? RawJson { get; init; }
    public string? ETag { get; init; }
    public string? LastModified { get; init; }
    public string? ErrorMessage { get; init; }
}

/// <summary>
/// Outcome returned after evaluating available releases against the installed River version.
/// </summary>
public sealed class UpdateCheckResult
{
    public bool IsSuccess { get; init; }
    public bool IsOffline { get; init; }
    public bool IsNotModified { get; init; }
    public bool IsUpdateAvailable { get; init; }
    public bool IsSkippedVersion { get; init; }
    public UpdateReleaseInfo? Release { get; init; }
    public string? ErrorMessage { get; init; }
}

/// <summary>
/// Progress telemetry emitted while streaming the verified installer download.
/// </summary>
public sealed class UpdateDownloadProgress
{
    public double ProgressRatio { get; init; }
    public long BytesDownloaded { get; init; }
    public long? TotalBytes { get; init; }
    public double BytesPerSecond { get; init; }
    public TimeSpan? EstimatedRemaining { get; init; }
}

/// <summary>
/// Result of SHA-256 and optional Authenticode verification of a downloaded installer.
/// </summary>
public sealed class UpdateVerificationResult
{
    public bool IsValid { get; init; }
    public string? ExpectedSha256 { get; init; }
    public string? CalculatedSha256 { get; init; }
    public string? ChecksumSource { get; init; }
    public AuthenticodeStatus SignatureStatus { get; init; }
    public string? SignatureDetail { get; init; }
    public string? FailureReason { get; init; }
}

/// <summary>
/// Outcome of launching the verified installer binary with UAC elevation.
/// </summary>
public sealed class InstallerLaunchResult
{
    public InstallerLaunchStatus Status { get; init; }
    public string? ErrorMessage { get; init; }
}

/// <summary>
/// Exception raised when an update security invariant fails (untrusted URL, redirect, or tampered digest).
/// </summary>
public sealed class UpdateSecurityException : Exception
{
    public UpdateSecurityException(string message) : base(message) { }
    public UpdateSecurityException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>
/// Immutable UI-consumable snapshot representing current updater state.
/// </summary>
public sealed class UpdateStateSnapshot
{
    public string CurrentVersion { get; init; } = AppConstants.ApplicationVersion;
    public UpdateStatus Status { get; init; } = UpdateStatus.UpToDate;
    public bool AutoCheckEnabled { get; init; } = true;
    public bool ReceiveTestUpdates { get; init; }
    public UpdateChannel PreferredTestChannel { get; init; } = UpdateChannel.PreRelease;
    public UpdateChannel ActiveChannel { get; init; } = UpdateChannel.Stable;
    public DateTimeOffset? LastCheckedUtc { get; init; }
    public DateTimeOffset? LastSuccessfulCheckUtc { get; init; }
    public string? SkippedVersion { get; init; }
    public UpdateReleaseInfo? AvailableRelease { get; init; }
    public bool IsSkippedAvailableVersion { get; init; }
    public bool IsNotificationVisible { get; init; }
    public bool IsDownloadedAndVerified { get; init; }
    public string? DownloadedInstallerPath { get; init; }
    public UpdateVerificationResult? VerificationResult { get; init; }
    public UpdateDownloadProgress? DownloadProgress { get; init; }
    public string? StatusMessage { get; init; }
    public string? ErrorMessage { get; init; }
}
