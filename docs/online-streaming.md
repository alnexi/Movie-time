# River Online Streaming Engine (2.0.1 Beta 1)

River's online streaming support is an opt-in subsystem inside a platform-agnostic core. This document
describes what the engine does, what it refuses to do, and what has actually been verified.

## Layered design

| Layer | Type | Responsibility |
|---|---|---|
| Address policy | `OnlineAddressPolicy` | Accepts only public HTTP/HTTPS URLs with no embedded credentials and no custom port. Rejects loopback, private, link-local, CGNAT, multicast and reserved addresses, `.local`-style host names, and non-web schemes. |
| Transport | `OnlineHttpTransport` | Cookie-free, proxy-free, bounded client with a 12 s request timeout, at most 5 redirects, no HTTP-to-HTTPS downgrade, and a connect callback that resolves DNS itself and refuses non-public addresses at connection time. |
| Probe | `OnlineMediaProbe` | Inspects a URL with `HEAD` (compatibility `GET` fallback that reads at most 4 KiB), classifies progressive/HLS/DASH by content type and extension, detects HTML pages, and extracts only explicitly published `<video>`/`<source>` URLs. |
| Provider adapters | `IOnlineSourceProvider`, `WebsiteSourceProvider` | Identify a site by registered domain, run the pinned extractor restricted to that site's extractor, and map its JSON into a source. A failing provider throws a classified error instead of affecting other providers. |
| Manifest inspection | `OnlineManifestInspector` | Parses HLS playlists and DASH manifests with size limits (256 KiB), rejects AES key tags, `ContentProtection`, DTDs, external entities and unsupported references, and reports declared qualities and live state. |
| Playback policy | `OnlinePlaybackPolicy` | Chooses LibVLC network caching per protocol (1.5 s for HLS/DASH, 0.8 s for progressive) instead of one fixed buffer configuration. |
| Playback | `IVlcPlayerService` / `VlcPlayerService` | Reuses River's existing LibVLC player, HUD, keyboard controls and multi-window routing. Online opens accept a validated URL plus at most `User-Agent` and `Referer` headers. |
| Playback monitor | `OnlinePlaybackMonitor` | Records time to the first LibVLC `Playing` state and rebuffer events for the current window only. |
| Diagnostics | `OnlineStreamException` | Fixed, user-facing messages per error category: URL, restricted address, DNS, network, timeout, TLS, redirect, authorization, not found, throttled, server, HTTP, extractor, dependency, manifest, unsupported, protected, storage, playback. |
| Transfers | `OnlineProgressiveTransfer`, `YtDlpExtractor` | Download only on explicit request. Direct files stream to a staging folder beside the destination; extracted sources are produced by the pinned yt-dlp binary. Partial data is removed on failure or cancellation. |

`OnlineMediaService` only orchestrates these units; the WinUI layer talks to `IOnlineMediaService` and
`IOnlineMediaDownloadManager`, never to a provider or extractor directly.

## Discovery pipeline

1. Parse and validate the URL (`OnlineAddressPolicy`).
2. Classify it as direct media, a manifest, or a website.
3. Match a registered provider by host, when there is one.
4. Otherwise probe response headers, then a tiny prefix, and look for explicit published media.
5. Inspect manifests for declared qualities and live state.
6. Select a playback strategy and open River's LibVLC player.
7. Record time-to-playing and rebuffer events for the quality panel.

Discovery is cancellable and bounded (55 s overall, 12 s per request, 45 s for the extractor).

## Playback strategies

- **Native LibVLC playback** — direct progressive media. Preferred whenever the engine can play it.
- **Resolved media playback** — provider or extractor resolves a direct URL, then LibVLC plays it with only
  the required `User-Agent`/`Referer` headers.
- **Website playback outside River** — when a site requires its own authorized player, the streaming screen
  offers **Open original link in browser** instead of pretending to resolve it. River does not embed a browser
  and does not bridge into website sessions.

Failures are reported once with a classified message. There is no silent switch to another engine, no infinite
retry, and a failing stream never closes or corrupts another playback window.

## Streaming versus downloading

