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
        var expectedBytes = Encoding.ASCII.GetBytes(expectedHash.ToLowerInvariant());
        var actualBytes = Encoding.ASCII.GetBytes(calculatedHash);
        bool hashMatches = expectedBytes.Length == actualBytes.Length &&
                           CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes);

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
                FailureReason = "Security verification failed: the downloaded installer checksum did not match the official release."
            };
        }

        // 4. Optional Authenticode digital signature check (never fail simply for unsigned builds while code signing isn't configured)
        AuthenticodeStatus sigStatus = AuthenticodeStatus.NotChecked;
        string? sigDetail = null;

        if (_authenticodeInspector != null)
        {
            (sigStatus, sigDetail) = _authenticodeInspector.InspectSignature(filePath);
            if (sigStatus == AuthenticodeStatus.InvalidSignature || sigStatus == AuthenticodeStatus.UntrustedPublisher)
            {
                _logger.LogError(
                    "Authenticode verification FAILED for {Path} (Status={Status}): {Detail}. Deleting untrusted binary.",
                    filePath, sigStatus, sigDetail);
                TryDeleteUntrustedFile(filePath);

                return new UpdateVerificationResult
                {
                    IsValid = false,
                    ExpectedSha256 = expectedHash,
                    CalculatedSha256 = calculatedHash,
                    ChecksumSource = checksumSource,
                    SignatureStatus = sigStatus,
                    SignatureDetail = sigDetail,
                    FailureReason = "Security verification failed: the installer has an invalid or untrusted digital signature."
                };
            }

            if (sigStatus == AuthenticodeStatus.NotSigned)
            {
                _logger.LogInformation(
                    "Installer SHA-256 verified ({Hash}). Authenticode status: NotSigned (code signing certificate is not configured on repository builds).",
                    calculatedHash);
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
        if (!string.IsNullOrWhiteSpace(release.ChecksumDownloadUrl) &&
            !string.IsNullOrWhiteSpace(release.ChecksumAssetName))
        {
            try
            {
                var content = await _releaseClient.FetchChecksumFileAsync(
                    release.ChecksumDownloadUrl,
                    release.ChecksumAssetName,
                    cancellationToken).ConfigureAwait(false);

                if (UpdateSecurityPolicy.TryParseSha256File(content, release.InstallerAssetName, out var parsedSha256))
                {
                    return (parsedSha256, $"Official checksum file ({release.ChecksumAssetName})", null);
                }

                _logger.LogWarning("Official checksum asset '{Asset}' could not be parsed as a valid SHA-256 digest.",
                    release.ChecksumAssetName);
                return (null, null, "The release checksum file was invalid or unreadable. Installation was blocked for security.");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to retrieve checksum file '{Asset}'.", release.ChecksumAssetName);
                return (null, null, "Could not retrieve the official release checksum file to verify the installer.");
            }
        }

        // Secondary fallback: GitHub API server-computed digest field (only if no .sha256 asset exists on the release)
        if (!string.IsNullOrWhiteSpace(release.ApiDigestSha256) &&
            UpdateSecurityPolicy.IsValidSha256Hex(release.ApiDigestSha256))
        {
            return (release.ApiDigestSha256.ToLowerInvariant(), "Official GitHub Release asset SHA-256 metadata", null);
        }

        _logger.LogWarning("Release {Tag} does not include an official SHA-256 checksum asset or API digest metadata.", release.TagName);
        return (null, null, "This release does not publish an official SHA-256 checksum. Installation was blocked for your security.");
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
