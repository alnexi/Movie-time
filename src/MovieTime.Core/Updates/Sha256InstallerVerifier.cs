using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace MovieTime.Core.Updates;

/// <summary>
/// Verifies downloaded installer integrity via SHA-256 comparison against official release checksums
/// and delegates optional Authenticode signature checks. Always rejects & deletes invalid files.
/// </summary>
public sealed class Sha256InstallerVerifier : IInstallerVerifier
{
    private readonly IGitHubReleaseClient _releaseClient;
    private readonly IAuthenticodeInspector? _authenticodeInspector;
    private readonly ILogger<Sha256InstallerVerifier> _logger;

    public Sha256InstallerVerifier(
        IGitHubReleaseClient releaseClient,
        IAuthenticodeInspector? authenticodeInspector = null,
        ILogger<Sha256InstallerVerifier>? logger = null)
    {
        _releaseClient = releaseClient ?? throw new ArgumentNullException(nameof(releaseClient));
        _authenticodeInspector = authenticodeInspector;
        _logger = logger ?? NullLogger<Sha256InstallerVerifier>.Instance;
    }

    public async Task<UpdateVerificationResult> VerifyInstallerAsync(
        string filePath,
        UpdateReleaseInfo release,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(release);

        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return new UpdateVerificationResult
            {
                IsValid = false,
                FailureReason = "The downloaded installer file could not be found."
            };
        }

        if (!string.Equals(release.InstallerAssetName, UpdateSecurityPolicy.ExpectedInstallerFileName, StringComparison.OrdinalIgnoreCase) ||
            !UpdateSecurityPolicy.IsValidOfficialAssetUrl(release.InstallerDownloadUrl, UpdateSecurityPolicy.ExpectedInstallerFileName))
        {
            TryDeleteUntrustedFile(filePath);
            return new UpdateVerificationResult
            {
                IsValid = false,
                FailureReason = "Security verification failed: unexpected installer asset name or untrusted download source."
            };
        }

        if (release.InstallerSizeBytes > 0)
        {
            long actualLength = new FileInfo(filePath).Length;
            if (actualLength != release.InstallerSizeBytes)
            {
                TryDeleteUntrustedFile(filePath);
                return new UpdateVerificationResult
                {
                    IsValid = false,
                    FailureReason = $"Download incomplete: expected {release.InstallerSizeBytes} bytes, found {actualLength} bytes."
                };
            }
        }

        // 1. Obtain trustworthy expected SHA-256 digest from official GitHub release
        var (expectedHash, checksumSource, hashFailure) = await ResolveExpectedSha256Async(release, cancellationToken)
            .ConfigureAwait(false);

        if (string.IsNullOrEmpty(expectedHash))
        {
            TryDeleteUntrustedFile(filePath);
            return new UpdateVerificationResult
            {
                IsValid = false,
                FailureReason = hashFailure ?? "Release checksum metadata is missing. Update blocked for your security."
            };
        }

        // 2. Compute SHA-256 digest of the downloaded file on disk
        string calculatedHash;
        try
        {
            await using var stream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 65536,
                useAsync: true);

            if (stream.Length == 0)
            {
                TryDeleteUntrustedFile(filePath);
                return new UpdateVerificationResult
                {
                    IsValid = false,
                    ExpectedSha256 = expectedHash,
                    ChecksumSource = checksumSource,
                    FailureReason = "The downloaded installer is empty or corrupted."
                };
            }

