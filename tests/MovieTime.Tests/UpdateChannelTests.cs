using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using MovieTime.App.Common;
using MovieTime.App.ViewModels;
using MovieTime.Core.Library;
using MovieTime.Core.Library.Models;
using MovieTime.Core.Services;
using MovieTime.Core.Updates;

namespace MovieTime.Tests;

public sealed class UpdateChannelTests : IDisposable
{
    private readonly string _tempRoot;

    public UpdateChannelTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "RiverUpdateChannelTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup of temp test artifacts.
        }
    }

    [Theory]
    [InlineData("v2.0.0", ReleaseChannelClassification.Stable)]
    [InlineData("v1.7.2", ReleaseChannelClassification.Stable)]
    [InlineData("v1.7.1", ReleaseChannelClassification.Stable)]
    [InlineData("v1.7.0", ReleaseChannelClassification.Stable)]
    [InlineData("2.0.0", ReleaseChannelClassification.Stable)]
    [InlineData("v2.0.0-rc.1", ReleaseChannelClassification.PreRelease)]
    [InlineData("v1.6.0-rc.1", ReleaseChannelClassification.PreRelease)]
    [InlineData("v2.0.0-RC.2", ReleaseChannelClassification.PreRelease)]
    [InlineData("v2.0.0-beta.1", ReleaseChannelClassification.DeveloperBeta)]
    [InlineData("v2.0.0-BETA.4", ReleaseChannelClassification.DeveloperBeta)]
    [InlineData("v2.0.0-alpha.1", ReleaseChannelClassification.Unknown)]
    [InlineData("v2.0.0-preview.1", ReleaseChannelClassification.Unknown)]
    [InlineData("v2.0.0-beta", ReleaseChannelClassification.Unknown)]
    [InlineData("v2.0.0-rc", ReleaseChannelClassification.Unknown)]
    [InlineData("v2.0.0-beta.foo", ReleaseChannelClassification.Unknown)]
    [InlineData("v2.0.0-rc.1.2", ReleaseChannelClassification.Unknown)]
    public void ClassifyVersion_CategorizesKnownAndUnknownPrereleaseTagsStrictly(
        string rawTag,
        ReleaseChannelClassification expectedClassification)
    {
        bool parsed = UpdateChannelClassifier.TryParseAndClassify(
            rawTag,
            out SemanticVersion? version,
            out ReleaseChannelClassification classification);

        Assert.True(parsed);
        Assert.NotNull(version);
        Assert.Equal(expectedClassification, classification);
    }

    [Fact]
    public void RecommendedMouseCursorFixPreRelease_IsNewerThanCurrentStableAndClassifiedCorrectly()
    {
        const string recommendedVersion = "v1.6.1-rc.1";
        bool parsed = UpdateChannelClassifier.TryParseAndClassify(
            recommendedVersion,
            out SemanticVersion? version,
            out ReleaseChannelClassification classification);

        Assert.True(parsed);
        Assert.NotNull(version);
        Assert.Equal(ReleaseChannelClassification.PreRelease, classification);
        Assert.True(version > SemanticVersion.Parse("v1.6.0"));
        Assert.True(UpdateChannelClassifier.IsEligibleForChannel(classification, UpdateChannel.PreRelease));
        Assert.False(UpdateChannelClassifier.IsEligibleForChannel(classification, UpdateChannel.Stable));
    }

    [Theory]
    [InlineData("v2.0.0-beta.01")]
    [InlineData("not-a-version")]
    [InlineData("")]
    public void TryParseAndClassify_RejectsMalformedSemVerTags(string rawTag)
    {
        bool parsed = UpdateChannelClassifier.TryParseAndClassify(
            rawTag,
            out SemanticVersion? version,
            out ReleaseChannelClassification classification);

        Assert.False(parsed);
        Assert.Null(version);
        Assert.Equal(ReleaseChannelClassification.Unknown, classification);
    }

    [Fact]
    public void IsEligibleForChannel_EnforcesChannelIsolationAndRejectsUnknown()
    {
        Assert.True(UpdateChannelClassifier.IsEligibleForChannel(ReleaseChannelClassification.Stable, UpdateChannel.Stable));
        Assert.False(UpdateChannelClassifier.IsEligibleForChannel(ReleaseChannelClassification.PreRelease, UpdateChannel.Stable));
        Assert.False(UpdateChannelClassifier.IsEligibleForChannel(ReleaseChannelClassification.DeveloperBeta, UpdateChannel.Stable));

        Assert.True(UpdateChannelClassifier.IsEligibleForChannel(ReleaseChannelClassification.Stable, UpdateChannel.PreRelease));
        Assert.True(UpdateChannelClassifier.IsEligibleForChannel(ReleaseChannelClassification.PreRelease, UpdateChannel.PreRelease));
        Assert.False(UpdateChannelClassifier.IsEligibleForChannel(ReleaseChannelClassification.DeveloperBeta, UpdateChannel.PreRelease));

        Assert.True(UpdateChannelClassifier.IsEligibleForChannel(ReleaseChannelClassification.Stable, UpdateChannel.DeveloperBeta));
        Assert.False(UpdateChannelClassifier.IsEligibleForChannel(ReleaseChannelClassification.PreRelease, UpdateChannel.DeveloperBeta));
        Assert.True(UpdateChannelClassifier.IsEligibleForChannel(ReleaseChannelClassification.DeveloperBeta, UpdateChannel.DeveloperBeta));

        Assert.False(UpdateChannelClassifier.IsEligibleForChannel(ReleaseChannelClassification.Unknown, UpdateChannel.Stable));
        Assert.False(UpdateChannelClassifier.IsEligibleForChannel(ReleaseChannelClassification.Unknown, UpdateChannel.PreRelease));
        Assert.False(UpdateChannelClassifier.IsEligibleForChannel(ReleaseChannelClassification.Unknown, UpdateChannel.DeveloperBeta));
    }

    [Fact]
    public void SemanticVersionPrecedence_FollowsStrictSemVerAsciiAndBigIntegerRules()
    {
        var beta1 = SemanticVersion.Parse("v2.0.0-beta.1");
        var beta2 = SemanticVersion.Parse("v2.0.0-beta.2");
        var beta10 = SemanticVersion.Parse("v2.0.0-beta.10");
        var rc1 = SemanticVersion.Parse("v2.0.0-rc.1");
        var rc2 = SemanticVersion.Parse("v2.0.0-rc.2");
        var stable = SemanticVersion.Parse("v2.0.0");

        Assert.True(beta1 < beta2);
        Assert.True(beta2 < beta10);
        Assert.True(beta10 < rc1);
        Assert.True(rc1 < rc2);
        Assert.True(rc2 < stable);

        // Arbitrarily large numeric prerelease identifiers (> ulong.MaxValue) must compare numerically, not lexicographically.
        var hugeSmaller = SemanticVersion.Parse("v2.0.0-beta.9999999999999999999999");
        var hugeLarger = SemanticVersion.Parse("v2.0.0-beta.10000000000000000000000");
        var hugeAlpha = SemanticVersion.Parse("v2.0.0-beta.alpha");
        Assert.True(hugeSmaller < hugeLarger);
        Assert.True(hugeLarger < hugeAlpha); // Numeric identifiers always precede non-numeric identifiers.

        // Strict SemVer 2.0.0 §11.4.2 ASCII lexical ordering preserves case distinction.
        var upper = SemanticVersion.Parse("1.0.0-Alpha");
        var lower = SemanticVersion.Parse("1.0.0-alpha");
        Assert.True(upper < lower);
        Assert.NotEqual(upper, lower);

        // Build metadata is ignored in precedence and equality.
        Assert.Equal(
            SemanticVersion.Parse("v2.0.0-beta.1+build.11"),
            SemanticVersion.Parse("v2.0.0-beta.1+build.99"));
        Assert.True(SemanticVersion.Parse("v2.0.0+build-beta.1").IsStable);
        Assert.Equal(
            ReleaseChannelClassification.Stable,
            UpdateChannelClassifier.ClassifyVersion(SemanticVersion.Parse("v2.0.0+build-beta.1")));
    }

    [Fact]
    public void SemanticVersion_Constructor_RejectsInvalidPrereleaseAndMetadata()
    {
        var valid = new SemanticVersion(2, 0, 0, "rc.1", "build.42");
        Assert.Equal("2.0.0-rc.1", valid.NormalizedVersion);
        Assert.Equal("build.42", valid.BuildMetadata);

        Assert.Throws<ArgumentException>(() => new SemanticVersion(2, 0, 0, "rc.01"));
        Assert.Throws<ArgumentException>(() => new SemanticVersion(2, 0, 0, "beta!1"));
        Assert.Throws<ArgumentException>(() => new SemanticVersion(2, 0, 0, "beta..1"));
        Assert.Throws<ArgumentException>(() => new SemanticVersion(2, 0, 0, null, "bad+meta"));
    }

    [Theory]
    [InlineData("v02.0.0-beta.1")]
    [InlineData("v2.0.0-01")]
    [InlineData("v2.0.0-")]
    [InlineData("v2.0.0-beta.")]
    [InlineData("v2.0.0+")]
    public void SemanticVersion_TryParse_RejectsLeadingZerosAndEmptySegments(string malformed)
    {
        Assert.False(SemanticVersion.TryParse(malformed, out var parsed));
        Assert.Null(parsed);
    }

    [Fact]
    public void GitHubReleaseParser_EnforcesSymmetricPrereleaseFlagMetadataValidation()
    {
        string json = BuildReleaseArrayJson(
            new ReleaseSpec("v2.0.0", prerelease: false),
            new ReleaseSpec("v2.1.0", prerelease: true),       // Stable tag + prerelease=true -> reject everywhere
            new ReleaseSpec("v2.0.0-rc.1", prerelease: true),
            new ReleaseSpec("v2.2.0-rc.1", prerelease: false),  // RC tag + prerelease=false -> reject everywhere
            new ReleaseSpec("v2.0.0-beta.1", prerelease: true),
            new ReleaseSpec("v2.2.0-beta.1", prerelease: false), // Beta tag + prerelease=false -> reject everywhere
            new ReleaseSpec("v2.3.0-alpha.1", prerelease: true),
            new ReleaseSpec("v2.4.0", prerelease: false, draft: true),
            new ReleaseSpec("v2.4.0-rc.1", prerelease: true, draft: true),
            new ReleaseSpec("v2.4.0-beta.1", prerelease: true, draft: true)
        );

        var stableReleases = GitHubReleaseParser.ParseReleasesForChannel(json, UpdateChannel.Stable);
        var rcReleases = GitHubReleaseParser.ParseReleasesForChannel(json, UpdateChannel.PreRelease);
        var betaReleases = GitHubReleaseParser.ParseReleasesForChannel(json, UpdateChannel.DeveloperBeta);

        Assert.Single(stableReleases);
        Assert.Equal("2.0.0", stableReleases[0].Version.NormalizedVersion);

        Assert.Equal(new[] { "2.0.0", "2.0.0-rc.1" }, Array.ConvertAll(new List<UpdateReleaseInfo>(rcReleases).ToArray(), r => r.Version.NormalizedVersion));
        Assert.Equal(new[] { "2.0.0", "2.0.0-beta.1" }, Array.ConvertAll(new List<UpdateReleaseInfo>(betaReleases).ToArray(), r => r.Version.NormalizedVersion));
    }

    [Fact]
    public async Task PaginationAndClient_FetchesUpTo100ReleasesAndAvoidsStarvingOlderEligibleReleases()
    {
        Assert.EndsWith("per_page=100", UpdateSecurityPolicy.ReleasesApiUrl, StringComparison.Ordinal);

        var specs = new List<ReleaseSpec>();
        for (int i = 30; i >= 1; i--)
        {
            specs.Add(new ReleaseSpec($"v2.0.0-beta.{i}", prerelease: true));
        }
        specs.Add(new ReleaseSpec("v1.5.0-rc.2", prerelease: true));
        specs.Add(new ReleaseSpec("v1.5.0-alpha.9", prerelease: true));
        specs.Add(new ReleaseSpec("v1.4.0", prerelease: false, draft: true));
        specs.Add(new ReleaseSpec("v1.4.0", prerelease: false));

        string json = BuildReleaseArrayJson(specs.ToArray());

        Uri? requestedUri = null;
        string? sentETag = null;
        using var http = new HttpClient(new InterceptingHttpMessageHandler((req, _) =>
        {
            requestedUri = req.RequestUri;
            if (req.Headers.IfNoneMatch.Count > 0)
            {
                sentETag = req.Headers.IfNoneMatch.ToString();
                return new HttpResponseMessage(HttpStatusCode.NotModified);
            }

            var ok = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
            ok.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"etag-100\"");
            return ok;
        }));

        using var client = new GitHubReleaseClient(http, NullLogger<GitHubReleaseClient>.Instance);
        var first = await client.FetchReleasesAsync();
        Assert.True(first.IsSuccess);
        Assert.Equal(UpdateSecurityPolicy.ReleasesApiUrl, requestedUri?.ToString());
        Assert.Equal("\"etag-100\"", first.ETag);

        var second = await client.FetchReleasesAsync(eTag: first.ETag);
        Assert.True(second.IsSuccess);
        Assert.True(second.IsNotModified);
        Assert.Equal("\"etag-100\"", sentETag);

        // Even with 30+ newer Beta/Alpha/Draft releases ahead of it, Stable selects 1.4.0 and RC selects 1.5.0-rc.2.
        Assert.Equal("1.4.0", GitHubReleaseParser.SelectLatestReleaseForChannel(first.RawJson, UpdateChannel.Stable)?.Version.NormalizedVersion);
        Assert.Equal("1.5.0-rc.2", GitHubReleaseParser.SelectLatestReleaseForChannel(first.RawJson, UpdateChannel.PreRelease)?.Version.NormalizedVersion);
        Assert.Equal("2.0.0-beta.30", GitHubReleaseParser.SelectLatestReleaseForChannel(first.RawJson, UpdateChannel.DeveloperBeta)?.Version.NormalizedVersion);
    }

    [Fact]
    public void Parser_SelectLatestReleaseForChannel_FiltersDraftsUnknownsAndCrossChannelReleases()
    {
        string json = BuildReleaseArrayJson(
            new ReleaseSpec("v1.3.3", prerelease: false),
            new ReleaseSpec("v2.0.0-alpha.1", prerelease: true),
            new ReleaseSpec("v2.0.0-beta.2", prerelease: true),
            new ReleaseSpec("v2.0.0-rc.1", prerelease: true),
            new ReleaseSpec("v2.1.0", prerelease: false, draft: true),
            new ReleaseSpec("v2.2.0", prerelease: true) // Stable tag mistakenly marked prerelease=true must be rejected on all channels.
        );

        var stableLatest = GitHubReleaseParser.SelectLatestReleaseForChannel(json, UpdateChannel.Stable);
        var rcLatest = GitHubReleaseParser.SelectLatestReleaseForChannel(json, UpdateChannel.PreRelease);
        var betaLatest = GitHubReleaseParser.SelectLatestReleaseForChannel(json, UpdateChannel.DeveloperBeta);

        Assert.NotNull(stableLatest);
        Assert.Equal("1.3.3", stableLatest.Version.NormalizedVersion);
        Assert.Equal(ReleaseChannelClassification.Stable, stableLatest.ChannelClassification);

        Assert.NotNull(rcLatest);
        Assert.Equal("2.0.0-rc.1", rcLatest.Version.NormalizedVersion);
        Assert.Equal(ReleaseChannelClassification.PreRelease, rcLatest.ChannelClassification);

        Assert.NotNull(betaLatest);
        Assert.Equal("2.0.0-beta.2", betaLatest.Version.NormalizedVersion);
        Assert.Equal(ReleaseChannelClassification.DeveloperBeta, betaLatest.ChannelClassification);
    }

    [Fact]
    public void Parser_PrefersNewerStableOverOlderRcOrBeta()
    {
        string json = BuildReleaseArrayJson(
            new ReleaseSpec("v2.0.0-beta.3", prerelease: true),
            new ReleaseSpec("v2.0.0-rc.2", prerelease: true),
            new ReleaseSpec("v2.0.0", prerelease: false)
        );

        Assert.Equal("2.0.0", GitHubReleaseParser.SelectLatestReleaseForChannel(json, UpdateChannel.PreRelease)?.Version.NormalizedVersion);
        Assert.Equal("2.0.0", GitHubReleaseParser.SelectLatestReleaseForChannel(json, UpdateChannel.DeveloperBeta)?.Version.NormalizedVersion);
    }

    [Fact]
    public async Task UpdateService_NeverDowngradesAcrossChannelSwitchesAndUpgradesWhenNewerEligibleShips()
    {
        // 1. Developer Beta build (2.0.0-beta.2) switching to Stable (latest 1.3.3): no downgrade.
        using (var betaToStable = CreateUpdateService("2.0.0-beta.2", BuildReleaseArrayJson(
            new ReleaseSpec("v1.3.3", prerelease: false),
            new ReleaseSpec("v2.0.0-beta.2", prerelease: true))))
        {
            await betaToStable.Service.SetUpdateChannelAsync(false);
            var check = await betaToStable.Service.CheckForUpdatesAsync(isManual: true);
            Assert.True(check.IsSuccess);
            Assert.False(check.IsUpdateAvailable);
            Assert.Equal(UpdateStatus.UpToDate, betaToStable.Service.CurrentState.Status);
        }

        // 2. Developer Beta build (2.0.0-beta.2) switching to Pre-release: upgrades to 2.0.0-rc.1.
        using (var betaToRcUpgrade = CreateUpdateService("2.0.0-beta.2", BuildReleaseArrayJson(
            new ReleaseSpec("v1.3.3", prerelease: false),
            new ReleaseSpec("v2.0.0-beta.2", prerelease: true),
            new ReleaseSpec("v2.0.0-rc.1", prerelease: true))))
        {
            await betaToRcUpgrade.Service.SetUpdateChannelAsync(true, UpdateChannel.PreRelease);
            var check = await betaToRcUpgrade.Service.CheckForUpdatesAsync(isManual: true);
            Assert.True(check.IsSuccess);
            Assert.True(check.IsUpdateAvailable);
            Assert.Equal("2.0.0-rc.1", check.Release?.Version.NormalizedVersion);
        }

        // 3. Developer Beta build (2.0.0-beta.2) switching to Pre-release when highest stable/rc is older (1.4.0): no downgrade.
        using (var betaToRcNoDowngrade = CreateUpdateService("2.0.0-beta.2", BuildReleaseArrayJson(
            new ReleaseSpec("v1.4.0", prerelease: false),
            new ReleaseSpec("v1.4.0-rc.1", prerelease: true))))
        {
            await betaToRcNoDowngrade.Service.SetUpdateChannelAsync(true, UpdateChannel.PreRelease);
            var check = await betaToRcNoDowngrade.Service.CheckForUpdatesAsync(isManual: true);
            Assert.True(check.IsSuccess);
            Assert.False(check.IsUpdateAvailable);
        }

        // 4. Pre-release build (2.0.0-rc.1) switching to Stable when 1.3.3 is latest: no downgrade; upgrades once 2.0.0 ships.
        using (var rcToStable = CreateUpdateService("2.0.0-rc.1", BuildReleaseArrayJson(
            new ReleaseSpec("v1.3.3", prerelease: false),
            new ReleaseSpec("v2.0.0-rc.1", prerelease: true))))
        {
            await rcToStable.Service.SetUpdateChannelAsync(false);
            var beforeStable = await rcToStable.Service.CheckForUpdatesAsync(isManual: true);
            Assert.False(beforeStable.IsUpdateAvailable);

            rcToStable.ReleaseClient.RawJson = BuildReleaseArrayJson(
                new ReleaseSpec("v2.0.0-rc.1", prerelease: true),
                new ReleaseSpec("v2.0.0", prerelease: false));
            var afterStable = await rcToStable.Service.CheckForUpdatesAsync(isManual: true);
            Assert.True(afterStable.IsUpdateAvailable);
            Assert.Equal("2.0.0", afterStable.Release?.Version.NormalizedVersion);
        }
    }

    [Fact]
    public async Task UpdateService_SwitchingBackToStableClearsIneligibleCachedTestRelease()
    {
        string json = BuildReleaseArrayJson(
            new ReleaseSpec("v1.3.3", prerelease: false),
            new ReleaseSpec("v2.0.0-beta.1", prerelease: true));

        using var harness = CreateUpdateService("1.3.3", json);
        await harness.Service.SetUpdateChannelAsync(true, UpdateChannel.DeveloperBeta);

        var check = await harness.Service.CheckForUpdatesAsync(isManual: true);
        Assert.True(check.IsUpdateAvailable);
        Assert.Equal("2.0.0-beta.1", harness.Service.CurrentState.AvailableRelease?.Version.NormalizedVersion);

        // Opting out immediately clears the beta candidate via cached release re-evaluation.
        await harness.Service.SetUpdateChannelAsync(false);
        Assert.Equal(UpdateChannel.Stable, harness.Service.CurrentState.ActiveChannel);
        Assert.Null(harness.Service.CurrentState.AvailableRelease);
        Assert.Equal(UpdateStatus.UpToDate, harness.Service.CurrentState.Status);
    }

    [Fact]
    public async Task UpdateSettingsService_PersistsRestoresAndFallsBackSafelyWithoutLosingOtherSettings()
    {
        var paths = new TempStoragePathService(Path.Combine(_tempRoot, "SettingsPersistence"));
        paths.EnsureDirectoriesCreated();

        // Missing file -> defaults strictly to Stable (ReceiveTestUpdates=false, PreferredTestChannel=PreRelease).
        var service1 = new UpdateSettingsService(paths, NullLogger<UpdateSettingsService>.Instance);
        var initial = service1.GetSettings();
        Assert.False(initial.ReceiveTestUpdates);
        Assert.Equal(UpdateChannel.PreRelease, initial.PreferredTestChannel);
        Assert.Equal(UpdateChannel.Stable, initial.EffectiveChannel);

        // Opt into Developer Beta, adjust unrelated settings, toggle off, verify persistence across reload.
        await service1.UpdateAsync(s =>
        {
            s.AutoCheckEnabled = false;
            s.SkippedVersion = "1.3.2";
            s.ReceiveTestUpdates = true;
            s.PreferredTestChannel = UpdateChannel.DeveloperBeta;
        });
        await service1.UpdateAsync(s => s.ReceiveTestUpdates = false);

        var service2 = new UpdateSettingsService(paths, NullLogger<UpdateSettingsService>.Instance);
        var reloaded = service2.GetSettings();
        Assert.False(reloaded.ReceiveTestUpdates);
        Assert.Equal(UpdateChannel.DeveloperBeta, reloaded.PreferredTestChannel);
        Assert.Equal(UpdateChannel.Stable, reloaded.EffectiveChannel);
        Assert.False(reloaded.AutoCheckEnabled);
        Assert.Equal("1.3.2", reloaded.SkippedVersion);

        // Unrecognized string channel value on disk must fall back safely to Stable while preserving AutoCheckEnabled/SkippedVersion.
        string settingsPath = Path.Combine(paths.ConfigDirectory, "update_settings.json");
        await File.WriteAllTextAsync(settingsPath, """
            {
              "AutoCheckEnabled": false,
              "ReceiveTestUpdates": true,
              "PreferredTestChannel": "CanaryNightly",
              "SkippedVersion": "1.3.2"
            }
            """);

        var service3 = new UpdateSettingsService(paths, NullLogger<UpdateSettingsService>.Instance);
        var sanitized = service3.GetSettings();
        Assert.False(sanitized.ReceiveTestUpdates);
        Assert.Equal(UpdateChannel.PreRelease, sanitized.PreferredTestChannel);
        Assert.Equal(UpdateChannel.Stable, sanitized.EffectiveChannel);
        Assert.False(sanitized.AutoCheckEnabled);
        Assert.Equal("1.3.2", sanitized.SkippedVersion);

        // Numeric invalid value (0 = Stable stored as test preference with ReceiveTestUpdates=true) must also fail safe to Stable.
        await File.WriteAllTextAsync(settingsPath, """
            {
              "AutoCheckEnabled": false,
              "ReceiveTestUpdates": true,
              "PreferredTestChannel": 0,
              "SkippedVersion": "1.3.2"
            }
            """);

        var service4 = new UpdateSettingsService(paths, NullLogger<UpdateSettingsService>.Instance);
        var sanitizedNumeric = service4.GetSettings();
        Assert.False(sanitizedNumeric.ReceiveTestUpdates);
        Assert.Equal(UpdateChannel.Stable, sanitizedNumeric.EffectiveChannel);
        Assert.False(sanitizedNumeric.AutoCheckEnabled);
        Assert.Equal("1.3.2", sanitizedNumeric.SkippedVersion);
    }

    [Fact]
    public async Task SettingsViewModel_ManagesToggleMutualExclusivityAndChannelRestoration()
    {
        using var harness = CreateUpdateService("1.3.3", BuildReleaseArrayJson(new ReleaseSpec("v1.3.3", prerelease: false)));
        var vm = new SettingsViewModel(
            new StubLibraryManagerService(),
            themeManager: null,
            autoSyncService: null,
            updateService: harness.Service,
            updateLifecycle: null,
            dispatcher: null,
            logger: NullLogger<SettingsViewModel>.Instance);

        Assert.False(vm.ReceiveTestUpdates);
        Assert.Equal(UpdateChannel.Stable, vm.EffectiveUpdateChannel);
        Assert.Equal("Stable", vm.ActiveChannelDisplayName);
        Assert.False(vm.IsPreReleaseChannelSelected);
        Assert.False(vm.IsDeveloperBetaChannelSelected);

        // Turning test updates ON defaults initially to Pre-release.
        await vm.SetUpdateChannelAsync(true);
        Assert.True(vm.ReceiveTestUpdates);
        Assert.Equal(UpdateChannel.PreRelease, vm.EffectiveUpdateChannel);
        Assert.Equal("Pre-release", vm.ActiveChannelDisplayName);
        Assert.True(vm.IsPreReleaseChannelSelected);
        Assert.False(vm.IsDeveloperBetaChannelSelected);

        // Switching to Developer Beta enforces mutual exclusivity; false from WinUI radio uncheck is ignored.
        vm.IsPreReleaseChannelSelected = false;
        Assert.Equal(UpdateChannel.PreRelease, vm.EffectiveUpdateChannel);

        await vm.SetUpdateChannelAsync(true, UpdateChannel.DeveloperBeta);
        Assert.True(vm.ReceiveTestUpdates);
        Assert.Equal(UpdateChannel.DeveloperBeta, vm.EffectiveUpdateChannel);
        Assert.Equal("Developer Beta", vm.ActiveChannelDisplayName);
        Assert.False(vm.IsPreReleaseChannelSelected);
        Assert.True(vm.IsDeveloperBetaChannelSelected);

        // Toggling test updates OFF selects Stable cleanly, and toggling back ON restores Developer Beta.
        await vm.SetUpdateChannelAsync(false);
        Assert.False(vm.ReceiveTestUpdates);
        Assert.Equal(UpdateChannel.Stable, vm.EffectiveUpdateChannel);
        Assert.Equal("Stable", vm.ActiveChannelDisplayName);
        Assert.False(vm.IsPreReleaseChannelSelected);
        Assert.False(vm.IsDeveloperBetaChannelSelected);

        await vm.SetUpdateChannelAsync(true);
        Assert.True(vm.ReceiveTestUpdates);
        Assert.Equal(UpdateChannel.DeveloperBeta, vm.EffectiveUpdateChannel);
        Assert.Equal("Developer Beta", vm.ActiveChannelDisplayName);
        Assert.False(vm.IsPreReleaseChannelSelected);
        Assert.True(vm.IsDeveloperBetaChannelSelected);
    }

    [Theory]
    [InlineData("v2.0.0-rc.1", ReleaseChannelClassification.PreRelease)]
    [InlineData("v2.0.0-beta.1", ReleaseChannelClassification.DeveloperBeta)]
    public async Task SecurityVerification_AppliesStrictSha256AndTamperRejectionToTestChannels(
        string tag,
        ReleaseChannelClassification classification)
    {
        byte[] validBytes = Encoding.UTF8.GetBytes("river-test-installer-payload-" + tag);
        byte[] sameSizeTamperedBytes = (byte[])validBytes.Clone();
        sameSizeTamperedBytes[0] ^= 0xFF;

        string validHash = Convert.ToHexString(SHA256.HashData(validBytes)).ToLowerInvariant();
        string checksumContent = $"{validHash}  {UpdateSecurityPolicy.ExpectedInstallerFileName}";

        string goodInstallerPath = Path.Combine(_tempRoot, $"good-{tag}.exe");
        string tamperedInstallerPath = Path.Combine(_tempRoot, $"tampered-{tag}.exe");
        string truncatedInstallerPath = Path.Combine(_tempRoot, $"truncated-{tag}.exe");
        await File.WriteAllBytesAsync(goodInstallerPath, validBytes);
        await File.WriteAllBytesAsync(tamperedInstallerPath, sameSizeTamperedBytes);
        await File.WriteAllBytesAsync(truncatedInstallerPath, Encoding.UTF8.GetBytes("short"));

        var client = new FakeReleaseClient(BuildReleaseArrayJson(new ReleaseSpec(tag, prerelease: true)))
        {
            ChecksumFileContent = checksumContent
        };
        var verifier = new Sha256InstallerVerifier(client, authenticodeInspector: null, NullLogger<Sha256InstallerVerifier>.Instance);
        var semVer = SemanticVersion.Parse(tag);
        var release = new UpdateReleaseInfo
        {
            Version = semVer,
            TagName = tag,
            ReleaseName = $"River {tag}",
            PublishedAtUtc = DateTimeOffset.UtcNow,
            ReleaseNotes = "Test build notes",
            HtmlUrl = $"https://github.com/{UpdateSecurityPolicy.RepositoryOwner}/{UpdateSecurityPolicy.RepositoryName}/releases/tag/{tag}",
            InstallerAssetName = UpdateSecurityPolicy.ExpectedInstallerFileName,
            InstallerDownloadUrl = $"https://github.com/{UpdateSecurityPolicy.RepositoryOwner}/{UpdateSecurityPolicy.RepositoryName}/releases/download/{tag}/{UpdateSecurityPolicy.ExpectedInstallerFileName}",
            InstallerSizeBytes = validBytes.Length,
            ChecksumAssetName = UpdateSecurityPolicy.ExpectedChecksumFileName,
            ChecksumDownloadUrl = $"https://github.com/{UpdateSecurityPolicy.RepositoryOwner}/{UpdateSecurityPolicy.RepositoryName}/releases/download/{tag}/{UpdateSecurityPolicy.ExpectedChecksumFileName}",
            ApiDigestSha256 = validHash,
            ChannelClassification = classification
        };

        var validResult = await verifier.VerifyInstallerAsync(goodInstallerPath, release);
        Assert.True(validResult.IsValid);
        Assert.Equal(validHash, validResult.CalculatedSha256);

        var tamperedResult = await verifier.VerifyInstallerAsync(tamperedInstallerPath, release);
        Assert.False(tamperedResult.IsValid);
        Assert.Equal(validHash, tamperedResult.ExpectedSha256);
        Assert.NotEqual(validHash, tamperedResult.CalculatedSha256);
        Assert.Contains("Checksum verification failed", tamperedResult.FailureReason ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        var truncatedResult = await verifier.VerifyInstallerAsync(truncatedInstallerPath, release);
        Assert.False(truncatedResult.IsValid);
        Assert.Contains("incomplete", truncatedResult.FailureReason ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        // Off-origin installer download URL is rejected identically on test channels.
        var targetChannel = classification == ReleaseChannelClassification.PreRelease
            ? UpdateChannel.PreRelease
            : UpdateChannel.DeveloperBeta;
        string validReleaseJson = BuildReleaseArrayJson(new ReleaseSpec(tag, prerelease: true));
        string offOriginJson = validReleaseJson.Replace(
            $"https://github.com/{UpdateSecurityPolicy.RepositoryOwner}/{UpdateSecurityPolicy.RepositoryName}/releases/download/{tag}/{UpdateSecurityPolicy.ExpectedInstallerFileName}",
            "https://evil.example.com/River-Setup-x64.exe",
            StringComparison.Ordinal);
        Assert.Empty(GitHubReleaseParser.ParseReleasesForChannel(offOriginJson, targetChannel));

        // API digest mismatch against the checksum asset is rejected during SHA-256 verification.
        var digestMismatchRelease = new UpdateReleaseInfo
        {
            Version = release.Version,
            TagName = release.TagName,
            ReleaseName = release.ReleaseName,
            PublishedAtUtc = release.PublishedAtUtc,
            ReleaseNotes = release.ReleaseNotes,
            HtmlUrl = release.HtmlUrl,
            InstallerAssetName = release.InstallerAssetName,
            InstallerDownloadUrl = release.InstallerDownloadUrl,
            InstallerSizeBytes = release.InstallerSizeBytes,
            ChecksumAssetName = release.ChecksumAssetName,
            ChecksumDownloadUrl = release.ChecksumDownloadUrl,
            ApiDigestSha256 = new string('0', 64),
            ChannelClassification = release.ChannelClassification
        };
        var digestMismatchResult = await verifier.VerifyInstallerAsync(goodInstallerPath, digestMismatchRelease);
        Assert.False(digestMismatchResult.IsValid);

        // Missing checksum on both .sha256 asset and API digest is rejected on test channels.
        var noChecksumRelease = new UpdateReleaseInfo
        {
            Version = release.Version,
            TagName = release.TagName,
            ReleaseName = release.ReleaseName,
            PublishedAtUtc = release.PublishedAtUtc,
            ReleaseNotes = release.ReleaseNotes,
            HtmlUrl = release.HtmlUrl,
            InstallerAssetName = release.InstallerAssetName,
            InstallerDownloadUrl = release.InstallerDownloadUrl,
            InstallerSizeBytes = release.InstallerSizeBytes,
            ChecksumAssetName = null,
            ChecksumDownloadUrl = null,
            ApiDigestSha256 = null,
            ChannelClassification = release.ChannelClassification
        };
        var missingChecksumFile = Path.Combine(_tempRoot, $"nochecksum-{tag}.exe");
        await File.WriteAllBytesAsync(missingChecksumFile, validBytes);
        var noChecksumResult = await verifier.VerifyInstallerAsync(missingChecksumFile, noChecksumRelease);
        Assert.False(noChecksumResult.IsValid);
        Assert.False(File.Exists(missingChecksumFile));

        // Cross-release checksum URL scope mismatch is rejected cleanly on test channels.
        var mismatchedScopeRelease = new UpdateReleaseInfo
        {
            Version = release.Version,
            TagName = release.TagName,
            ReleaseName = release.ReleaseName,
            PublishedAtUtc = release.PublishedAtUtc,
            ReleaseNotes = release.ReleaseNotes,
            HtmlUrl = release.HtmlUrl,
            InstallerAssetName = release.InstallerAssetName,
            InstallerDownloadUrl = release.InstallerDownloadUrl,
            InstallerSizeBytes = release.InstallerSizeBytes,
            ChecksumAssetName = UpdateSecurityPolicy.ExpectedChecksumFileName,
            ChecksumDownloadUrl = $"https://github.com/{UpdateSecurityPolicy.RepositoryOwner}/{UpdateSecurityPolicy.RepositoryName}/releases/download/v1.3.3/{UpdateSecurityPolicy.ExpectedChecksumFileName}",
            ApiDigestSha256 = null,
            ChannelClassification = release.ChannelClassification
        };
        var scopeFile = Path.Combine(_tempRoot, $"badscope-{tag}.exe");
        await File.WriteAllBytesAsync(scopeFile, validBytes);
        var scopeResult = await verifier.VerifyInstallerAsync(scopeFile, mismatchedScopeRelease);
        Assert.False(scopeResult.IsValid);
        Assert.False(File.Exists(scopeFile));
    }

    [Fact]
    public async Task Concurrency_ChannelSwitchDuringInFlightCheck_PreventsStaleChannelResultAndPreservesChecking()
    {
        string json = BuildReleaseArrayJson(
            new ReleaseSpec("v1.3.3", prerelease: false),
            new ReleaseSpec("v2.0.0-beta.1", prerelease: true),
            new ReleaseSpec("v2.0.0-rc.1", prerelease: true));

        var fetchEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFetch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var harness = CreateControllableHarness("1.3.3", json);
        await harness.Service.SetUpdateChannelAsync(true, UpdateChannel.DeveloperBeta);

        harness.Client.OnFetchAsync = async _ =>
        {
            fetchEntered.TrySetResult();
            await releaseFetch.Task.ConfigureAwait(false);
        };

        var checkTask = harness.Service.CheckForUpdatesAsync(isManual: true);
        await fetchEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(UpdateStatus.Checking, harness.Service.CurrentState.Status);

        // User disables test updates (DeveloperBeta -> Stable) while network fetch is still in progress.
        await harness.Service.SetUpdateChannelAsync(false);
        Assert.Equal(UpdateChannel.Stable, harness.Service.CurrentState.ActiveChannel);
        Assert.Equal(UpdateStatus.Checking, harness.Service.CurrentState.Status);

        // Unblock fetch: result MUST evaluate against Stable (no v2.0.0-beta.1 leaked onto Stable).
        releaseFetch.SetResult();
        var checkResult = await checkTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(checkResult.IsSuccess);
        Assert.False(checkResult.IsUpdateAvailable);
        Assert.Null(checkResult.Release);
        Assert.Equal(UpdateChannel.Stable, harness.Service.CurrentState.ActiveChannel);
        Assert.Null(harness.Service.CurrentState.AvailableRelease);
        Assert.Equal(UpdateStatus.UpToDate, harness.Service.CurrentState.Status);
    }

    [Fact]
    public async Task Concurrency_ChannelSwitchFromStableToBetaDuringInFlightCheck_PublishesBetaRelease()
    {
        string json = BuildReleaseArrayJson(
            new ReleaseSpec("v1.3.3", prerelease: false),
            new ReleaseSpec("v2.0.0-beta.1", prerelease: true));

        var fetchEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFetch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var harness = CreateControllableHarness("1.3.3", json);
        harness.Client.OnFetchAsync = async _ =>
        {
            fetchEntered.TrySetResult();
            await releaseFetch.Task.ConfigureAwait(false);
        };

        var checkTask = harness.Service.CheckForUpdatesAsync(isManual: true);
        await fetchEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await harness.Service.SetUpdateChannelAsync(true, UpdateChannel.DeveloperBeta);
        Assert.Equal(UpdateStatus.Checking, harness.Service.CurrentState.Status);

        releaseFetch.SetResult();
        var checkResult = await checkTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(checkResult.IsSuccess);
        Assert.True(checkResult.IsUpdateAvailable);
        Assert.Equal("2.0.0-beta.1", checkResult.Release?.Version.NormalizedVersion);
        Assert.Equal(UpdateChannel.DeveloperBeta, harness.Service.CurrentState.ActiveChannel);
    }

    [Fact]
    public async Task Concurrency_ChannelSwitchInPostFetchWindow_ReevaluatesAtomicallyUnderNewChannel()
    {
        string json = BuildReleaseArrayJson(
            new ReleaseSpec("v1.3.3", prerelease: false),
            new ReleaseSpec("v2.0.0-beta.1", prerelease: true));

        var paths = new TempStoragePathService(Path.Combine(_tempRoot, "PostFetchRace"));
        paths.EnsureDirectoriesCreated();
        var baseSettings = new UpdateSettingsService(paths, NullLogger<UpdateSettingsService>.Instance);

        var postFetchWriteDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowEvalResume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int cacheWriteHookArmed = 1;

        var spySettings = new InterceptingSettingsService(baseSettings);

        var client = new FakeReleaseClient(json);
        using var downloader = new InstallerDownloadService(paths, new HttpClient(new StubEmptyHttpMessageHandler()));
        var verifier = new Sha256InstallerVerifier(client);
        var launcher = new FallbackInstallerLauncher();
        using var service = new UpdateService(spySettings, client, downloader, verifier, launcher, new StubAppEnvironment("1.3.3"));

        await service.SetUpdateChannelAsync(true, UpdateChannel.DeveloperBeta);

        // Arm hook only AFTER initial channel setup so the next UpdateAsync (post-fetch cache persist) pauses cleanly.
        spySettings.OnAfterUpdateAsync = async () =>
        {
            if (Interlocked.Exchange(ref cacheWriteHookArmed, 0) == 1)
            {
                postFetchWriteDone.TrySetResult();
                await allowEvalResume.Task.ConfigureAwait(false);
            }
        };

        var checkTask = service.CheckForUpdatesAsync(isManual: true);
        await postFetchWriteDone.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Channel switches from DeveloperBeta to Stable AFTER cache write completes and BEFORE CheckForUpdatesAsync commits!
        await service.SetUpdateChannelAsync(false);
        allowEvalResume.SetResult();

        var checkResult = await checkTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(checkResult.IsSuccess);
        Assert.False(checkResult.IsUpdateAvailable);
        Assert.Null(checkResult.Release);
        Assert.Equal(UpdateChannel.Stable, service.CurrentState.ActiveChannel);
        Assert.Null(service.CurrentState.AvailableRelease);
        Assert.Equal(UpdateStatus.UpToDate, service.CurrentState.Status);
    }

    [Fact]
    public async Task Lifecycle_ChannelSwitchDuringDownload_CancelsAndPreventsIncompatiblePromotion()
    {
        string json = BuildReleaseArrayJson(
            new ReleaseSpec("v1.3.3", prerelease: false),
            new ReleaseSpec("v2.0.0-beta.1", prerelease: true));

        var downloadEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var harness = CreateControllableHarness("1.3.3", json);
        await harness.Service.SetUpdateChannelAsync(true, UpdateChannel.DeveloperBeta);

        var check = await harness.Service.CheckForUpdatesAsync(isManual: true);
        Assert.True(check.IsUpdateAvailable);

        harness.DownloadService.OnDownloadAsync = async (_, _, ct) =>
        {
            downloadEntered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
            return string.Empty;
        };

        var downloadTask = harness.Service.DownloadUpdateAsync();
        await downloadEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(UpdateStatus.Downloading, harness.Service.CurrentState.Status);

        // User opts back to Stable mid-download: download cancels safely and Beta never becomes installable.
        await harness.Service.SetUpdateChannelAsync(false);
        await downloadTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(UpdateChannel.Stable, harness.Service.CurrentState.ActiveChannel);
        Assert.Equal(UpdateStatus.UpToDate, harness.Service.CurrentState.Status);
        Assert.Null(harness.Service.CurrentState.AvailableRelease);
        Assert.False(harness.Service.CurrentState.IsDownloadedAndVerified);
        Assert.Null(harness.Service.CurrentState.DownloadedInstallerPath);
        Assert.Null(harness.Settings.GetSettings().DownloadedInstallerPath);
    }

    [Fact]
    public async Task Lifecycle_ChannelSwitchDuringVerification_DiscardsAndDeletesIncompatibleBinary()
    {
        string json = BuildReleaseArrayJson(
            new ReleaseSpec("v1.3.3", prerelease: false),
            new ReleaseSpec("v2.0.0-beta.1", prerelease: true));

        var verifyEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var harness = CreateControllableHarness("1.3.3", json);
        await harness.Service.SetUpdateChannelAsync(true, UpdateChannel.DeveloperBeta);
        await harness.Service.CheckForUpdatesAsync(isManual: true);

        string tempExe = Path.Combine(harness.DownloadService.UpdatesTempDirectory, "River-Setup-x64-v2.0.0-beta.1.exe");

        harness.DownloadService.OnDownloadAsync = async (_, _, _) =>
        {
            Directory.CreateDirectory(harness.DownloadService.UpdatesTempDirectory);
            await File.WriteAllBytesAsync(tempExe, Encoding.UTF8.GetBytes("beta-binary")).ConfigureAwait(false);
            return tempExe;
        };
        harness.Verifier.OnVerifyAsync = async (path, _, ct) =>
        {
            verifyEntered.TrySetResult();
            // Simulate verification completing right after channel switch instead of throwing on late cancel token.
            var cancelTcs = new TaskCompletionSource();
            using var reg = ct.Register(() => cancelTcs.TrySetResult());
            await cancelTcs.Task.ConfigureAwait(false);
            return new UpdateVerificationResult
            {
                IsValid = true,
                CalculatedSha256 = new string('b', 64),
                ExpectedSha256 = new string('b', 64),
                ChecksumSource = "Test"
            };
        };

        var dlTask = harness.Service.DownloadUpdateAsync();
        await verifyEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(UpdateStatus.Verifying, harness.Service.CurrentState.Status);

        await harness.Service.SetUpdateChannelAsync(false);
        await dlTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(UpdateChannel.Stable, harness.Service.CurrentState.ActiveChannel);
        Assert.False(harness.Service.CurrentState.IsDownloadedAndVerified);
        Assert.Null(harness.Service.CurrentState.AvailableRelease);
        Assert.False(File.Exists(tempExe));
        Assert.Null(harness.Settings.GetSettings().DownloadedInstallerPath);
        Assert.Null(harness.Settings.GetSettings().DownloadedInstallerVersion);
    }

    [Fact]
    public async Task Lifecycle_ChannelSwitchWhenReadyToInstall_DeletesIncompatibleInstallerAndClearsSettings()
    {
        string json = BuildReleaseArrayJson(
            new ReleaseSpec("v1.3.3", prerelease: false),
            new ReleaseSpec("v2.0.0-rc.1", prerelease: true));

        using var harness = CreateControllableHarness("1.3.3", json);
        await harness.Service.SetUpdateChannelAsync(true, UpdateChannel.PreRelease);
        await harness.Service.CheckForUpdatesAsync(isManual: true);

        string tempExe = Path.Combine(harness.DownloadService.UpdatesTempDirectory, "River-Setup-x64-v2.0.0-rc.1.exe");

        harness.DownloadService.OnDownloadAsync = async (_, _, _) =>
        {
            Directory.CreateDirectory(harness.DownloadService.UpdatesTempDirectory);
            await File.WriteAllBytesAsync(tempExe, Encoding.UTF8.GetBytes("rc-installer")).ConfigureAwait(false);
            return tempExe;
        };
        harness.Verifier.OnVerifyAsync = (_, _, _) => Task.FromResult(new UpdateVerificationResult
        {
            IsValid = true,
            ExpectedSha256 = new string('c', 64),
            CalculatedSha256 = new string('c', 64),
            ChecksumSource = "Test"
        });

        await harness.Service.DownloadUpdateAsync();
        Assert.Equal(UpdateStatus.ReadyToInstall, harness.Service.CurrentState.Status);
        Assert.True(File.Exists(tempExe));
        Assert.Equal("2.0.0-rc.1", harness.Settings.GetSettings().DownloadedInstallerVersion);

        // Switching to Stable must remove ReadyToInstall RC update, clear settings metadata, and delete the file.
        await harness.Service.SetUpdateChannelAsync(false);

        Assert.Equal(UpdateChannel.Stable, harness.Service.CurrentState.ActiveChannel);
        Assert.Equal(UpdateStatus.UpToDate, harness.Service.CurrentState.Status);
        Assert.Null(harness.Service.CurrentState.AvailableRelease);
        Assert.False(harness.Service.CurrentState.IsDownloadedAndVerified);
        Assert.Null(harness.Service.CurrentState.DownloadedInstallerPath);
        Assert.False(File.Exists(tempExe));
        var persisted = harness.Settings.GetSettings();
        Assert.Null(persisted.DownloadedInstallerPath);
        Assert.Null(persisted.DownloadedInstallerVersion);
        Assert.Null(persisted.DownloadedInstallerSha256);

        var installAttempt = await harness.Service.InstallVerifiedUpdateAsync();
        Assert.Equal(InstallerLaunchStatus.FileNotFound, installAttempt.Status);
    }

    [Fact]
    public async Task Lifecycle_ChannelSwitchDuringInstallationInitiated_DoesNotInterruptOrDeleteActiveInstaller()
    {
        string json = BuildReleaseArrayJson(
            new ReleaseSpec("v1.3.3", prerelease: false),
            new ReleaseSpec("v2.0.0-beta.1", prerelease: true));

        var launchEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLaunch = new TaskCompletionSource<InstallerLaunchStatus>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var harness = CreateControllableHarness("1.3.3", json);
        await harness.Service.SetUpdateChannelAsync(true, UpdateChannel.DeveloperBeta);
        await harness.Service.CheckForUpdatesAsync(isManual: true);

        string tempExe = Path.Combine(harness.DownloadService.UpdatesTempDirectory, "River-Setup-x64-v2.0.0-beta.1.exe");

        harness.DownloadService.OnDownloadAsync = async (_, _, _) =>
        {
            Directory.CreateDirectory(harness.DownloadService.UpdatesTempDirectory);
            await File.WriteAllBytesAsync(tempExe, Encoding.UTF8.GetBytes("beta-installing")).ConfigureAwait(false);
            return tempExe;
        };
        harness.Verifier.OnVerifyAsync = (_, _, _) => Task.FromResult(new UpdateVerificationResult
        {
            IsValid = true,
            ExpectedSha256 = new string('d', 64),
            CalculatedSha256 = new string('d', 64),
            ChecksumSource = "Test"
        });
        harness.Launcher.OnLaunchAsync = async (_, _) =>
        {
            launchEntered.TrySetResult();
            var outcome = await releaseLaunch.Task.ConfigureAwait(false);
            return new InstallerLaunchResult { Status = outcome };
        };

        await harness.Service.DownloadUpdateAsync();
        bool shutdownRequested = false;
        var installTask = harness.Service.InstallVerifiedUpdateAsync(requestAppShutdown: () => shutdownRequested = true);
        await launchEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Channel switch while installer launch is active must NOT delete the installer binary or abort installation.
        await harness.Service.SetUpdateChannelAsync(false);
        Assert.True(File.Exists(tempExe));

        releaseLaunch.SetResult(InstallerLaunchStatus.Launched);
        var launchResult = await installTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(InstallerLaunchStatus.Launched, launchResult.Status);
        Assert.True(shutdownRequested);
        Assert.Equal(UpdateStatus.InstallationInitiated, harness.Service.CurrentState.Status);
        Assert.True(File.Exists(tempExe));

        // Even another channel switch after InstallationInitiated preserves InstallationInitiated and keeps file intact.
        await harness.Service.SetUpdateChannelAsync(true, UpdateChannel.PreRelease);
        Assert.Equal(UpdateStatus.InstallationInitiated, harness.Service.CurrentState.Status);
        Assert.True(File.Exists(tempExe));
    }

    [Fact]
    public async Task Lifecycle_UacCancelAfterChannelSwitch_CleansUpIncompatibleInstaller()
    {
        string json = BuildReleaseArrayJson(
            new ReleaseSpec("v1.3.3", prerelease: false),
            new ReleaseSpec("v2.0.0-beta.1", prerelease: true));

        var launchEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLaunch = new TaskCompletionSource<InstallerLaunchStatus>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var harness = CreateControllableHarness("1.3.3", json);
        await harness.Service.SetUpdateChannelAsync(true, UpdateChannel.DeveloperBeta);
        await harness.Service.CheckForUpdatesAsync(isManual: true);

        string tempExe = Path.Combine(harness.DownloadService.UpdatesTempDirectory, "River-Setup-x64-v2.0.0-beta.1.exe");
        harness.DownloadService.OnDownloadAsync = async (_, _, _) =>
        {
            Directory.CreateDirectory(harness.DownloadService.UpdatesTempDirectory);
            await File.WriteAllBytesAsync(tempExe, Encoding.UTF8.GetBytes("beta-uac")).ConfigureAwait(false);
            return tempExe;
        };
        harness.Verifier.OnVerifyAsync = (_, _, _) => Task.FromResult(new UpdateVerificationResult
        {
            IsValid = true,
            ExpectedSha256 = new string('f', 64),
            CalculatedSha256 = new string('f', 64),
            ChecksumSource = "Test"
        });
        harness.Launcher.OnLaunchAsync = async (_, _) =>
        {
            launchEntered.TrySetResult();
            return new InstallerLaunchResult { Status = await releaseLaunch.Task.ConfigureAwait(false) };
        };

        await harness.Service.DownloadUpdateAsync();
        var installTask = harness.Service.InstallVerifiedUpdateAsync();
        await launchEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await harness.Service.SetUpdateChannelAsync(false);
        Assert.True(File.Exists(tempExe));

        releaseLaunch.SetResult(InstallerLaunchStatus.UacCancelled);
        var result = await installTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(InstallerLaunchStatus.UacCancelled, result.Status);
        Assert.Equal(UpdateStatus.UpToDate, harness.Service.CurrentState.Status);
        Assert.Equal(UpdateChannel.Stable, harness.Service.CurrentState.ActiveChannel);
        Assert.Null(harness.Service.CurrentState.AvailableRelease);
        Assert.False(harness.Service.CurrentState.IsDownloadedAndVerified);
        Assert.False(File.Exists(tempExe));
        Assert.Null(harness.Settings.GetSettings().DownloadedInstallerPath);
    }

    [Fact]
    public async Task SnapshotCreation_DoesNotInvokeSettingsDiskOrLockOnDownloadProgressCallbacks()
    {
        string json = BuildReleaseArrayJson(
            new ReleaseSpec("v1.3.3", prerelease: false),
            new ReleaseSpec("v2.0.0-beta.1", prerelease: true));

        using var harness = CreateControllableHarness("1.3.3", json);
        await harness.Service.SetUpdateChannelAsync(true, UpdateChannel.DeveloperBeta);
        await harness.Service.CheckForUpdatesAsync(isManual: true);

        string tempExe = Path.Combine(harness.DownloadService.UpdatesTempDirectory, "River-Setup-x64-v2.0.0-beta.1.exe");

        var progressObservedSnapshots = new List<UpdateStateSnapshot>();
        var allProgressObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Service.StateChanged += snap =>
        {
            if (snap.Status == UpdateStatus.Downloading && snap.DownloadProgress != null && snap.DownloadProgress.BytesDownloaded > 0)
            {
                int count;
                lock (progressObservedSnapshots)
                {
                    progressObservedSnapshots.Add(snap);
                    count = progressObservedSnapshots.Count;
                }
                if (count >= 15)
                {
                    allProgressObserved.TrySetResult();
                }
            }
        };

        int baselineGetSettingsCalls = 0;
        int getSettingsDuringProgressWindow = 0;
        bool inProgressWindow = false;
        harness.Settings.OnGetSettingsCalled = () =>
        {
            if (Volatile.Read(ref inProgressWindow))
            {
                Interlocked.Increment(ref getSettingsDuringProgressWindow);
            }
            else
            {
                Interlocked.Increment(ref baselineGetSettingsCalls);
            }
        };

        harness.DownloadService.OnDownloadAsync = async (rel, progress, _) =>
        {
            Directory.CreateDirectory(harness.DownloadService.UpdatesTempDirectory);
            await File.WriteAllBytesAsync(tempExe, Encoding.UTF8.GetBytes("beta-progress")).ConfigureAwait(false);
            Volatile.Write(ref inProgressWindow, true);
            for (int i = 1; i <= 15; i++)
            {
                progress?.Report(new UpdateDownloadProgress
                {
                    ProgressRatio = i / 15.0,
                    BytesDownloaded = i * 1024L,
                    TotalBytes = 15 * 1024L
                });
            }
            await allProgressObserved.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            Volatile.Write(ref inProgressWindow, false);
            return tempExe;
        };
        harness.Verifier.OnVerifyAsync = (_, _, _) => Task.FromResult(new UpdateVerificationResult
        {
            IsValid = true,
            ExpectedSha256 = new string('e', 64),
            CalculatedSha256 = new string('e', 64),
            ChecksumSource = "Test"
        });

        // Also test DismissNotification executes zero GetSettings calls.
        int callsBeforeDismiss = harness.Settings.GetSettingsCallCount;
        harness.Service.DismissNotification();
        Assert.Equal(callsBeforeDismiss, harness.Settings.GetSettingsCallCount);

        await harness.Service.DownloadUpdateAsync();

        Assert.Equal(0, getSettingsDuringProgressWindow);
        Assert.NotEmpty(progressObservedSnapshots);
        Assert.All(progressObservedSnapshots, s =>
        {
            Assert.True(s.ReceiveTestUpdates);
            Assert.Equal(UpdateChannel.DeveloperBeta, s.PreferredTestChannel);
            Assert.Equal(UpdateChannel.DeveloperBeta, s.ActiveChannel);
        });
    }

    [Theory]
    [InlineData(false, UpdateChannel.PreRelease, UpdateChannel.Stable, null)]
    [InlineData(true, UpdateChannel.PreRelease, UpdateChannel.PreRelease, "2.0.0-rc.1")]
    [InlineData(true, UpdateChannel.DeveloperBeta, UpdateChannel.DeveloperBeta, "2.0.0-beta.2")]
    public async Task StartupCachedEvaluation_EvaluatesCacheAcrossAllChannelsWithoutNetworkRequests(
        bool receiveTestUpdates,
        UpdateChannel preferredChannel,
        UpdateChannel expectedActiveChannel,
        string? expectedAvailableVersion)
    {
        string cachedJson = BuildReleaseArrayJson(
            new ReleaseSpec("v1.3.3", prerelease: false),
            new ReleaseSpec("v2.0.0-alpha.1", prerelease: true),
            new ReleaseSpec("v2.0.0-rc.1", prerelease: true),
            new ReleaseSpec("v2.0.0-beta.2", prerelease: true));

        var paths = new TempStoragePathService(Path.Combine(_tempRoot, "Startup_" + Guid.NewGuid().ToString("N")));
        paths.EnsureDirectoriesCreated();

        var settingsService = new UpdateSettingsService(paths, NullLogger<UpdateSettingsService>.Instance);
        await settingsService.UpdateAsync(s =>
        {
            s.AutoCheckEnabled = true;
            s.ReceiveTestUpdates = receiveTestUpdates;
            s.PreferredTestChannel = preferredChannel;
            s.LastCheckedUtc = DateTimeOffset.UtcNow;
            s.LastSuccessfulCheckUtc = DateTimeOffset.UtcNow;
            s.CachedReleasesJson = cachedJson;
        });

        int networkFetchCalls = 0;
        var client = new ControllableReleaseClient(cachedJson)
        {
            OnFetchAsync = _ =>
            {
                Interlocked.Increment(ref networkFetchCalls);
                return Task.CompletedTask;
            }
        };
        using var downloader = new InstallerDownloadService(paths, new HttpClient(new StubEmptyHttpMessageHandler()));
        var verifier = new Sha256InstallerVerifier(client);
        var launcher = new FallbackInstallerLauncher();
        using var service = new UpdateService(
            settingsService,
            client,
            downloader,
            verifier,
            launcher,
            new StubAppEnvironment("1.3.3"),
            NullLogger<UpdateService>.Instance,
            startupDelay: TimeSpan.Zero,
            checkInterval: TimeSpan.FromHours(24));

        var evaluatedTcs = new TaskCompletionSource<UpdateStateSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.StateChanged += snap => evaluatedTcs.TrySetResult(snap);

        service.StartBackgroundScheduler();
        var evaluated = await evaluatedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await service.StopAsync();

        Assert.Equal(0, networkFetchCalls);
        Assert.Equal(expectedActiveChannel, evaluated.ActiveChannel);
        Assert.Equal(expectedAvailableVersion, evaluated.AvailableRelease?.Version.NormalizedVersion);
    }

    [Fact]
    public async Task UpgradePaths_BetaUserUpgradesWhenNewerStableShipsAndTolerantSettingsAliasesLoadCleanly()
    {
        // Developer Beta build (2.0.0-beta.2) switching to Stable upgrades cleanly once Stable 2.0.0 ships.
        using (var betaToStableUpgrade = CreateUpdateService("2.0.0-beta.2", BuildReleaseArrayJson(
            new ReleaseSpec("v1.3.3", prerelease: false),
            new ReleaseSpec("v2.0.0-beta.2", prerelease: true))))
        {
            await betaToStableUpgrade.Service.SetUpdateChannelAsync(false);
            Assert.False((await betaToStableUpgrade.Service.CheckForUpdatesAsync(isManual: true)).IsUpdateAvailable);

            betaToStableUpgrade.ReleaseClient.RawJson = BuildReleaseArrayJson(
                new ReleaseSpec("v2.0.0-beta.2", prerelease: true),
                new ReleaseSpec("v2.0.0", prerelease: false));
            var afterStable = await betaToStableUpgrade.Service.CheckForUpdatesAsync(isManual: true);
            Assert.True(afterStable.IsUpdateAvailable);
            Assert.Equal("2.0.0", afterStable.Release?.Version.NormalizedVersion);
        }

        // Tolerant converter aliases and malformed JSON tokens preserve unrelated preferences safely.
        var paths = new TempStoragePathService(Path.Combine(_tempRoot, "TolerantJson"));
        paths.EnsureDirectoriesCreated();
        string settingsPath = Path.Combine(paths.ConfigDirectory, "update_settings.json");

        await File.WriteAllTextAsync(settingsPath, """
            {
              "AutoCheckEnabled": false,
              "ReceiveTestUpdates": true,
              "PreferredTestChannel": "beta",
              "SkippedVersion": "2.0.0-beta.1"
            }
            """);
        var betaAlias = new UpdateSettingsService(paths).GetSettings();
        Assert.Equal(UpdateChannel.DeveloperBeta, betaAlias.PreferredTestChannel);
        Assert.Equal(UpdateChannel.DeveloperBeta, betaAlias.EffectiveChannel);

        await File.WriteAllTextAsync(settingsPath, """
            {
              "AutoCheckEnabled": false,
              "ReceiveTestUpdates": true,
              "PreferredTestChannel": { "unexpected": [1, 2] },
              "SkippedVersion": "2.0.0-beta.1"
            }
            """);
        var objFallback = new UpdateSettingsService(paths).GetSettings();
        Assert.False(objFallback.ReceiveTestUpdates);
        Assert.Equal(UpdateChannel.Stable, objFallback.EffectiveChannel);
        Assert.Equal(UpdateChannel.PreRelease, objFallback.PreferredTestChannel);
        Assert.False(objFallback.AutoCheckEnabled);
        Assert.Equal("2.0.0-beta.1", objFallback.SkippedVersion);
    }

    private UpdateServiceHarness CreateUpdateService(string installedVersion, string rawJson)
    {
        var paths = new TempStoragePathService(Path.Combine(_tempRoot, "Svc_" + Guid.NewGuid().ToString("N")));
        paths.EnsureDirectoriesCreated();

        var settings = new UpdateSettingsService(paths, NullLogger<UpdateSettingsService>.Instance);
        var client = new FakeReleaseClient(rawJson);
        var downloader = new InstallerDownloadService(
            paths,
            new HttpClient(new StubEmptyHttpMessageHandler()),
            NullLogger<InstallerDownloadService>.Instance);
        var verifier = new Sha256InstallerVerifier(client, null, NullLogger<Sha256InstallerVerifier>.Instance);
        var launcher = new FallbackInstallerLauncher();
        var env = new StubAppEnvironment(installedVersion);

        var service = new UpdateService(
            settings,
            client,
            downloader,
            verifier,
            launcher,
            env,
            NullLogger<UpdateService>.Instance);

        return new UpdateServiceHarness(service, client, downloader);
    }

    private ControllableHarness CreateControllableHarness(string installedVersion, string rawJson)
    {
        var paths = new TempStoragePathService(Path.Combine(_tempRoot, "Ctrl_" + Guid.NewGuid().ToString("N")));
        paths.EnsureDirectoriesCreated();

        var innerSettings = new UpdateSettingsService(paths, NullLogger<UpdateSettingsService>.Instance);
        var settings = new InterceptingSettingsService(innerSettings);
        var client = new ControllableReleaseClient(rawJson);
        var downloader = new ControllableDownloadService(Path.Combine(paths.TempDirectory, "Updates"));
        var verifier = new ControllableVerifier();
        var launcher = new ControllableLauncher();
        var service = new UpdateService(
            settings,
            client,
            downloader,
            verifier,
            launcher,
            new StubAppEnvironment(installedVersion),
            NullLogger<UpdateService>.Instance);

        return new ControllableHarness(service, settings, client, downloader, verifier, launcher);
    }

    private sealed record ReleaseSpec(
        string TagName,
        bool prerelease,
        bool draft = false,
        string? apiDigest = null);

    private static string BuildReleaseArrayJson(params ReleaseSpec[] specs)
    {
        var list = new List<object>();
        foreach (var spec in specs)
        {
            string tag = spec.TagName;
            string assetBaseUrl = $"https://github.com/{UpdateSecurityPolicy.RepositoryOwner}/{UpdateSecurityPolicy.RepositoryName}/releases/download/{tag}";
            var installerAsset = new Dictionary<string, object?>
            {
                ["name"] = UpdateSecurityPolicy.ExpectedInstallerFileName,
                ["size"] = 1024L * 1024L,
                ["browser_download_url"] = $"{assetBaseUrl}/{UpdateSecurityPolicy.ExpectedInstallerFileName}"
            };
            if (!string.IsNullOrEmpty(spec.apiDigest))
            {
                installerAsset["digest"] = spec.apiDigest;
            }

            var checksumAsset = new Dictionary<string, object?>
            {
                ["name"] = UpdateSecurityPolicy.ExpectedChecksumFileName,
                ["size"] = 96L,
                ["browser_download_url"] = $"{assetBaseUrl}/{UpdateSecurityPolicy.ExpectedChecksumFileName}"
            };

            list.Add(new
            {
                tag_name = tag,
                name = $"River {tag}",
                draft = spec.draft,
                prerelease = spec.prerelease,
                published_at = "2026-12-01T12:00:00Z",
                body = $"Notes for {tag}",
                html_url = $"https://github.com/{UpdateSecurityPolicy.RepositoryOwner}/{UpdateSecurityPolicy.RepositoryName}/releases/tag/{tag}",
                assets = new[] { installerAsset, checksumAsset }
            });
        }

        return JsonSerializer.Serialize(list);
    }

    private sealed class UpdateServiceHarness : IDisposable
    {
        public UpdateServiceHarness(UpdateService service, FakeReleaseClient releaseClient, InstallerDownloadService downloadService)
        {
            Service = service;
            ReleaseClient = releaseClient;
            DownloadService = downloadService;
        }

        public UpdateService Service { get; }
        public FakeReleaseClient ReleaseClient { get; }
        public InstallerDownloadService DownloadService { get; }

        public void Dispose()
        {
            Service.Dispose();
            DownloadService.Dispose();
        }
    }

    private sealed class FakeReleaseClient : IGitHubReleaseClient
    {
        public FakeReleaseClient(string rawJson)
        {
            RawJson = rawJson;
        }

        public string RawJson { get; set; }
        public string ChecksumFileContent { get; set; } = $"{new string('a', 64)}  {UpdateSecurityPolicy.ExpectedInstallerFileName}";

        public Task<GitHubReleasesFetchResult> FetchReleasesAsync(
            string? eTag = null,
            string? lastModified = null,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new GitHubReleasesFetchResult
            {
                IsSuccess = true,
                RawJson = RawJson,
                ETag = "\"etag-test\""
            });
        }

        public Task<string?> FetchChecksumFileAsync(
            string checksumAssetUrl,
            string expectedAssetName,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult<string?>(ChecksumFileContent);
        }
    }

    private sealed class ControllableHarness : IDisposable
    {
        public ControllableHarness(
            UpdateService service,
            InterceptingSettingsService settings,
            ControllableReleaseClient client,
            ControllableDownloadService downloadService,
            ControllableVerifier verifier,
            ControllableLauncher launcher)
        {
            Service = service;
            Settings = settings;
            Client = client;
            DownloadService = downloadService;
            Verifier = verifier;
            Launcher = launcher;
        }

        public UpdateService Service { get; }
        public InterceptingSettingsService Settings { get; }
        public ControllableReleaseClient Client { get; }
        public ControllableDownloadService DownloadService { get; }
        public ControllableVerifier Verifier { get; }
        public ControllableLauncher Launcher { get; }

        public void Dispose()
        {
            Service.Dispose();
        }
    }

    private sealed class InterceptingSettingsService : IUpdateSettingsService
    {
        private readonly IUpdateSettingsService _inner;
        private int _getSettingsCallCount;

        public InterceptingSettingsService(IUpdateSettingsService inner)
        {
            _inner = inner;
        }

        public int GetSettingsCallCount => Volatile.Read(ref _getSettingsCallCount);
        public Action? OnGetSettingsCalled { get; set; }
        public Func<Task>? OnAfterUpdateAsync { get; set; }

        public UpdateSettings GetSettings()
        {
            Interlocked.Increment(ref _getSettingsCallCount);
            OnGetSettingsCalled?.Invoke();
            return _inner.GetSettings();
        }

        public Task SaveSettingsAsync(UpdateSettings settings, CancellationToken cancellationToken = default) =>
            _inner.SaveSettingsAsync(settings, cancellationToken);

        public async Task UpdateAsync(Action<UpdateSettings> mutate, CancellationToken cancellationToken = default)
        {
            await _inner.UpdateAsync(mutate, cancellationToken).ConfigureAwait(false);
            if (OnAfterUpdateAsync != null)
            {
                await OnAfterUpdateAsync().ConfigureAwait(false);
            }
        }
    }

    private sealed class ControllableReleaseClient : IGitHubReleaseClient
    {
        public ControllableReleaseClient(string rawJson)
        {
            RawJson = rawJson;
        }

        public string RawJson { get; set; }
        public Func<CancellationToken, Task>? OnFetchAsync { get; set; }

        public async Task<GitHubReleasesFetchResult> FetchReleasesAsync(
            string? eTag = null,
            string? lastModified = null,
            CancellationToken cancellationToken = default)
        {
            if (OnFetchAsync != null)
            {
                await OnFetchAsync(cancellationToken).ConfigureAwait(false);
            }

            return new GitHubReleasesFetchResult
            {
                IsSuccess = true,
                RawJson = RawJson,
                ETag = "\"etag-ctrl\""
            };
        }

        public Task<string?> FetchChecksumFileAsync(
            string checksumAssetUrl,
            string expectedAssetName,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(null);
    }

    private sealed class ControllableDownloadService : IInstallerDownloadService
    {
        public ControllableDownloadService(string updatesTempDirectory)
        {
            UpdatesTempDirectory = updatesTempDirectory;
        }

        public string UpdatesTempDirectory { get; }
        public Func<UpdateReleaseInfo, IProgress<UpdateDownloadProgress>?, CancellationToken, Task<string>>? OnDownloadAsync { get; set; }

        public Task<string> DownloadInstallerAsync(
            UpdateReleaseInfo release,
            IProgress<UpdateDownloadProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            if (OnDownloadAsync != null)
            {
                return OnDownloadAsync(release, progress, cancellationToken);
            }

            return Task.FromResult(Path.Combine(UpdatesTempDirectory, $"River-Setup-x64-v{release.Version.NormalizedVersion}.exe"));
        }

        public void CleanupPartialDownloads()
        {
        }

        public void DeleteFileIfExists(string? filePath)
        {
            if (!string.IsNullOrWhiteSpace(filePath) && File.Exists(filePath))
            {
                File.Delete(filePath);
            }
        }
    }

    private sealed class ControllableVerifier : IInstallerVerifier
    {
        public Func<string, UpdateReleaseInfo, CancellationToken, Task<UpdateVerificationResult>>? OnVerifyAsync { get; set; }

        public Task<UpdateVerificationResult> VerifyInstallerAsync(
            string filePath,
            UpdateReleaseInfo release,
            CancellationToken cancellationToken = default)
        {
            if (OnVerifyAsync != null)
            {
                return OnVerifyAsync(filePath, release, cancellationToken);
            }

            return Task.FromResult(new UpdateVerificationResult
            {
                IsValid = true,
                ExpectedSha256 = new string('a', 64),
                CalculatedSha256 = new string('a', 64),
                ChecksumSource = "Test"
            });
        }
    }

    private sealed class ControllableLauncher : IInstallerLauncher
    {
        public Func<string, CancellationToken, Task<InstallerLaunchResult>>? OnLaunchAsync { get; set; }

        public Task<InstallerLaunchResult> LaunchInstallerAsync(
            string verifiedInstallerPath,
            CancellationToken cancellationToken = default)
        {
            if (OnLaunchAsync != null)
            {
                return OnLaunchAsync(verifiedInstallerPath, cancellationToken);
            }

            return Task.FromResult(new InstallerLaunchResult { Status = InstallerLaunchStatus.Launched });
        }
    }

    private sealed class InterceptingHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> _handler;

        public InterceptingHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> handler)
        {
            _handler = handler;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(_handler(request, cancellationToken));
        }
    }

    private sealed class StubAppEnvironment : IAppEnvironment
    {
        public StubAppEnvironment(string applicationVersion)
        {
            ApplicationVersion = applicationVersion;
        }

        public string ApplicationName => "River";
        public string ApplicationVersion { get; }
        public string FrameworkDescription => ".NET 10.0";
        public string OperatingSystem => "Windows 11";
        public string ProcessArchitecture => "X64";
        public bool Is64BitProcess => true;
    }

    private sealed class StubEmptyHttpMessageHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private sealed class TempStoragePathService : IStoragePathService
    {
        public TempStoragePathService(string root)
        {
            RootDataPath = root;
            DatabaseDirectory = Path.Combine(root, "Database");
            DatabaseFilePath = Path.Combine(DatabaseDirectory, "movietime.db");
            PostersDirectory = Path.Combine(root, "Cache", "Posters");
            BackdropsDirectory = Path.Combine(root, "Cache", "Backdrops");
            ThumbnailsDirectory = Path.Combine(root, "Cache", "Thumbnails");
            PreviewsDirectory = Path.Combine(root, "Cache", "Previews");
            LogsDirectory = Path.Combine(root, "Logs");
            ConfigDirectory = Path.Combine(root, "Config");
            NamingPatternsFilePath = Path.Combine(ConfigDirectory, "naming_patterns.json");
            TempDirectory = Path.Combine(root, "Temp");
        }

        public string RootDataPath { get; }
        public string DatabaseDirectory { get; }
        public string DatabaseFilePath { get; }
        public string PostersDirectory { get; }
        public string BackdropsDirectory { get; }
        public string ThumbnailsDirectory { get; }
        public string PreviewsDirectory { get; }
        public string LogsDirectory { get; }
        public string ConfigDirectory { get; }
        public string NamingPatternsFilePath { get; }
        public string TempDirectory { get; }

        public void EnsureDirectoriesCreated()
        {
            Directory.CreateDirectory(RootDataPath);
            Directory.CreateDirectory(DatabaseDirectory);
            Directory.CreateDirectory(ConfigDirectory);
            Directory.CreateDirectory(LogsDirectory);
            Directory.CreateDirectory(TempDirectory);
        }
    }

    private sealed class StubLibraryManagerService : IMLibraryManagerService
    {
        public IReadOnlyList<DriveStorageInfo> GetAvailableDrives() => Array.Empty<DriveStorageInfo>();
        public Task<IReadOnlyList<RegisteredMLibrary>> GetRegisteredLibrariesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<RegisteredMLibrary>>(Array.Empty<RegisteredMLibrary>());
        public Task<MLibraryRegistrationPreview> PreviewDriveRegistrationAsync(string driveName, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<RegisteredMLibrary> RegisterDriveLibraryAsync(string driveName, bool createFolder = false, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<RegisteredMLibrary> RegisterCustomLibraryPathAsync(string customPath, bool createFolder = false, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<bool> RemoveLibraryAsync(int id, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<bool> SetLibraryEnabledAsync(int id, bool isEnabled, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<LibraryImportResult> ScanLibrariesAsync(IReadOnlyList<int>? libraryIds = null, IProgress<LibraryImportProgress>? progress = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
