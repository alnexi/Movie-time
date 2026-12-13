using System;
using System.Linq;
using System.Net;
using MovieTime.Core.Streaming;

namespace MovieTime.Tests;

public sealed class OnlineStreamingEngineTests
{
    [Theory]
    [InlineData("https://cdn.example/video.mp4", true)]
    [InlineData("https://cdn.example/Video.MP4?Token=AbC", true)]
    [InlineData("http://cdn.example/live", true)]
    [InlineData("https://user:pass@cdn.example/video.mp4", false)]
    [InlineData("https://cdn.example:8443/video.mp4", false)]
    [InlineData("https://localhost/video.mp4", false)]
    [InlineData("https://192.168.1.10/video.mp4", false)]
    [InlineData("https://printer.local/video.mp4", false)]
    [InlineData("file:///C:/video.mp4", false)]
    [InlineData("ftp://cdn.example/video.mp4", false)]
    public void AddressPolicy_OnlyAcceptsPublicCredentialFreeWebAddresses(string value, bool expected)
    {
        Assert.Equal(expected, OnlineAddressPolicy.TryParse(value, out _));
    }

    [Theory]
    [InlineData("10.0.0.1", false)]
    [InlineData("127.0.0.1", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("172.20.0.1", false)]
    [InlineData("192.168.0.5", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("8.8.8.8", true)]
    [InlineData("::1", false)]
    [InlineData("fc00::1", false)]
    [InlineData("2001:4860:4860::8888", true)]
    public void AddressPolicy_RejectsPrivateInfrastructureAddresses(string value, bool expected)
    {
        Assert.Equal(expected, OnlineAddressPolicy.IsPublicAddress(IPAddress.Parse(value)));
    }

    [Fact]
    public void ManifestInspector_ParsesHlsVariantQualitiesAndVodState()
    {
        const string master = """
            #EXTM3U
            #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="a",URI="audio.m3u8"
            #EXT-X-STREAM-INF:BANDWIDTH=5000000,RESOLUTION=1920x1080
            1080/index.m3u8
            #EXT-X-STREAM-INF:BANDWIDTH=2500000,RESOLUTION=1280x720
            720/index.m3u8
            """;
        var result = OnlineManifestInspector.Inspect(master, OnlineMediaKind.Hls, new Uri("https://cdn.example/master.m3u8"));

        Assert.Equal(new[] { "1080p", "720p" }, result.Qualities.Select(q => q.Label));
        Assert.False(result.IsLive);
    }

    [Fact]
    public void ManifestInspector_DetectsLiveHlsAndAllowsUnencryptedKeys()
    {
        const string media = """
            #EXTM3U
            #EXT-X-KEY:METHOD=NONE
            #EXTINF:4.0,
            segment1.ts
            """;
        var result = OnlineManifestInspector.Inspect(media, OnlineMediaKind.Hls, new Uri("https://cdn.example/live/index.m3u8"));
        Assert.True(result.IsLive);
    }

    [Theory]
    [InlineData("#EXTM3U\n#EXT-X-KEY:METHOD=AES-128,URI=\"https://keys.example/k\"\n#EXTINF:4,\nsegment.ts")]
    [InlineData("#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1\nhttps://127.0.0.1/secret.m3u8")]
    [InlineData("#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1")]
    [InlineData("not a manifest")]
    public void ManifestInspector_RejectsProtectedUnsafeOrMalformedHls(string manifest)
    {
        var exception = Assert.Throws<OnlineStreamException>(() =>
            OnlineManifestInspector.Inspect(manifest, OnlineMediaKind.Hls, new Uri("https://cdn.example/master.m3u8")));
        Assert.True(exception.Code is OnlineStreamError.Protected or OnlineStreamError.RestrictedAddress or OnlineStreamError.Manifest);
    }

    [Fact]
    public void ManifestInspector_ParsesDashRepresentationsAndRejectsProtection()
    {
        const string mpd = """
            <?xml version="1.0" encoding="utf-8"?>
            <MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="static">
              <Period>
                <AdaptationSet>
                  <Representation id="1" bandwidth="3000000" width="1920" height="1080" />
                  <Representation id="2" bandwidth="1500000" width="1280" height="720" />
                </AdaptationSet>
              </Period>
            </MPD>
            """;
        var result = OnlineManifestInspector.Inspect(mpd, OnlineMediaKind.Dash, new Uri("https://cdn.example/manifest.mpd"));
        Assert.Equal(new[] { "1080p", "720p" }, result.Qualities.Select(q => q.Label));
        Assert.False(result.IsLive);

        const string protectedMpd = """
            <?xml version="1.0" encoding="utf-8"?>
            <MPD xmlns="urn:mpeg:dash:schema:mpd:2011">
              <Period><AdaptationSet><ContentProtection schemeIdUri="urn:uuid:edef8ba9" /></AdaptationSet></Period>
            </MPD>
            """;
        var exception = Assert.Throws<OnlineStreamException>(() =>
            OnlineManifestInspector.Inspect(protectedMpd, OnlineMediaKind.Dash, new Uri("https://cdn.example/manifest.mpd")));
        Assert.Equal(OnlineStreamError.Protected, exception.Code);
    }

    [Fact]
    public void ManifestInspector_RejectsOversizedManifests()
    {
        var oversized = "#EXTM3U\n" + new string('#', 300_000);
        var exception = Assert.Throws<OnlineStreamException>(() =>
            OnlineManifestInspector.Inspect(oversized, OnlineMediaKind.Hls, new Uri("https://cdn.example/master.m3u8")));
        Assert.Equal(OnlineStreamError.Manifest, exception.Code);
    }

    [Fact]
    public void PlaybackMonitor_CountsRebuffersOnlyAfterFirstEnginePlayingState()
    {
        var monitor = new OnlinePlaybackMonitor();
        monitor.Reset();

        monitor.Buffering(true);
        monitor.Buffering(false);
        Assert.Equal(0, monitor.Snapshot().RebufferCount);
        Assert.Null(monitor.Snapshot().TimeToPlaying);

        monitor.Playing();
        Assert.NotNull(monitor.Snapshot().TimeToPlaying);
        Assert.False(monitor.Snapshot().IsBuffering);

        monitor.Buffering(true);
        Assert.True(monitor.Snapshot().IsBuffering);
        monitor.Buffering(false);
        Assert.Equal(1, monitor.Snapshot().RebufferCount);
        monitor.Buffering(false);
        Assert.Equal(1, monitor.Snapshot().RebufferCount);
    }

    [Theory]
    [InlineData(OnlineMediaKind.Hls, 1500)]
    [InlineData(OnlineMediaKind.Dash, 1500)]
    [InlineData(OnlineMediaKind.Progressive, 800)]
    public void PlaybackPolicy_UsesProtocolSpecificNetworkCache(OnlineMediaKind kind, int expected)
    {
        Assert.Equal(expected, OnlinePlaybackPolicy.NetworkCacheMilliseconds(kind));
    }

    [Fact]
    public void StreamException_MapsStatusCodesAndNeverEchoesUrls()
    {
        Assert.Equal(OnlineStreamError.Authorization, OnlineStreamException.FromStatus(HttpStatusCode.Forbidden));
        Assert.Equal(OnlineStreamError.NotFound, OnlineStreamException.FromStatus(HttpStatusCode.NotFound));
        Assert.Equal(OnlineStreamError.Throttled, OnlineStreamException.FromStatus((HttpStatusCode)429));
        Assert.Equal(OnlineStreamError.Server, OnlineStreamException.FromStatus(HttpStatusCode.BadGateway));
        foreach (var code in Enum.GetValues<OnlineStreamError>())
        {
            var message = OnlineStreamException.Describe(code);
            Assert.False(string.IsNullOrWhiteSpace(message));
            Assert.DoesNotContain("http://", message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("https://", message, StringComparison.OrdinalIgnoreCase);
        }
    }
}
