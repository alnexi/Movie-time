using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace MovieTime.Core.Updates;

/// <summary>
/// Enforces origin, TLS, redirect target, asset naming, and checksum parsing rules
/// for River's official GitHub Releases updater.
/// </summary>
public static class UpdateSecurityPolicy
{
    public const string RepositoryOwner = "alnexi";
    public const string RepositoryName = "Movie-time";
    // Fetch up to 100 releases in a single request so multi-channel test tags do not starve older
    // Stable or RC builds while preserving single-response ETag / 304 Not Modified caching.
    public const string ReleasesApiUrl = $"https://api.github.com/repos/{RepositoryOwner}/{RepositoryName}/releases?per_page=100";
    public const string ExpectedInstallerFileName = "River-Setup-x64.exe";
    public const string ExpectedChecksumFileName = "River-Setup-x64.exe.sha256";

    private static readonly string ExpectedDownloadPathPrefix =
        $"/{RepositoryOwner}/{RepositoryName}/releases/download/";

    private static readonly string ExpectedReleasePagePrefix =
        $"/{RepositoryOwner}/{RepositoryName}/releases/tag/";

    private static readonly string[] AllowedRedirectHosts =
    {
        "github.com",
        "objects.githubusercontent.com",
        "release-assets.githubusercontent.com",
        "github-releases.githubusercontent.com"
    };

