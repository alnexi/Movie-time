using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace MovieTime.Core.Updates;

/// <summary>
/// Default HTTP implementation querying the official GitHub Releases API and validated checksum assets.
/// Supports ETag / Last-Modified conditional requests, rate-limit reporting, and safe redirect checking.
/// </summary>
public sealed class GitHubReleaseClient : IGitHubReleaseClient, IDisposable
{
    private const int MaxRedirects = 5;
    private static readonly TimeSpan ApiTimeout = TimeSpan.FromSeconds(20);

    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly ILogger<GitHubReleaseClient> _logger;

    public GitHubReleaseClient(
        HttpClient? httpClient = null,
        ILogger<GitHubReleaseClient>? logger = null)
    {
        _logger = logger ?? NullLogger<GitHubReleaseClient>.Instance;

        if (httpClient != null)
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }
        else
        {
            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                ConnectTimeout = TimeSpan.FromSeconds(10)
            };
            _httpClient = new HttpClient(handler)
            {
                Timeout = ApiTimeout
            };
            _ownsHttpClient = true;
        }
    }

    public async Task<GitHubReleasesFetchResult> FetchReleasesAsync(
        string? eTag = null,
        string? lastModified = null,
        CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, UpdateSecurityPolicy.ReleasesApiUrl);
        ConfigureGitHubHeaders(request);

        if (!string.IsNullOrWhiteSpace(eTag) && EntityTagHeaderValue.TryParse(eTag, out var etagValue))
        {
            request.Headers.IfNoneMatch.Add(etagValue);
        }

        if (!string.IsNullOrWhiteSpace(lastModified) && DateTimeOffset.TryParse(lastModified, out var lmDate))
        {
            request.Headers.IfModifiedSince = lmDate;
        }

        try
        {
            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken)
                .ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.NotModified)
            {
                _logger.LogDebug("GitHub Releases API returned 304 Not Modified.");
                return new GitHubReleasesFetchResult
                {
                    IsSuccess = true,
                    IsNotModified = true,
                    ETag = response.Headers.ETag?.ToString() ?? eTag,
                    LastModified = response.Content.Headers.LastModified?.ToString("R") ?? lastModified
                };
            }

            if ((response.StatusCode == HttpStatusCode.Forbidden || response.StatusCode == (HttpStatusCode)429) &&
                IsRateLimitedResponse(response))
            {
                _logger.LogWarning("GitHub Releases API rate limit encountered (HTTP {StatusCode}).", (int)response.StatusCode);
                return new GitHubReleasesFetchResult
                {
                    IsSuccess = false,
                    IsRateLimited = true,
                    ErrorMessage = "Update service is temporarily rate-limited by GitHub. Please try again later."
                };
            }

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("GitHub Releases API returned HTTP {StatusCode}.", (int)response.StatusCode);
                return new GitHubReleasesFetchResult
                {
                    IsSuccess = false,
                    ErrorMessage = $"Unable to check for updates right now (server responded with HTTP {(int)response.StatusCode})."
                };
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return new GitHubReleasesFetchResult
            {
                IsSuccess = true,
                RawJson = json,
                ETag = response.Headers.ETag?.ToString(),
                LastModified = response.Content.Headers.LastModified?.ToString("R")
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            _logger.LogWarning(ex, "Timed out while contacting GitHub Releases API.");
            return new GitHubReleasesFetchResult
            {
                IsSuccess = false,
                IsOffline = true,
                ErrorMessage = "The update check timed out. Check your internet connection and try again."
            };
        }
        catch (HttpRequestException ex) when (IsNetworkUnavailable(ex))
        {
            _logger.LogInformation("Update check skipped because network is unavailable: {Message}", ex.Message);
            return new GitHubReleasesFetchResult
            {
                IsSuccess = false,
                IsOffline = true,
                ErrorMessage = "You appear to be offline or GitHub could not be reached."
            };
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Unexpected failure checking GitHub Releases API.");
            return new GitHubReleasesFetchResult
            {
                IsSuccess = false,
                ErrorMessage = "Unable to check for updates right now."
            };
        }
    }

    public async Task<string?> FetchChecksumFileAsync(
        string checksumAssetUrl,
        string expectedAssetName,
        CancellationToken cancellationToken = default)
    {
        if (!UpdateSecurityPolicy.IsValidOfficialAssetUrl(checksumAssetUrl, expectedAssetName))
        {
            throw new UpdateSecurityException($"Rejected checksum download from untrusted asset URL: '{checksumAssetUrl}'.");
        }

        using var response = await SendWithValidatedRedirectsAsync(
            new Uri(checksumAssetUrl, UriKind.Absolute),
            HttpCompletionOption.ResponseContentRead,
            cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning("Failed to download official checksum file (HTTP {StatusCode}).", (int)response.StatusCode);
            return null;
        }

        // Guard against unexpectedly massive responses for a small .sha256 text file
        if (response.Content.Headers.ContentLength is long len && len > 1024 * 64)
        {
            throw new UpdateSecurityException("Official checksum file exceeded safe maximum size.");
        }

        return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
    }

    internal async Task<HttpResponseMessage> SendWithValidatedRedirectsAsync(
        Uri initialUri,
        HttpCompletionOption completionOption,
        CancellationToken cancellationToken)
    {
        var currentUri = initialUri;

        for (int hop = 0; hop <= MaxRedirects; hop++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, currentUri);
            req.Headers.UserAgent.ParseAdd($"River-Updater/{AppConstants.ApplicationVersion}");

            var response = await _httpClient.SendAsync(req, completionOption, cancellationToken).ConfigureAwait(false);
            if (!IsRedirectStatus(response.StatusCode))
            {
                return response;
            }

            var location = response.Headers.Location;
            response.Dispose();

            if (location == null)
            {
                throw new UpdateSecurityException("Update server returned a redirect without a destination URL.");
            }

            var nextUri = location.IsAbsoluteUri ? location : new Uri(currentUri, location);
            if (!UpdateSecurityPolicy.IsValidDownloadRedirectUrl(nextUri))
            {
                throw new UpdateSecurityException($"Blocked redirect to untrusted host '{nextUri.Host}'.");
            }

            currentUri = nextUri;
        }

        throw new UpdateSecurityException("Exceeded maximum redirect count while fetching update asset.");
    }

    private static void ConfigureGitHubHeaders(HttpRequestMessage request)
    {
        request.Headers.UserAgent.ParseAdd($"River-Updater/{AppConstants.ApplicationVersion}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
    }

    private static bool IsRedirectStatus(HttpStatusCode statusCode) =>
        statusCode == HttpStatusCode.MovedPermanently ||
        statusCode == HttpStatusCode.Found ||
        statusCode == HttpStatusCode.SeeOther ||
        statusCode == HttpStatusCode.TemporaryRedirect ||
        statusCode == HttpStatusCode.PermanentRedirect;

    private static bool IsRateLimitedResponse(HttpResponseMessage response)
    {
        if (response.StatusCode == (HttpStatusCode)429) return true;
        if (response.Headers.TryGetValues("X-RateLimit-Remaining", out var values))
        {
            return values.Any(v => v.Trim() == "0");
        }
        return false;
    }

    internal static bool IsNetworkUnavailable(HttpRequestException ex)
    {
        if (ex.InnerException is SocketException)
        {
            return true;
        }

        return ex.StatusCode == null;
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }
}
