using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MovieTime.App.Common;
using MovieTime.App.Services;
using MovieTime.App.ViewModels;
using MovieTime.Core;
using MovieTime.Core.Database;
using MovieTime.Core.Extensions;
using MovieTime.Core.Library;
using MovieTime.Core.Library.Models;
using MovieTime.Core.Services;
using MovieTime.Core.Updates;
using Xunit;

namespace MovieTime.Tests;

public sealed class UpdateSystemTests : IDisposable
{
    private readonly string _tempDir;
    private readonly StoragePathService _storagePathService;

    public UpdateSystemTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "MovieTime_UpdateTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _storagePathService = new StoragePathService(_tempDir);
        _storagePathService.EnsureDirectoriesCreated();
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, true);
            }
        }
        catch
        {
            // Best effort test temp cleanup
        }
    }

    // ==================== 1. SEMANTIC VERSION TESTS ====================

    [Theory]
    [InlineData("1.2.0", "1.2.0", 0)]
    [InlineData("v1.2.0", "1.2.0", 0)]
    [InlineData("V1.2.0", "1.2.0.0", 0)]
    [InlineData("1.2.0", "1.2.1", -1)]
    [InlineData("1.2.0", "1.3.0", -1)]
    [InlineData("1.2.0", "2.0.0", -1)]
    [InlineData("1.3.0", "1.2.9", 1)]
    [InlineData("1.10.0", "1.2.99", 1)]
    [InlineData("1.3.0-alpha", "1.3.0", -1)]
    [InlineData("1.3.0-alpha.1", "1.3.0-alpha.beta", -1)]
    [InlineData("1.3.0-beta.2", "1.3.0-beta.11", -1)]
    [InlineData("1.3.0+build.1", "1.3.0+build.999", 0)]
    public void SemanticVersion_CompareTo_FollowsSemVerPrecedence(string leftRaw, string rightRaw, int expectedSign)
    {
        var left = SemanticVersion.Parse(leftRaw);
        var right = SemanticVersion.Parse(rightRaw);

        int actualSign = Math.Sign(left.CompareTo(right));
        Assert.Equal(expectedSign, actualSign);

        if (expectedSign == 0)
        {
            Assert.True(left == right);
        }
        else if (expectedSign < 0)
        {
            Assert.True(left < right);
        }
        else
        {
            Assert.True(left > right);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("v")]
    [InlineData("1")]
    [InlineData("01.2.3")]
    [InlineData("1.2.x")]
    [InlineData("-1.0.0")]
    [InlineData("1.2.3-")]
    [InlineData("1.2.3+")]
    [InlineData("1.2.3.4")]
    [InlineData("release-latest")]
    public void SemanticVersion_TryParse_RejectsInvalidFormatsSafely(string? raw)
    {
        bool ok = SemanticVersion.TryParse(raw, out var parsed);
        Assert.False(ok);
        Assert.Null(parsed);
    }

    // ==================== 2. RELEASE PARSING & SECURITY POLICY ====================

    [Fact]
    public void GitHubReleaseParser_ValidStableAndMultipleReleases_PicksHighestVersion()
    {
        const string json = """
        [
          {
            "tag_name": "v1.2.4",
            "name": "River v1.2.4",
            "draft": false,
            "prerelease": false,
            "published_at": "2026-12-01T10:00:00Z",
            "body": "Patch release",
            "html_url": "https://github.com/alnexi/Movie-time/releases/tag/v1.2.4",
            "assets": [
              {
                "name": "River-Setup-x64.exe",
                "size": 193000000,
                "browser_download_url": "https://github.com/alnexi/Movie-time/releases/download/v1.2.4/River-Setup-x64.exe"
              },
              {
                "name": "River-Setup-x64.exe.sha256",
                "size": 86,
                "browser_download_url": "https://github.com/alnexi/Movie-time/releases/download/v1.2.4/River-Setup-x64.exe.sha256"
              }
            ]
          },
          {
            "tag_name": "v1.3.0",
            "name": "River v1.3.0",
            "draft": false,
            "prerelease": false,
            "published_at": "2026-11-30T10:00:00Z",
            "body": "Feature release",
            "html_url": "https://github.com/alnexi/Movie-time/releases/tag/v1.3.0",
            "assets": [
              {
                "name": "River-Setup-x64.exe",
                "size": 194000000,
                "browser_download_url": "https://github.com/alnexi/Movie-time/releases/download/v1.3.0/River-Setup-x64.exe"
              }
            ]
          }
        ]
        """;

        var latest = GitHubReleaseParser.SelectLatestStableRelease(json);
        Assert.NotNull(latest);
        Assert.Equal("1.3.0", latest!.Version.NormalizedVersion);
        Assert.Equal("https://github.com/alnexi/Movie-time/releases/download/v1.3.0/River-Setup-x64.exe", latest.InstallerDownloadUrl);
    }

    [Fact]
    public void GitHubReleaseParser_IgnoresDraftsPrereleasesInvalidVersionsAndMissingAssets()
    {
        const string json = """
        [
          {
            "tag_name": "v9.0.0",
            "draft": true,
            "prerelease": false,
            "assets": [
              { "name": "River-Setup-x64.exe", "size": 100, "browser_download_url": "https://github.com/alnexi/Movie-time/releases/download/v9.0.0/River-Setup-x64.exe" }
            ]
          },
          {
            "tag_name": "v8.0.0-beta.1",
            "draft": false,
            "prerelease": true,
            "assets": [
              { "name": "River-Setup-x64.exe", "size": 100, "browser_download_url": "https://github.com/alnexi/Movie-time/releases/download/v8.0.0-beta.1/River-Setup-x64.exe" }
            ]
          },
          {
            "tag_name": "v7.0.0-rc.1",
            "draft": false,
            "prerelease": false,
            "assets": [
              { "name": "River-Setup-x64.exe", "size": 100, "browser_download_url": "https://github.com/alnexi/Movie-time/releases/download/v7.0.0-rc.1/River-Setup-x64.exe" }
            ]
          },
          {
            "tag_name": "v6.0.0",
            "draft": false,
            "prerelease": false,
            "assets": [
              { "name": "SourceCode.zip", "size": 100, "browser_download_url": "https://github.com/alnexi/Movie-time/releases/download/v6.0.0/SourceCode.zip" }
            ]
          },
          {
            "tag_name": "v5.0.0",
            "draft": false,
            "prerelease": false,
            "assets": [
              { "name": "River-Setup-x64.exe", "size": 100, "browser_download_url": "https://evil.example.com/River-Setup-x64.exe" }
            ]
          },
          {
            "tag_name": "invalid-tag",
            "draft": false,
            "prerelease": false,
            "assets": [
              { "name": "River-Setup-x64.exe", "size": 100, "browser_download_url": "https://github.com/alnexi/Movie-time/releases/download/invalid-tag/River-Setup-x64.exe" }
            ]
          }
        ]
        """;

        Assert.Null(GitHubReleaseParser.SelectLatestStableRelease(json));
        Assert.Null(GitHubReleaseParser.SelectLatestStableRelease("[]"));
        Assert.Null(GitHubReleaseParser.SelectLatestStableRelease("{ not valid json"));
    }

    [Theory]
    [InlineData("https://github.com/alnexi/Movie-time/releases/download/v1.2.4/River-Setup-x64.exe", "River-Setup-x64.exe", true)]
    [InlineData("http://github.com/alnexi/Movie-time/releases/download/v1.2.4/River-Setup-x64.exe", "River-Setup-x64.exe", false)]
    [InlineData("https://github.com/otheruser/Movie-time/releases/download/v1.2.4/River-Setup-x64.exe", "River-Setup-x64.exe", false)]
    [InlineData("https://evil.com/alnexi/Movie-time/releases/download/v1.2.4/River-Setup-x64.exe", "River-Setup-x64.exe", false)]
    [InlineData("https://user@github.com/alnexi/Movie-time/releases/download/v1.2.4/River-Setup-x64.exe", "River-Setup-x64.exe", false)]
    [InlineData("https://github.com/alnexi/Movie-time/releases/download/v1.2.4/Malware.exe", "River-Setup-x64.exe", false)]
    public void UpdateSecurityPolicy_ValidatesOfficialOriginStrictly(string url, string expectedName, bool expectedValid)
    {
        Assert.Equal(expectedValid, UpdateSecurityPolicy.IsValidOfficialAssetUrl(url, expectedName));
    }

    [Fact]
    public void UpdateSecurityPolicy_TryParseSha256File_HandlesStandardAndMultiLineFormats()
    {
        const string hash = "a1b2c3d4e5f60718293a4b5c6d7e8f901234567890abcdef1234567890abcdef";

        Assert.True(UpdateSecurityPolicy.TryParseSha256File($"{hash}  River-Setup-x64.exe\n", "River-Setup-x64.exe", out var parsed1));
        Assert.Equal(hash, parsed1);

        Assert.True(UpdateSecurityPolicy.TryParseSha256File(hash.ToUpperInvariant(), "River-Setup-x64.exe", out var parsed2));
        Assert.Equal(hash, parsed2);

        const string multiLine = $"""
        0000000000000000000000000000000000000000000000000000000000000000  Other.zip
        {hash} *River-Setup-x64.exe
        """;
        Assert.True(UpdateSecurityPolicy.TryParseSha256File(multiLine, "River-Setup-x64.exe", out var parsed3));
        Assert.Equal(hash, parsed3);

        Assert.False(UpdateSecurityPolicy.TryParseSha256File("not-a-valid-sha", "River-Setup-x64.exe", out _));
    }

    // ==================== 3. GITHUB CLIENT CACHING & ERROR HANDLING ====================

    [Fact]
    public async Task GitHubReleaseClient_Handles304NotModified_RateLimit_AndOfflineSafely()
    {
        string? capturedIfNoneMatch = null;
        var handler = new StubHttpMessageHandler(req =>
        {
            capturedIfNoneMatch = req.Headers.IfNoneMatch.ToString();
            return new HttpResponseMessage(HttpStatusCode.NotModified);
        });

        using var client = new GitHubReleaseClient(new HttpClient(handler), NullLogger<GitHubReleaseClient>.Instance);
        var res304 = await client.FetchReleasesAsync("\"etag-123\"");
        Assert.True(res304.IsSuccess);
        Assert.True(res304.IsNotModified);
        Assert.Equal("\"etag-123\"", capturedIfNoneMatch);

        var rateLimitHandler = new StubHttpMessageHandler(_ =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.Forbidden);
            resp.Headers.Add("X-RateLimit-Remaining", "0");
            return resp;
        });
        using var rlClient = new GitHubReleaseClient(new HttpClient(rateLimitHandler));
        var rlRes = await rlClient.FetchReleasesAsync();
        Assert.False(rlRes.IsSuccess);
        Assert.True(rlRes.IsRateLimited);

        var offlineHandler = new StubHttpMessageHandler(_ =>
            throw new HttpRequestException("No internet", new SocketException((int)SocketError.HostNotFound)));
        using var offClient = new GitHubReleaseClient(new HttpClient(offlineHandler));
        var offRes = await offClient.FetchReleasesAsync();
        Assert.False(offRes.IsSuccess);
        Assert.True(offRes.IsOffline);
    }

    // ==================== 4. DOWNLOAD, RETRY, CANCEL & SHA-256 VERIFICATION ====================

    [Fact]
    public async Task DownloadAndVerify_SuccessfulFlow_VerifiesHashAndKeepsVerifiedFile()
    {
        var payloadBytes = Encoding.UTF8.GetBytes("Mock River Installer Binary Payload v1.2.4");
        var expectedSha = Convert.ToHexString(SHA256.HashData(payloadBytes)).ToLowerInvariant();
        var release = CreateRelease("1.2.4", payloadBytes.Length, includeChecksumAsset: true);

        var dlHandler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(payloadBytes)
            {
                Headers = { ContentLength = payloadBytes.Length }
            }
        });
        var metaHandler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent($"{expectedSha}  {UpdateSecurityPolicy.ExpectedInstallerFileName}")
        });

        using var downloader = new InstallerDownloadService(_storagePathService, new HttpClient(dlHandler));
        using var releaseClient = new GitHubReleaseClient(new HttpClient(metaHandler));
        var verifier = new Sha256InstallerVerifier(releaseClient, new FakeAuthenticodeInspector(AuthenticodeStatus.NotSigned));

        var path = await downloader.DownloadInstallerAsync(release);
        Assert.True(File.Exists(path));

        var verifyResult = await verifier.VerifyInstallerAsync(path, release);
        Assert.True(verifyResult.IsValid);
        Assert.Equal(expectedSha, verifyResult.CalculatedSha256);
        Assert.Equal(AuthenticodeStatus.NotSigned, verifyResult.SignatureStatus);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public async Task VerifyInstaller_WrongChecksum_MissingChecksum_AndOptionalAuthenticode_BehaveCorrectly()
    {
        var payloadBytes = Encoding.UTF8.GetBytes("Tampered Installer Bytes");
        var wrongSha = new string('f', 64);
        var validSha = Convert.ToHexString(SHA256.HashData(payloadBytes)).ToLowerInvariant();

        // Case 1: Wrong SHA-256 -> Reject, delete, and report checksum verification failure
        var file1 = Path.Combine(_storagePathService.TempDirectory, "wrong_sha.exe");
        await File.WriteAllBytesAsync(file1, payloadBytes);
        var relWithChecksum = CreateRelease("1.2.4", payloadBytes.Length, includeChecksumAsset: true);
        using var badClient = new GitHubReleaseClient(new HttpClient(new StubHttpMessageHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{wrongSha}  River-Setup-x64.exe") })));
        var v1 = await new Sha256InstallerVerifier(badClient).VerifyInstallerAsync(file1, relWithChecksum);
        Assert.False(v1.IsValid);
        Assert.Contains("Checksum verification failed", v1.FailureReason, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(file1));

        // Case 2: Missing Checksum -> Reject, delete, and report missing checksum
        var file2 = Path.Combine(_storagePathService.TempDirectory, "missing_sha.exe");
        await File.WriteAllBytesAsync(file2, payloadBytes);
        var relNoChecksum = CreateRelease("1.2.4", payloadBytes.Length, includeChecksumAsset: false);
        using var okClient = new GitHubReleaseClient(new HttpClient(new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound))));
        var v2 = await new Sha256InstallerVerifier(okClient).VerifyInstallerAsync(file2, relNoChecksum);
        Assert.False(v2.IsValid);
        Assert.Contains("Checksum verification failed", v2.FailureReason, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(file2));

        // Case 3: Optional Authenticode inspector returns non-valid status on a SHA-256 verified binary -> Do not reject unsigned/untrusted builds
        var file3 = Path.Combine(_storagePathService.TempDirectory, "unsigned_valid_sha.exe");
        await File.WriteAllBytesAsync(file3, payloadBytes);
        using var matchClient = new GitHubReleaseClient(new HttpClient(new StubHttpMessageHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{validSha}  River-Setup-x64.exe\n") })));
        var v3 = await new Sha256InstallerVerifier(matchClient, new FakeAuthenticodeInspector(AuthenticodeStatus.InvalidSignature))
            .VerifyInstallerAsync(file3, relWithChecksum);
        Assert.True(v3.IsValid);
        Assert.Null(v3.FailureReason);
        Assert.True(File.Exists(file3));
    }

    [Fact]
    public async Task WindowsAuthenticodeInspector_AndVerifier_HandleRealUnsignedBinaryWithoutFalseSignatureRejection()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        // Copy an unsigned PE binary from our own test output to verify real WinVerifyTrust P/Invoke behavior
        var unsignedSourcePath = typeof(Sha256InstallerVerifier).Assembly.Location;
        var candidatePath = Path.Combine(_storagePathService.TempDirectory, "River-Setup-x64-v1.3.1.exe");
        File.Copy(unsignedSourcePath, candidatePath, overwrite: true);
        var payloadBytes = await File.ReadAllBytesAsync(candidatePath);
        var expectedSha = Convert.ToHexString(SHA256.HashData(payloadBytes)).ToLowerInvariant();

        var inspector = new WindowsAuthenticodeInspector(NullLogger<WindowsAuthenticodeInspector>.Instance);
        var (status, detail) = inspector.InspectSignature(candidatePath);
        Assert.Equal(AuthenticodeStatus.NotSigned, status);
        Assert.DoesNotContain("0x800B0001", detail, StringComparison.OrdinalIgnoreCase);

        var kernel32Path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "kernel32.dll");
        if (File.Exists(kernel32Path))
        {
            var (kernelStatus, _) = inspector.InspectSignature(kernel32Path);
            Assert.Equal(AuthenticodeStatus.Valid, kernelStatus);
        }

        var release = CreateRelease("1.3.1", payloadBytes.Length, includeChecksumAsset: true);
        using var client = new GitHubReleaseClient(new HttpClient(new StubHttpMessageHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"{expectedSha}  {UpdateSecurityPolicy.ExpectedInstallerFileName}\n")
            })));
        var verifier = new Sha256InstallerVerifier(client, inspector);

        var verifyResult = await verifier.VerifyInstallerAsync(candidatePath, release);
        Assert.True(verifyResult.IsValid);
        Assert.Null(verifyResult.FailureReason);
        Assert.Equal(expectedSha, verifyResult.CalculatedSha256);
        Assert.Equal(AuthenticodeStatus.NotSigned, verifyResult.SignatureStatus);
        Assert.True(File.Exists(candidatePath));
    }

    [Fact]
    public async Task VerifyInstaller_RejectsChecksumRetrievalParseConflictScopeUnexpectedAssetAndTruncatedDownload()
    {
        var payloadBytes = Encoding.UTF8.GetBytes("Authentic River Setup Payload v1.3.1");
        var validSha = Convert.ToHexString(SHA256.HashData(payloadBytes)).ToLowerInvariant();
        var rel = CreateRelease("1.3.1", payloadBytes.Length, includeChecksumAsset: true);

        // 1. Checksum retrieval failure (HTTP 404) -> clear retrieval message & delete
        var fRetrieve = Path.Combine(_storagePathService.TempDirectory, "retrieve_fail.exe");
        await File.WriteAllBytesAsync(fRetrieve, payloadBytes);
        using var notFoundClient = new GitHubReleaseClient(new HttpClient(new StubHttpMessageHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.NotFound))));
        var rRetrieve = await new Sha256InstallerVerifier(notFoundClient).VerifyInstallerAsync(fRetrieve, rel);
        Assert.False(rRetrieve.IsValid);
        Assert.Contains("Checksum retrieval failed", rRetrieve.FailureReason, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(fRetrieve));

        // 2. Malformed checksum content -> clear parsing message & delete
        var fParse = Path.Combine(_storagePathService.TempDirectory, "parse_fail.exe");
        await File.WriteAllBytesAsync(fParse, payloadBytes);
        using var malformedClient = new GitHubReleaseClient(new HttpClient(new StubHttpMessageHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("corrupted-checksum-contents") })));
        var rParse = await new Sha256InstallerVerifier(malformedClient).VerifyInstallerAsync(fParse, rel);
        Assert.False(rParse.IsValid);
        Assert.Contains("Checksum parsing failed", rParse.FailureReason, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(fParse));

        // 3. .sha256 file conflicts with API asset digest -> reject & delete
        var fConflict = Path.Combine(_storagePathService.TempDirectory, "conflict_sha.exe");
        await File.WriteAllBytesAsync(fConflict, payloadBytes);
        var relWithDigest = new UpdateReleaseInfo
        {
            Version = rel.Version,
            TagName = rel.TagName,
            ReleaseName = rel.ReleaseName,
            PublishedAtUtc = rel.PublishedAtUtc,
            ReleaseNotes = rel.ReleaseNotes,
            HtmlUrl = rel.HtmlUrl,
            InstallerAssetName = rel.InstallerAssetName,
            InstallerDownloadUrl = rel.InstallerDownloadUrl,
            InstallerSizeBytes = rel.InstallerSizeBytes,
            ChecksumAssetName = rel.ChecksumAssetName,
            ChecksumDownloadUrl = rel.ChecksumDownloadUrl,
            ApiDigestSha256 = new string('a', 64)
        };
        using var matchClient = new GitHubReleaseClient(new HttpClient(new StubHttpMessageHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{validSha}  River-Setup-x64.exe") })));
        var rConflict = await new Sha256InstallerVerifier(matchClient).VerifyInstallerAsync(fConflict, relWithDigest);
        Assert.False(rConflict.IsValid);
        Assert.Contains("Checksum verification failed", rConflict.FailureReason, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(fConflict));

        // 4. Cross-release checksum URL scope mismatch -> rejected
        var fScope = Path.Combine(_storagePathService.TempDirectory, "scope_fail.exe");
        await File.WriteAllBytesAsync(fScope, payloadBytes);
        var relCrossScope = new UpdateReleaseInfo
        {
            Version = rel.Version,
            TagName = rel.TagName,
            ReleaseName = rel.ReleaseName,
            PublishedAtUtc = rel.PublishedAtUtc,
            ReleaseNotes = rel.ReleaseNotes,
            HtmlUrl = rel.HtmlUrl,
            InstallerAssetName = rel.InstallerAssetName,
            InstallerDownloadUrl = "https://github.com/alnexi/Movie-time/releases/download/v1.3.1/River-Setup-x64.exe",
            InstallerSizeBytes = rel.InstallerSizeBytes,
            ChecksumAssetName = UpdateSecurityPolicy.ExpectedChecksumFileName,
            ChecksumDownloadUrl = "https://github.com/alnexi/Movie-time/releases/download/v1.3.0/River-Setup-x64.exe.sha256"
        };
        var rScope = await new Sha256InstallerVerifier(matchClient).VerifyInstallerAsync(fScope, relCrossScope);
        Assert.False(rScope.IsValid);
        Assert.False(File.Exists(fScope));

        // 5. Unexpected installer asset name -> rejected
        var fUnexpected = Path.Combine(_storagePathService.TempDirectory, "unexpected.exe");
        await File.WriteAllBytesAsync(fUnexpected, payloadBytes);
        var relUnexpected = new UpdateReleaseInfo
        {
            Version = rel.Version,
            TagName = rel.TagName,
            ReleaseName = rel.ReleaseName,
            PublishedAtUtc = rel.PublishedAtUtc,
            ReleaseNotes = rel.ReleaseNotes,
            HtmlUrl = rel.HtmlUrl,
            InstallerAssetName = "Other-Installer.exe",
            InstallerDownloadUrl = "https://github.com/alnexi/Movie-time/releases/download/v1.3.1/Other-Installer.exe",
            InstallerSizeBytes = rel.InstallerSizeBytes,
            ChecksumAssetName = rel.ChecksumAssetName,
            ChecksumDownloadUrl = rel.ChecksumDownloadUrl
        };
        var rUnexpected = await new Sha256InstallerVerifier(matchClient).VerifyInstallerAsync(fUnexpected, relUnexpected);
        Assert.False(rUnexpected.IsValid);
        Assert.False(File.Exists(fUnexpected));

        using var dlUnexpected = new InstallerDownloadService(_storagePathService, new HttpClient(new StubHttpMessageHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK))));
        await Assert.ThrowsAsync<UpdateSecurityException>(() => dlUnexpected.DownloadInstallerAsync(relUnexpected));

        // 6. Incomplete downloaded file size vs release metadata -> rejected & deleted
        var fTruncated = Path.Combine(_storagePathService.TempDirectory, "truncated.exe");
        await File.WriteAllBytesAsync(fTruncated, new byte[10]);
        var rTruncated = await new Sha256InstallerVerifier(matchClient).VerifyInstallerAsync(fTruncated, rel);
        Assert.False(rTruncated.IsValid);
        Assert.Contains("Download incomplete", rTruncated.FailureReason, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(fTruncated));
    }

    [Fact]
    public async Task DownloadInstaller_InterruptedOrCancelled_CleansUpPartialFile_AndBlocksUntrustedRedirect()
    {
        var release = CreateRelease("1.2.4", 1000, includeChecksumAsset: true);

        // Interrupted download: claims 1000 bytes ContentLength, delivers only 200 bytes
        var interruptedHandler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(new byte[200])
            {
                Headers = { ContentLength = 1000 }
            }
        });
        using var dl1 = new InstallerDownloadService(_storagePathService, new HttpClient(interruptedHandler));
        await Assert.ThrowsAsync<IOException>(() => dl1.DownloadInstallerAsync(release));
        Assert.Empty(Directory.Exists(dl1.UpdatesTempDirectory) ? Directory.GetFiles(dl1.UpdatesTempDirectory) : Array.Empty<string>());

        // Cancelled download cleans partial file
        using var cts = new CancellationTokenSource();
        var cancelHandler = new StubHttpMessageHandler(_ =>
        {
            cts.Cancel();
            cts.Token.ThrowIfCancellationRequested();
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var dl2 = new InstallerDownloadService(_storagePathService, new HttpClient(cancelHandler));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => dl2.DownloadInstallerAsync(release, cancellationToken: cts.Token));
        Assert.Empty(Directory.Exists(dl2.UpdatesTempDirectory) ? Directory.GetFiles(dl2.UpdatesTempDirectory) : Array.Empty<string>());

        // Untrusted redirect host is strictly blocked
        var untrustedRedirectHandler = new StubHttpMessageHandler(_ =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.Found);
            resp.Headers.Location = new Uri("https://malicious.example.net/payload.exe");
            return resp;
        });
        using var dl3 = new InstallerDownloadService(_storagePathService, new HttpClient(untrustedRedirectHandler));
        await Assert.ThrowsAsync<UpdateSecurityException>(() => dl3.DownloadInstallerAsync(release));
    }

    // ==================== 5. SETTINGS PERSISTENCE & FULL UPDATE LIFECYCLE ====================

    [Fact]
    public async Task UpdateSettingsService_PersistsSettingsAndHandlesCorruptedJsonSafely()
    {
        var service = new UpdateSettingsService(_storagePathService, NullLogger<UpdateSettingsService>.Instance);
        var checkTime = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

        await service.UpdateAsync(s =>
        {
            s.AutoCheckEnabled = false;
            s.SkippedVersion = "1.2.4";
            s.LastCheckedUtc = checkTime;
            s.LastSuccessfulCheckUtc = checkTime;
            s.CachedETag = "\"abc\"";
        });

        var reloadedService = new UpdateSettingsService(_storagePathService, NullLogger<UpdateSettingsService>.Instance);
        var loaded = reloadedService.GetSettings();
        Assert.False(loaded.AutoCheckEnabled);
        Assert.Equal("1.2.4", loaded.SkippedVersion);
        Assert.Equal(checkTime, loaded.LastSuccessfulCheckUtc);
        Assert.Equal("\"abc\"", loaded.CachedETag);

        // Corrupt the JSON on disk and verify fallback does not crash
        var settingsPath = Path.Combine(_storagePathService.ConfigDirectory, "update_settings.json");
        await File.WriteAllTextAsync(settingsPath, "{ broken json");

        var recovered = new UpdateSettingsService(_storagePathService, NullLogger<UpdateSettingsService>.Instance).GetSettings();
        Assert.True(recovered.AutoCheckEnabled);
        Assert.Null(recovered.SkippedVersion);
    }

    [Fact]
    public async Task UpdateService_24HourSchedule_SkipAndLater_InstallLifecycle_WithUacCancellation()
    {
        var currentNow = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
        var installerBytes = Encoding.UTF8.GetBytes("River 1.2.5 Installer Binary");
        var installerSha = Convert.ToHexString(SHA256.HashData(installerBytes)).ToLowerInvariant();
        string releaseJson = BuildReleaseJson("1.2.5", installerBytes.Length, $"{installerSha}");

        var fakeClient = new FakeReleaseClient(releaseJson, $"{installerSha}  River-Setup-x64.exe");
        var settingsService = new UpdateSettingsService(_storagePathService);
        using var downloader = new InstallerDownloadService(_storagePathService, new HttpClient(new StubHttpMessageHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(installerBytes) { Headers = { ContentLength = installerBytes.Length } }
            })));
        var verifier = new Sha256InstallerVerifier(fakeClient, new FakeAuthenticodeInspector(AuthenticodeStatus.NotSigned));
        var fakeLauncher = new FakeInstallerLauncher();
        var env = new FakeAppEnvironment("1.2.3");

        using var updateService = new UpdateService(
            settingsService,
            fakeClient,
            downloader,
            verifier,
            fakeLauncher,
            env,
            NullLogger<UpdateService>.Instance,
            startupDelay: TimeSpan.FromMilliseconds(20),
            checkInterval: TimeSpan.FromHours(24),
            pollInterval: TimeSpan.FromHours(1),
            utcNowProvider: () => currentNow);

        // 1. Background scheduler runs after startup delay -> detects v1.2.5 and shows notification
        updateService.StartBackgroundScheduler();
        await WaitUntilAsync(() => updateService.CurrentState.AvailableRelease != null, 2000);

        Assert.Equal(UpdateStatus.UpdateAvailable, updateService.CurrentState.Status);
        Assert.True(updateService.CurrentState.IsNotificationVisible);
        Assert.Equal(1, fakeClient.FetchCalls);

        // 2. Notification banner hides during active playback without interrupting playback
        var notifVm = new UpdateNotificationViewModel(updateService);
        Assert.True(notifVm.IsVisible);
        notifVm.IsPlayerActive = true;
        Assert.False(notifVm.IsVisible);
        notifVm.IsPlayerActive = false;
        Assert.True(notifVm.IsVisible);

        // 3. "Later" hides notification banner while preserving available release state in Settings
        updateService.DismissNotification();
        Assert.False(updateService.CurrentState.IsNotificationVisible);
        Assert.NotNull(updateService.CurrentState.AvailableRelease);

        // 4. "Skip This Version" persists skipped version; manual check still exposes release with skipped flag
        await updateService.SkipAvailableVersionAsync();
        Assert.Equal("1.2.5", settingsService.GetSettings().SkippedVersion);
        var manualAfterSkip = await updateService.CheckForUpdatesAsync(isManual: true);
        Assert.True(manualAfterSkip.IsUpdateAvailable);
        Assert.True(manualAfterSkip.IsSkippedVersion);
        Assert.False(updateService.CurrentState.IsNotificationVisible);

        // 5. Clear skip + Download + Verify -> ReadyToInstall
        await updateService.ClearSkippedVersionAsync();
        await updateService.DownloadUpdateAsync();
        Assert.Equal(UpdateStatus.ReadyToInstall, updateService.CurrentState.Status);
        Assert.True(updateService.CurrentState.IsDownloadedAndVerified);
        Assert.Equal(installerSha, updateService.CurrentState.VerificationResult?.CalculatedSha256);

        // 6. Launch with UAC cancellation -> prepares state, does NOT close app, keeps ReadyToInstall
        fakeLauncher.ResultToReturn = new InstallerLaunchResult
        {
            Status = InstallerLaunchStatus.UacCancelled,
            ErrorMessage = "Declined"
        };
        bool prepared = false;
        bool shutdownCalled = false;
        var uacCancelResult = await updateService.InstallVerifiedUpdateAsync(
            () => { prepared = true; return Task.CompletedTask; },
            () => shutdownCalled = true);

        Assert.True(prepared);
        Assert.False(shutdownCalled);
        Assert.Equal(InstallerLaunchStatus.UacCancelled, uacCancelResult.Status);
        Assert.Equal(UpdateStatus.ReadyToInstall, updateService.CurrentState.Status);

        // 7. Launch succeeds -> sets InstallationInitiated and requests clean River shutdown
        fakeLauncher.ResultToReturn = new InstallerLaunchResult { Status = InstallerLaunchStatus.Launched };
        var launchedResult = await updateService.InstallVerifiedUpdateAsync(
            () => Task.CompletedTask,
            () => shutdownCalled = true);

        Assert.True(shutdownCalled);
        Assert.Equal(InstallerLaunchStatus.Launched, launchedResult.Status);
        Assert.Equal(UpdateStatus.InstallationInitiated, updateService.CurrentState.Status);

        await updateService.StopAsync();
        notifVm.Dispose();
    }

    [Fact]
    public async Task UpdateService_AutoCheckDisabled_And24HourWindow_AvoidsUnnecessaryRequests()
    {
        var now = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
        var installerBytes = Encoding.UTF8.GetBytes("River 1.2.4 Binary");
        var sha = Convert.ToHexString(SHA256.HashData(installerBytes)).ToLowerInvariant();
        string json = BuildReleaseJson("1.2.4", installerBytes.Length, sha);

        var settingsService = new UpdateSettingsService(_storagePathService);
        await settingsService.UpdateAsync(s =>
        {
            s.AutoCheckEnabled = false;
            s.LastSuccessfulCheckUtc = now.AddHours(-2);
            s.CachedReleasesJson = json;
        });

        var client = new FakeReleaseClient(json, $"{sha}  River-Setup-x64.exe");
        using var dl = new InstallerDownloadService(_storagePathService, new HttpClient(new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK))));
        var verifier = new Sha256InstallerVerifier(client);
        var launcher = new FakeInstallerLauncher();
        var env = new FakeAppEnvironment("1.2.3");

        using var disabledSvc = new UpdateService(
            settingsService, client, dl, verifier, launcher, env, NullLogger<UpdateService>.Instance,
            startupDelay: TimeSpan.FromMilliseconds(15), checkInterval: TimeSpan.FromHours(24), pollInterval: TimeSpan.FromMinutes(30),
            utcNowProvider: () => now);

        disabledSvc.StartBackgroundScheduler();
        await Task.Delay(80);
        Assert.Equal(0, client.FetchCalls);
        await disabledSvc.StopAsync();

        // Re-enable auto check within 24h window -> uses cached JSON locally without hitting API!
        await settingsService.UpdateAsync(s => s.AutoCheckEnabled = true);
        using var cachedSvc = new UpdateService(
            settingsService, client, dl, verifier, launcher, env, NullLogger<UpdateService>.Instance,
            startupDelay: TimeSpan.FromMilliseconds(15), checkInterval: TimeSpan.FromHours(24), pollInterval: TimeSpan.FromMinutes(30),
            utcNowProvider: () => now);

        cachedSvc.StartBackgroundScheduler();
        await WaitUntilAsync(() => cachedSvc.CurrentState.AvailableRelease != null, 1500);
        Assert.Equal(0, client.FetchCalls);
        Assert.Equal("1.2.4", cachedSvc.CurrentState.AvailableRelease?.Version.NormalizedVersion);
        await cachedSvc.StopAsync();
    }

    [Fact]
    public async Task UpdateService_RetryAfterFailure_AndBlocksTamperedFileBeforeInstall()
    {
        var installerBytes = Encoding.UTF8.GetBytes("Authentic Installer Bits v1.2.4");
        var sha = Convert.ToHexString(SHA256.HashData(installerBytes)).ToLowerInvariant();
        var client = new FakeReleaseClient(BuildReleaseJson("1.2.4", installerBytes.Length, sha), $"{sha}  River-Setup-x64.exe");

        int attempts = 0;
        var dlHandler = new StubHttpMessageHandler(_ =>
        {
            attempts++;
            if (attempts == 1)
            {
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(installerBytes) { Headers = { ContentLength = installerBytes.Length } }
            };
        });

        using var downloader = new InstallerDownloadService(_storagePathService, new HttpClient(dlHandler));
        var verifier = new Sha256InstallerVerifier(client, new FakeAuthenticodeInspector(AuthenticodeStatus.NotSigned));
        var launcher = new FakeInstallerLauncher();
        var settingsService = new UpdateSettingsService(_storagePathService);

        using var svc = new UpdateService(
            settingsService, client, downloader, verifier, launcher, new FakeAppEnvironment("1.2.3"));

        await svc.CheckForUpdatesAsync(isManual: true);
        await svc.DownloadUpdateAsync();
        Assert.Equal(UpdateStatus.Failed, svc.CurrentState.Status);

        // Retry succeeds!
        await svc.DownloadUpdateAsync();
        Assert.Equal(UpdateStatus.ReadyToInstall, svc.CurrentState.Status);
        var downloadedPath = svc.CurrentState.DownloadedInstallerPath!;
        Assert.True(File.Exists(downloadedPath));

        // Simulate post-download tampering on disk before user confirms install
        await File.WriteAllBytesAsync(downloadedPath, Encoding.UTF8.GetBytes("CORRUPTED_AFTER_DOWNLOAD"));

        bool preparedCalled = false;
        bool shutdownCalled = false;
        var installResult = await svc.InstallVerifiedUpdateAsync(
            () => { preparedCalled = true; return Task.CompletedTask; },
            () => shutdownCalled = true);

        Assert.Equal(InstallerLaunchStatus.Failed, installResult.Status);
        Assert.False(preparedCalled);
        Assert.False(shutdownCalled);
        Assert.False(File.Exists(downloadedPath));
        Assert.Equal(UpdateStatus.Failed, svc.CurrentState.Status);
    }

    [Fact]
    public async Task SettingsViewModel_UpdatesTab_DrivesConfirmationAndLifecycle()
    {
        var installerBytes = Encoding.UTF8.GetBytes("River 1.2.4 Setup Bytes");
        var sha = Convert.ToHexString(SHA256.HashData(installerBytes)).ToLowerInvariant();
        var client = new FakeReleaseClient(BuildReleaseJson("1.2.4", installerBytes.Length, sha), $"{sha}  River-Setup-x64.exe");
        using var dl = new InstallerDownloadService(_storagePathService, new HttpClient(new StubHttpMessageHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(installerBytes) { Headers = { ContentLength = installerBytes.Length } }
            })));
        var verifier = new Sha256InstallerVerifier(client, new FakeAuthenticodeInspector(AuthenticodeStatus.NotSigned));
        var launcher = new FakeInstallerLauncher();
        var settingsService = new UpdateSettingsService(_storagePathService);
        using var updateSvc = new UpdateService(settingsService, client, dl, verifier, launcher, new FakeAppEnvironment("1.2.3"));
        var fakeLifecycle = new FakeUpdateApplicationLifecycle();

        using var sp = new ServiceCollection()
            .AddMovieTimeCore(_tempDir)
            .BuildServiceProvider();
        var db = sp.GetRequiredService<IDatabaseService>();
        await db.InitializeAsync();
        var libManager = sp.GetRequiredService<IMLibraryManagerService>();

        using var settingsVm = new SettingsViewModel(libManager, null, null, updateSvc, fakeLifecycle, null, NullLogger<SettingsViewModel>.Instance);
        settingsVm.SelectUpdatesTabCommand.Execute(null);
        Assert.Equal(2, settingsVm.SelectedTabIndex);
        Assert.True(settingsVm.IsUpdatesTabSelected);

        await updateSvc.CheckForUpdatesAsync(isManual: true);
        Assert.Equal("v1.2.4", settingsVm.AvailableVersionText);

        await settingsVm.StartUpdateWorkflowFromNotificationAsync();
        Assert.Equal(UpdateStatus.ReadyToInstall, settingsVm.UpdateStatus);
        Assert.True(settingsVm.IsInstallConfirmationOpen);

        settingsVm.ConfirmInstallUpdateCommand.Execute(null);
        await WaitUntilAsync(() => fakeLifecycle.ShutdownRequested, 1500);
        Assert.True(fakeLifecycle.PreparedForShutdown);
    }

    private sealed class FakeUpdateApplicationLifecycle : IUpdateApplicationLifecycle
    {
        public bool PreparedForShutdown { get; private set; }
        public bool ShutdownRequested { get; private set; }

        public Task PrepareForInstallerLaunchAsync()
        {
            PreparedForShutdown = true;
            return Task.CompletedTask;
        }

        public void RequestGracefulShutdown()
        {
            ShutdownRequested = true;
        }
    }

    // ==================== HELPERS ====================

    private static UpdateReleaseInfo CreateRelease(string version, long size, bool includeChecksumAsset) => new()
    {
        Version = SemanticVersion.Parse(version),
        TagName = $"v{version}",
        ReleaseName = $"River v{version}",
        PublishedAtUtc = DateTimeOffset.UtcNow,
        ReleaseNotes = "- Improvements",
        HtmlUrl = $"https://github.com/alnexi/Movie-time/releases/tag/v{version}",
        InstallerAssetName = UpdateSecurityPolicy.ExpectedInstallerFileName,
        InstallerDownloadUrl = $"https://github.com/alnexi/Movie-time/releases/download/v{version}/{UpdateSecurityPolicy.ExpectedInstallerFileName}",
        InstallerSizeBytes = size,
        ChecksumAssetName = includeChecksumAsset ? UpdateSecurityPolicy.ExpectedChecksumFileName : null,
        ChecksumDownloadUrl = includeChecksumAsset
            ? $"https://github.com/alnexi/Movie-time/releases/download/v{version}/{UpdateSecurityPolicy.ExpectedChecksumFileName}"
            : null
    };

    private static string BuildReleaseJson(string version, long size, string sha256) => $$"""
    [
      {
        "tag_name": "v{{version}}",
        "name": "River v{{version}}",
        "draft": false,
        "prerelease": false,
        "published_at": "2026-12-01T10:00:00Z",
        "body": "### Release Notes\n- Automatic updater support",
        "html_url": "https://github.com/alnexi/Movie-time/releases/tag/v{{version}}",
        "assets": [
          {
            "name": "River-Setup-x64.exe",
            "size": {{size}},
            "digest": "sha256:{{sha256}}",
            "browser_download_url": "https://github.com/alnexi/Movie-time/releases/download/v{{version}}/River-Setup-x64.exe"
          },
          {
            "name": "River-Setup-x64.exe.sha256",
            "size": 86,
            "browser_download_url": "https://github.com/alnexi/Movie-time/releases/download/v{{version}}/River-Setup-x64.exe.sha256"
          }
        ]
      }
    ]
    """;

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!predicate() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(15);
        }
        Assert.True(predicate(), "Condition timed out.");
    }

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(_responder(request));
        }
    }

    private sealed class FakeAuthenticodeInspector : IAuthenticodeInspector
    {
        private readonly AuthenticodeStatus _status;
        public FakeAuthenticodeInspector(AuthenticodeStatus status) => _status = status;

        public (AuthenticodeStatus Status, string Detail) InspectSignature(string filePath)
            => (_status, $"Simulated {_status}");
    }

    private sealed class FakeAppEnvironment : IAppEnvironment
    {
        public string ApplicationName => "River";
        public string ApplicationVersion { get; }
        public string FrameworkDescription => ".NET 10";
        public string OperatingSystem => "Windows 11";
        public string ProcessArchitecture => "X64";
        public bool Is64BitProcess => true;

        public FakeAppEnvironment(string version) => ApplicationVersion = version;
    }

    private sealed class FakeReleaseClient : IGitHubReleaseClient
    {
        private readonly string _releaseJson;
        private readonly string _checksumContent;
        public int FetchCalls { get; private set; }

        public FakeReleaseClient(string releaseJson, string checksumContent)
        {
            _releaseJson = releaseJson;
            _checksumContent = checksumContent;
        }

        public Task<GitHubReleasesFetchResult> FetchReleasesAsync(
            string? eTag = null,
            string? lastModified = null,
            CancellationToken cancellationToken = default)
        {
            FetchCalls++;
            return Task.FromResult(new GitHubReleasesFetchResult
            {
                IsSuccess = true,
                RawJson = _releaseJson,
                ETag = "\"etag-1\""
            });
        }

        public Task<string?> FetchChecksumFileAsync(
            string checksumAssetUrl,
            string expectedAssetName,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult<string?>(_checksumContent);
        }
    }

    private sealed class FakeInstallerLauncher : IInstallerLauncher
    {
        public InstallerLaunchResult ResultToReturn { get; set; } = new() { Status = InstallerLaunchStatus.Launched };

        public Task<InstallerLaunchResult> LaunchInstallerAsync(string verifiedInstallerPath, CancellationToken cancellationToken = default)
            => Task.FromResult(ResultToReturn);
    }
}