    /// <summary>
    /// Validates that an initial GitHub Release asset URL uses HTTPS, points strictly to github.com
    /// under /alnexi/Movie-time/releases/download/, and targets the expected filename.
    /// </summary>
    public static bool IsValidOfficialAssetUrl(string? url, string expectedFileName)
    {
        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(expectedFileName))
        {
            return false;
        }

        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            return false;
        }

        if (!string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!uri.AbsolutePath.StartsWith(ExpectedDownloadPathPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var fileName = Path.GetFileName(uri.AbsolutePath);
        return string.Equals(fileName, expectedFileName, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Verifies that the checksum asset URL lives under the same release download directory
    /// as the installer asset URL (e.g. /alnexi/Movie-time/releases/download/v1.3.1/).
    /// </summary>
    public static bool IsSameReleaseAssetScope(string? installerUrl, string? checksumUrl)
    {
        if (!Uri.TryCreate(installerUrl?.Trim(), UriKind.Absolute, out var instUri) ||
            !Uri.TryCreate(checksumUrl?.Trim(), UriKind.Absolute, out var chkUri))
        {
            return false;
        }

        if (!string.Equals(instUri.Scheme, chkUri.Scheme, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(instUri.Host, chkUri.Host, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        int instSlash = instUri.AbsolutePath.LastIndexOf('/');
        int chkSlash = chkUri.AbsolutePath.LastIndexOf('/');
        if (instSlash <= 0 || chkSlash <= 0)
        {
            return false;
        }

        var instDir = instUri.AbsolutePath[..instSlash];
        var chkDir = chkUri.AbsolutePath[..chkSlash];
        return string.Equals(instDir, chkDir, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Compares two 64-character SHA-256 hex digests using constant-time comparison.
    /// </summary>
    public static bool AreEqualSha256Hex(string? leftHex, string? rightHex)
    {
        if (!IsValidSha256Hex(leftHex) || !IsValidSha256Hex(rightHex))
        {
            return false;
        }

        var leftBytes = Encoding.ASCII.GetBytes(leftHex!.ToLowerInvariant());
        var rightBytes = Encoding.ASCII.GetBytes(rightHex!.ToLowerInvariant());
        return leftBytes.Length == rightBytes.Length &&
               CryptographicOperations.FixedTimeEquals(leftBytes, rightBytes);
    }

    /// <summary>
    /// Validates an HTTP redirect target during release asset or checksum download.
    /// GitHub redirects release downloads to githubusercontent CDN origins over HTTPS.
    /// </summary>
    public static bool IsValidDownloadRedirectUrl(Uri? redirectUri)
    {
        if (redirectUri == null || !redirectUri.IsAbsoluteUri)
        {
            return false;
        }

        if (!string.Equals(redirectUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!string.IsNullOrEmpty(redirectUri.UserInfo))
        {
            return false;
        }

        var host = redirectUri.Host;
        if (string.Equals(host, "github.com", StringComparison.OrdinalIgnoreCase))
        {
            return redirectUri.AbsolutePath.StartsWith(ExpectedDownloadPathPrefix, StringComparison.OrdinalIgnoreCase) ||
                   redirectUri.AbsolutePath.StartsWith("/repos/" + RepositoryOwner + "/" + RepositoryName + "/", StringComparison.OrdinalIgnoreCase);
        }

        return AllowedRedirectHosts.Any(allowed => string.Equals(host, allowed, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Validates the HTML release page URL (or constructs a safe default if omitted).
    /// </summary>
    public static string SanitizeReleaseHtmlUrl(string? htmlUrl, string tagName)
    {
        if (!string.IsNullOrWhiteSpace(htmlUrl) &&
            Uri.TryCreate(htmlUrl.Trim(), UriKind.Absolute, out var uri) &&
            string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase) &&
            uri.AbsolutePath.StartsWith(ExpectedReleasePagePrefix, StringComparison.OrdinalIgnoreCase))
        {
            return uri.AbsoluteUri;
        }

        return $"https://github.com/{RepositoryOwner}/{RepositoryName}/releases/tag/{Uri.EscapeDataString(tagName)}";
    }

    /// <summary>
    /// Parses standard .sha256 text content (e.g. "<64-hex>  River-Setup-x64.exe" or bare "<64-hex>")
    /// into a lowercase 64-character SHA-256 hex digest.
    /// </summary>
    public static bool TryParseSha256File(string? content, string expectedAssetFileName, out string? sha256Hex)
    {
        sha256Hex = null;
        if (string.IsNullOrWhiteSpace(content))
        {
            return false;
        }

        var lines = content.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length == 0)
        {
            return false;
        }

        // Handle single-line bare hash or single-line standard checksum format
        if (lines.Length == 1)
        {
            return TryExtractHashFromLine(lines[0], expectedAssetFileName, requireFilenameMatch: false, out sha256Hex);
        }

        // For multi-line checksum manifests, require exact filename match
        foreach (var line in lines)
        {
            if (TryExtractHashFromLine(line, expectedAssetFileName, requireFilenameMatch: true, out sha256Hex))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Parses GitHub API asset.digest value formatted as "sha256:<64-hex>".
    /// </summary>
    public static bool TryParseApiDigest(string? digest, out string? sha256Hex)
    {
        sha256Hex = null;
        if (string.IsNullOrWhiteSpace(digest))
        {
            return false;
        }

        var trimmed = digest.Trim();
        const string prefix = "sha256:";
        if (!trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var candidate = trimmed[prefix.Length..].Trim();
        if (!IsValidSha256Hex(candidate))
        {
            return false;
        }

        sha256Hex = candidate.ToLowerInvariant();
        return true;
    }

    public static bool IsValidSha256Hex(string? candidate)
    {
        if (string.IsNullOrEmpty(candidate) || candidate.Length != 64)
        {
            return false;
        }

        foreach (char c in candidate)
        {
            bool hex = (c >= '0' && c <= '9') ||
                       (c >= 'a' && c <= 'f') ||
                       (c >= 'A' && c <= 'F');
            if (!hex)
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryExtractHashFromLine(
        string line,
        string expectedAssetFileName,
        bool requireFilenameMatch,
        out string? sha256Hex)
    {
        sha256Hex = null;

        // Ignore comment lines
        if (line.StartsWith('#'))
        {
            return false;
        }

        // Format: "SHA256 (River-Setup-x64.exe) = <hash>" (BSD format)
        if (line.StartsWith("SHA256", StringComparison.OrdinalIgnoreCase))
        {
            int eqIdx = line.IndexOf('=');
            if (eqIdx > 0)
            {
                var left = line[..eqIdx];
                var right = line[(eqIdx + 1)..].Trim();
                if ((!requireFilenameMatch || left.Contains(expectedAssetFileName, StringComparison.OrdinalIgnoreCase)) &&
                    IsValidSha256Hex(right))
                {
                    sha256Hex = right.ToLowerInvariant();
                    return true;
                }
            }
        }

        // Standard GNU format: "<64-hex>  River-Setup-x64.exe" or "<64-hex> *River-Setup-x64.exe" or bare "<64-hex>"
        var parts = line.Split(new[] { ' ', '\t' }, 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0 || !IsValidSha256Hex(parts[0]))
        {
            return false;
        }

        if (parts.Length == 1)
        {
            if (requireFilenameMatch)
            {
                return false;
            }
            sha256Hex = parts[0].ToLowerInvariant();
            return true;
        }

        var filePart = parts[1].Trim().TrimStart('*').Trim();
        var baseName = Path.GetFileName(filePart);
        if (!string.Equals(baseName, expectedAssetFileName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        sha256Hex = parts[0].ToLowerInvariant();
        return true;
    }
}