Discovering, previewing, playing, buffering, pausing, seeking, changing quality and closing never save media.
Only **Download…** writes a file: it asks for a destination, asks again before replacing an existing file,
stages data beside the destination, reports progress, supports cancellation, validates disk space and removes
partial data. Downloads are never added to the library automatically.

## Quality and diagnostics

The playback panel shows the provider, the playback engine, the selected resolution (or `Auto quality`), the
LibVLC state, the measured time to the first `Playing` state, and the number of rebuffer events. Values that
LibVLC does not expose (throughput, buffer duration, dropped frames, rendered resolution) are shown as
`unavailable` rather than guessed.

## Compatibility matrix

Status reflects what was actually verified. A resolved URL is not the same as verified playback.

| Source category | Extraction | Playback engine | Status | Quality selection | Download |
|---|---|---|---|---|---|
| Direct progressive HTTP/HTTPS file | URL itself | LibVLC (`FromLocation`) | Verified by automated tests (URL/type/extension handling); playback not exercised in CI | Source quality | Direct transfer |
| Direct HLS/DASH manifest | URL itself | LibVLC adaptively | Verified parsing and rejection rules by automated tests; real playback not exercised in CI | Declared variants reported; LibVLC decides actual quality | Extractor transfer |
| YouTube | Pinned yt-dlp, `--use-extractors youtube` | LibVLC via resolved URL | Supported; resolution path implemented, live playback requires manual verification | Reported formats; extractor picks a playable one | Extractor transfer |
| Vimeo | Pinned yt-dlp, `--use-extractors Vimeo` | LibVLC via resolved URL | Supported; live playback requires manual verification | Reported formats | Extractor transfer |
| Dailymotion | Pinned yt-dlp, `--use-extractors Dailymotion` | LibVLC via resolved URL | Supported; live playback requires manual verification | Reported formats | Extractor transfer |
| Other public sites with explicit `<video>`/`<source>` tags | Conservative page inspection | LibVLC if the URL is playable | Partially supported | Not reported | Unavailable |
| Other public sites without explicit media | Pinned yt-dlp generic extractor | LibVLC via resolved URL | Partially supported; site support changes over time | Reported when available | Extractor transfer |
| DRM-protected services (Netflix, Disney+, Prime Video, …) | None | None | Not supported; River never extracts keys, decrypts, or bypasses paywalls | — | — |
| Sign-in-only or geo-restricted videos | None | None | Not supported; open the original link in your browser | — | — |

## Verified versus unverified

- **Automated tests** cover address policy, URL/type/extension classification, extractor JSON parsing and
  header filtering, DRM and protocol rejection, HLS/DASH manifest parsing and rejection, playback monitor
  bookkeeping, transfer staging/cleanup/cancellation, and streaming-versus-download isolation.
- **Not verified in CI**: real website extraction, real network playback, buffering behaviour, adaptive quality
  switching, and native Windows visual behaviour. Those require a manual check on a Windows x64 machine and are
  never claimed as verified by the test suite.

## Dependencies

- River bundles LibVLC 3.0.24 (through LibVLCSharp) for playback.
- Website extraction downloads the pinned yt-dlp `2026.12.06` Windows x64 executable from its official GitHub
  release on first use, verifies its size (23,634,477 bytes) and SHA-256
  (`ac8abef21e2c2a6a341cff7969b05497aad40390b22beb5ab1bd1cdcf8792df5`), and then executes it. The
  executable is standalone and does not need Python; it is not embedded in the installer, so direct media
  playback and all local features work without it.
- Each extractor run ignores machine configuration, plugin directories, browsers' cookies, remote components and
  proxy variables.

## Limitations

- No universal website support: extractors change as sites change, and the pinned binary is fixed per release.
- No DRM, key extraction, decryption, paywall or sign-in bypass. Protected sources are reported as protected.
- No embedded browser: sites that require their own player are opened externally, by the user's choice.
- Quality metrics are limited to what LibVLC exposes; resolution changes and dropped frames are not invented.
- Native Windows visual and playback verification of this beta is still a manual step.