            var hashBytes = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
            calculatedHash = Convert.ToHexString(hashBytes).ToLowerInvariant();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed computing SHA-256 hash for {Path}. Deleting file.", filePath);
            TryDeleteUntrustedFile(filePath);
            return new UpdateVerificationResult
            {
                IsValid = false,
                ExpectedSha256 = expectedHash,
                ChecksumSource = checksumSource,
                FailureReason = "Unable to verify the downloaded installer file."
            };
        }

        // 3. Compare calculated digest against expected digest using constant-time equality
        bool hashMatches = UpdateSecurityPolicy.AreEqualSha256Hex(expectedHash, calculatedHash);

        if (!hashMatches)
        {
            _logger.LogError(
                "SHA-256 verification FAILED for {Path}. Expected={Expected}, Actual={Actual}. Deleting untrusted binary.",
                filePath, expectedHash, calculatedHash);
            TryDeleteUntrustedFile(filePath);

            return new UpdateVerificationResult
            {
                IsValid = false,
                ExpectedSha256 = expectedHash,
                CalculatedSha256 = calculatedHash,
                ChecksumSource = checksumSource,
                FailureReason = "Checksum verification failed: the downloaded installer SHA-256 digest did not match the official release."
            };
        }

        // 4. Optional informational Authenticode inspection (River installers are currently unsigned;
        // SHA-256 verification against the official GitHub release is the required security check).
        AuthenticodeStatus sigStatus = AuthenticodeStatus.NotChecked;
        string? sigDetail = null;

        if (_authenticodeInspector != null)
        {
            (sigStatus, sigDetail) = _authenticodeInspector.InspectSignature(filePath);
            if (sigStatus == AuthenticodeStatus.InvalidSignature || sigStatus == AuthenticodeStatus.UntrustedPublisher)
            {
                _logger.LogWarning(
                    "Optional Authenticode inspection reported {Status} ({Detail}) for SHA-256 verified installer {Path}. Continuing because Authenticode signing is not configured on repository builds.",
                    sigStatus, sigDetail, filePath);
            }
            else if (sigStatus == AuthenticodeStatus.NotSigned || sigStatus == AuthenticodeStatus.NotChecked)
            {
                _logger.LogInformation(
                    "Installer SHA-256 verified ({Hash}). Authenticode status: {Status} (code signing certificate is not configured on repository builds).",
                    calculatedHash, sigStatus);
            }
        }

        _logger.LogInformation(
            "Installer integrity verified successfully via {Source}. SHA-256={Hash}, Authenticode={SigStatus}.",
            checksumSource, calculatedHash, sigStatus);

        return new UpdateVerificationResult
        {
            IsValid = true,
            ExpectedSha256 = expectedHash,
            CalculatedSha256 = calculatedHash,
            ChecksumSource = checksumSource,
            SignatureStatus = sigStatus,
            SignatureDetail = sigDetail
        };
    }

    private async Task<(string? Hash, string? Source, string? FailureReason)> ResolveExpectedSha256Async(
        UpdateReleaseInfo release,
        CancellationToken cancellationToken)
    {
        // Primary trustworthy source: dedicated .sha256 asset uploaded alongside the release
        if (!string.IsNullOrWhiteSpace(release.ChecksumDownloadUrl) ||
            !string.IsNullOrWhiteSpace(release.ChecksumAssetName))
        {
            if (!string.Equals(release.ChecksumAssetName, UpdateSecurityPolicy.ExpectedChecksumFileName, StringComparison.OrdinalIgnoreCase) ||
                !UpdateSecurityPolicy.IsValidOfficialAssetUrl(release.ChecksumDownloadUrl, UpdateSecurityPolicy.ExpectedChecksumFileName) ||
                !UpdateSecurityPolicy.IsSameReleaseAssetScope(release.InstallerDownloadUrl, release.ChecksumDownloadUrl))
            {
                return (null, null, "Checksum verification failed: the official release checksum asset metadata is invalid or untrusted.");
            }

            try
            {
                var content = await _releaseClient.FetchChecksumFileAsync(
                    release.ChecksumDownloadUrl!,
                    release.ChecksumAssetName!,
                    cancellationToken).ConfigureAwait(false);

                if (content == null)
                {
                    _logger.LogWarning("Official checksum asset '{Asset}' could not be retrieved.", release.ChecksumAssetName);
                    return (null, null, "Checksum retrieval failed: could not download the official release checksum file.");
                }

                if (UpdateSecurityPolicy.TryParseSha256File(content, release.InstallerAssetName, out var parsedSha256))
                {
                    if (!string.IsNullOrWhiteSpace(release.ApiDigestSha256) &&
                        UpdateSecurityPolicy.IsValidSha256Hex(release.ApiDigestSha256) &&
                        !UpdateSecurityPolicy.AreEqualSha256Hex(parsedSha256, release.ApiDigestSha256))
                    {
                        _logger.LogError(
                            "Checksum file digest {FileDigest} conflicts with GitHub release API digest {ApiDigest}.",
                            parsedSha256, release.ApiDigestSha256);
                        return (null, null, "Checksum verification failed: the official checksum file does not match the release asset digest.");
                    }

                    return (parsedSha256, $"Official checksum file ({release.ChecksumAssetName})", null);
                }

                _logger.LogWarning("Official checksum asset '{Asset}' could not be parsed as a valid SHA-256 digest.",
                    release.ChecksumAssetName);
                return (null, null, "Checksum parsing failed: the official release checksum file is invalid or malformed.");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (UpdateSecurityException secEx)
            {
                _logger.LogWarning(secEx, "Security policy rejected checksum file '{Asset}'.", release.ChecksumAssetName);
                return (null, null, secEx.Message);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to retrieve checksum file '{Asset}'.", release.ChecksumAssetName);
                return (null, null, "Checksum retrieval failed: could not download the official release checksum file.");
            }
        }

        // Secondary fallback: GitHub API server-computed digest field (only if no .sha256 asset exists on the release)
        if (!string.IsNullOrWhiteSpace(release.ApiDigestSha256) &&
            UpdateSecurityPolicy.IsValidSha256Hex(release.ApiDigestSha256))
        {
            return (release.ApiDigestSha256.ToLowerInvariant(), "Official GitHub Release asset SHA-256 metadata", null);
        }

        _logger.LogWarning("Release {Tag} does not include an official SHA-256 checksum asset or API digest metadata.", release.TagName);
        return (null, null, "Checksum verification failed: this release does not publish an official SHA-256 checksum.");
    }

    private void TryDeleteUntrustedFile(string filePath)
    {
        try
        {
            if (File.Exists(filePath))
            {
                File.Delete(filePath);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to delete untrusted installer file {Path}.", filePath);
        }
    }
}
