# River

<p align="center">
  <img src="src/MovieTime.App/Assets/Square256x256Logo.png" alt="River Logo" width="128" height="128" />
</p>

<p align="center">
  <strong>A dark, cinematic, offline-first media library and desktop video player for Windows.</strong>
</p>

<p align="center">
  <a href="https://github.com/alnexi/Movie-time"><img src="https://img.shields.io/badge/Windows-10%20%7C%2011%20(x64)-0078D7?logo=windows" alt="Windows 10 and 11 x64" /></a>
  <a href="https://dotnet.microsoft.com/"><img src="https://img.shields.io/badge/.NET-10.0%20LTS%20(x64)-512BD4?logo=dotnet" alt=".NET 10" /></a>
  <a href="https://learn.microsoft.com/en-us/windows/apps/winui/winui3/"><img src="https://img.shields.io/badge/WinUI%203-Windows%20App%20SDK%201.7-0078D7" alt="WinUI 3" /></a>
  <a href="https://github.com/alnexi/Movie-time/releases/tag/v2.2.1-beta.1"><img src="https://img.shields.io/badge/Developer%20Beta-v2.2.1--beta.1-blue" alt="Developer Beta v2.2.1-beta.1" /></a>
  <a href="https://github.com/alnexi/Movie-time/actions/workflows/windows-ci.yml"><img src="https://img.shields.io/badge/Automated%20Tests-Windows%20CI-brightgreen" alt="Windows CI tests" /></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/License-MIT-blue.svg" alt="MIT License" /></a>
</p>

---

## What is River?

**River** is a native Windows application built for movie and television lovers who curate their own media collections on local hard drives and network storage. It combines the visual elegance of a premium streaming service with the independence, speed, and privacy of a standalone desktop player.

River’s library and watch history remain local. There are no cloud accounts, subscription paywalls, or tracking telemetry. Local media files are never modified by library management or playback. Optional online streaming uses public HTTP/HTTPS sources only when you explicitly request playback; online sources are not added to the local library, and downloads are saved only after you explicitly choose a destination.

<p align="center">
  <img src="src/MovieTime.App/Assets/Theme/night_scene_clean.png" alt="River Night Theme Scene" width="85%" />
</p>

---

## Key Features

### 1. Local-First & Privacy-Focused
- **Local-First Library**: Library browsing, organization, playlists, and local playback remain available offline; internet is used only for optional online streams and network-backed app services.
- **Local SQLite Database**: Stores local-library metadata, collections, playlists, and resume progress in an embedded, high-performance WAL-mode SQLite database located at `%LocalAppData%\MovieTime`. Online sources are kept separate.
- **Absolute Data Safety**: River never moves, renames, deletes, or modifies local media files during indexing or playback. Removing a folder or library unregisters it from the database without touching physical files. Online playback does not save media; downloads require an explicit action and destination.

### 2. Dark Cinematic Visual Identity
- **Liquid Glass Design System**: Deep translucent acrylic surfaces, subtle specular rim lighting, and chromatic dispersion gradients engineered specifically for dark room viewing.
- **Ambient Billboard Hero Banner**: Edge-to-edge cinematic banner with smooth vignette shading highlighting featured and recently added titles.
- **Dynamic Content Shelves**: Horizontal rows for "Continue Watching" (with instant resume position bars) and "Recently Added" titles.
- **Theatrical Poster Grid**: Standard 2:3 vertical aspect ratio cards with smooth hover scaling, selection glow, and technical quality badges (`4K HDR`, `1080p HD`).
- **Quick-Action Dialogs**: Instant play or inspect options directly from poster cards without disruptive full-screen page transitions.

### 3. Native Embedded Video Player
- **LibVLC Engine with Hardware Decoding**: Built directly on native LibVLC 3.0.24 via LibVLCSharp, providing smooth, hardware-accelerated playback for virtually every container and codec (`MKV`, `MP4`, `AVI`, `MOV`, `HEVC/H.265`, `H.264`, `AV1`, `VP9`, `10-bit HDR`).
- **Native Window Integration**: Plays inside River's main interface or a dedicated River playback window, with no third-party VLC output window.
- **Customizable Player HUD**: Clean, auto-hiding playback controls featuring a draggable timeline scrubber, elapsed/remaining time indicators, media stream information, and switchable **Tinted** (minimal contrast, default) and **Transparent** (classic Liquid Glass) HUD appearances under **Settings → Player**. New installations default to the recommended **75%** HUD size, saved sizes are preserved, and the configured size scales both Classic and Minimal modes. For TV episodes, an explicit **Next Episode** action appears with 90 seconds or less remaining when the next library episode is available.
- **Modern Audio & Subtitle Menus**: Track menus use the same Glass/Tinted HUD surfaces, corner radii, typography and spacing, with a bright active-track indicator, hover/pressed states and subtle open/close motion. Embedded and external tracks, subtitle disabling (`Off`), and existing preferences are preserved.
- **Compact Keyboard Feedback**: Volume, seek and playback-speed keyboard adjustments show a small animated indicator with the resulting volume percentage, seek direction and seconds, or playback speed. The indicator updates in place for repeated input and dismisses after 0.75 seconds without another adjustment instead of revealing the full HUD.
- **Floating Mini Player**: Entering Mini Player mode keeps the original River playback window open and alive, showing **Video moved to Mini Player**, and presents the same video in a separate, compact, borderless floating window (default 320×180, one third of the previous size) with clearly rounded corners and matching rounded video clipping. It stays above other windows (switchable under **Settings → Player**), moves by dragging its video, and resizes from its edges or corners while preserving the video's aspect ratio within sensible limits; monitor changes, DPI scaling and edges keep it in a usable visible desktop area. Its Classic-inspired HUD shows only **rewind 10 seconds**, **play/pause**, **forward 10 seconds** and **restore**: it fades in when the pointer enters or moves over the mini player, hides after a short inactivity period, and follows the Glass/Tinted HUD appearance. Restore returns the same video to the same original playback window without opening a new window, and entering or leaving mini mode never creates a second LibVLC session, restarts the video, resets the position, interrupts the audio or loses your track, speed and volume choices. Each playback window has its own mini player; **Shift+M** toggles it and **Esc** restores the original window.
- **Comprehensive Audio & Subtitle Control**:
  - Switch between embedded audio streams or attach external audio files (`.mka`, `.aac`, `.mp3`) with `±100ms` sync adjustment.
  - Switch embedded subtitle tracks or load external subtitle files (`.srt`, `.ass`, `.ssa`, `.vtt`, `.sub`).
  - Customizable subtitle appearance: adjustable font size (22pt to 52pt), high-contrast colors (White, Yellow, Cyan, Green), and outline thickness.
- **Volume Boost & Speed Tuning**: Clean volume slider with up to 200% software amplification and speed control from 0.1x to 2.0x in 0.1x steps.
- **Full Keyboard Control**:
  - `Space` / `K`: Play / Pause
  - `J` / `L`: Seek backward / forward 10 seconds
  - `Left` / `Right`: Seek backward / forward 5 seconds
  - `0`–`9`: Jump to 0%–90% of video duration
  - `Up` / `Down`: Adjust volume in 5% steps
  - `M`: Mute / Unmute
  - `Shift+M`: Enter / leave the Floating Mini Player
  - `[` / `]`: Decrease / increase playback speed by 0.1x
  - `F` / `Alt+Enter`: Toggle edge-to-edge fullscreen
  - `Esc`: Exit player and return to media details

#### Online Streaming
- Online Streaming is optional and never required for local playback. Play direct HTTP/HTTPS video URLs, HLS (`.m3u8`) and DASH (`.mpd`) manifests, or supported public website links, then decide whether to play or save. The engine is documented in [`docs/online-streaming.md`](docs/online-streaming.md).
- Discovery is a pipeline, not one resolver: public-address policy, safe probing, provider adapters (YouTube, Vimeo, Dailymotion), manifest inspection, playback-strategy selection, and explicit transfers are separate services. Website extraction uses a pinned yt-dlp executable whose SHA-256 and size are verified before first use.
- Online media uses the same LibVLC player, controls, HUD and multi-window behavior as local playback, with protocol-aware network caching, buffering state, bounded retries and injected-only `User-Agent`/`Referer` headers. Online sources stay separate from library records and local watch progress.
- Playing never saves media. **Download…** is the only action that writes a file: choose a destination, confirm replacement, watch progress, or cancel; failed and canceled transfers leave no partial media behind.
- Website compatibility varies by site. River does not bypass DRM, sign-in, paywalls or access restrictions, and it does not claim universal support. The supported-source matrix lists what was actually verified.

### 4. Smart Library Management (`MLibrary`)
- **Multi-Drive Architecture**: Automatically enumerates all available internal and external drives (`C:`, `D:`, `E:`) and organizes media into isolated `MLibrary` root directories (e.g., `D:\MLibrary`).
- **Live Background Auto-Sync**: Uses a 64KB-buffer `FileSystemWatcher` combined with a 2-second debouncing queue to detect added, removed, or modified media in real time, updating the UI instantly without manual refreshes.
- **Missing Media Reconciliation**: Intelligently identifies relocated or renamed files by matching size and timestamp signatures, preserving entity relationships, watch history, and resume checkpoints. Temporarily missing files (e.g., from an unplugged external hard drive) are hidden safely without triggering mass database deletions.

### 5. Movies & TV Shows Organization
- **Heuristic Filename Parser**: Deterministically recognizes scene releases, standard episode naming (`S01E08`, `1x08`, `Season 1 Episode 8`), multi-episode packages (`S01E08E09`), special features, and technical tags (`REMUX`, `BluRay`, `x265`, `HDR`).
- **Hierarchical TV Navigation**: Dedicated TV Shows section with series overviews, interactive season tabs, and 16:9 episode cards featuring durations, quality badges, and thumbnail previews.
- **Multi-Cut Support**: Handles multiple local video files for the same title (e.g., Theatrical vs. Director's Cut) and lets you choose your preferred version directly from the details view.

### 6. Interactive Pixel-Art Theme Experience
- **Handcrafted Boat Scene**: Features an authentic retro pixel-art wooden sailboat bobbing on water with an interactive seagull.
- **Continuous 0%–100% Celestial Transition**: Slide dynamically between Day, Twilight, and Night themes. The water, sky, reflections, and palette shift in real time with 8x8 Bayer ordered dithering and mouse-reactive parallax depth.

<p align="center">
  <img src="src/MovieTime.App/Assets/Theme/day_scene_clean.png" alt="Day Scene" width="45%" />
  &nbsp;&nbsp;
  <img src="src/MovieTime.App/Assets/Theme/twilight_scene_clean.png" alt="Twilight Scene" width="45%" />
</p>

### 7. Windows Integration & Native Auto-Updates
- **Universal "Open With"**: Registered in Windows Explorer's "Open With" menu for 20+ video extensions. Right-click any video file on your computer to open it directly in River.
- **Single-Instance Routing**: Opening a video externally sends the file directly to your existing River window without starting duplicate processes.
- **Native Shortcuts & Uninstaller**: Installs clean Start Menu and Desktop shortcuts and registers cleanly in Windows *Installed apps* (*Add or remove programs*).
- **Built-in Automatic Update System**:
  - Configurable background checks (every 24 hours after a 15-second startup delay, using ETag / `304 Not Modified` caching) against official published releases in [`alnexi/Movie-time`](https://github.com/alnexi/Movie-time/releases). Auto-checking can be toggled anytime in **Settings → Software Updates**.
  - **Opt-In Update Channels**: Defaults strictly to **Stable** (`vX.Y.Z`, GitHub `prerelease: false`). Users can opt in under **Settings → Software Updates → Update Channel** to receive test builds via either **Pre-release** (`vX.Y.Z-rc.N`, GitHub `prerelease: true`, includes Stable + Release Candidates) or **Developer Beta** (`vX.Y.Z-beta.N`, GitHub `prerelease: true`, includes Stable + Developer Betas), with downgrade protection across channel switches.
  - Strict origin and integrity verification across all channels: installer downloads are restricted to official GitHub HTTPS release assets and cryptographically verified via SHA-256 against `River-Setup-x64.exe.sha256` before launch.
  - Safe in-place upgrades preserve your local SQLite library, scan roots, watch history, artwork, and settings under `%LocalAppData%\MovieTime`.

---

## Installation

### Download Official Release

The easiest way to install River is using the standalone all-in-one setup executable:

👉 **[Download River-Setup-x64.exe](https://github.com/alnexi/Movie-time/releases/latest)**

### Premium All-in-One Installer
River includes its own custom-built installer matching the application's signature dark Liquid Glass aesthetic:
- **100% Offline**: Embeds the .NET 10 runtime, Windows App SDK / WinUI 3 binaries, native LibVLC 3.0.24 codecs, and SQLite engine. No external downloads or internet connections are required.
- **Express or Custom Setup**: Install to `%ProgramFiles%\River` with one click or choose a custom target directory.
- **Safe Uninstallation**: Includes a dedicated uninstaller (`Uninstall.exe`) that cleanly removes application binaries and shortcuts while **strictly preserving your personal database, settings, and media files**.

### System Requirements
- **Operating System**: Windows 10 Version 1809 (Build 17763) or higher, or Windows 11.
- **Architecture**: 64-bit (x64) processor.
- **Permissions**: Administrator privileges during installation (to write to `Program Files` and register file associations).

---

## How River Works

```
┌─────────────────────────────────────────────────────────────┐
│                     River (WinUI 3 XAML)                    │
│   HomeView  •  MoviesView  •  TvShowsView  •  PlayerView    │
├─────────────────────────────────────────────────────────────┤
│                     Presentation Layer                      │
│     CommunityToolkit.Mvvm ViewModels & Services             │
├─────────────────────────────────────────────────────────────┤
│                      Core Engine Layer                      │
│   • FilenameParserEngine    • MediaScannerService           │
│   • LibraryAutoSyncService  • MediaRemovalService           │
│   • VlcPlayerService        • ThemeManagerService           │
├─────────────────────────────────────────────────────────────┤
│                  Online Streaming Engine                    │
│   Address policy → probe → provider adapters → manifests     │
│   Strategy selection → LibVLC playback → explicit transfers   │
├─────────────────────────────────────────────────────────────┤
│                     Data & Media Storage                    │
│   • Local SQLite Database (%LocalAppData%\MovieTime)        │
│   • Local Drives & MLibrary Storage Folders (D:\MLibrary)   │
│   • Native Embedded LibVLC 3.0.24 (DirectX/HW-Accelerated)  │
└─────────────────────────────────────────────────────────────┘
```

River uses a decoupled architecture:
1. **`MovieTime.App`**: The user interface layer built on **WinUI 3** and the **Windows App SDK**. Handles presentation models, animations, XAML layouts, and Windows Shell integration.
2. **`MovieTime.Core`**: Platform-agnostic engine containing domain entities, parsing heuristics, the SQLite WAL database repository, filesystem scanning, synchronization logic, and the layered Online Streaming engine (address policy, probing, provider adapters, manifest inspection, playback policy, diagnostics and explicit transfers).
3. **`MovieTime.Installer`**: Standalone .NET 10 WPF single-file setup wizard with embedded offline payload decompression, Windows COM shortcut creation, and registry management.
4. **`MovieTime.Tests`**: Automated test suite covering parsers, database migrations, theme math, floating navigation menu routing, customizable player HUD appearance, updater security/lifecycle, installer payloads, playback initialization, online streaming policy/manifests/download isolation, and library safety.

---

## Building from Source

If you prefer to build River yourself from source:

### Prerequisites
- Windows 10 (1809+) or Windows 11 (x64).
- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) (x64).
- Visual Studio 2022 / 2026 or Visual Studio Code with the C# Dev Kit and Windows App SDK build tools.

### 1. Clone the Repository
```powershell
git clone https://github.com/alnexi/Movie-time.git
cd Movie-time
```

### 2. Build the Solution
```powershell
# Build all projects in Release x64 configuration
dotnet build MovieTime.sln -p:Platform=x64 --configuration Release
```

### 3. Run the Automated Tests
```powershell
dotnet test MovieTime.sln -p:Platform=x64 --configuration Release
```

### 4. Run River Directly
```powershell
dotnet run --project src\MovieTime.App\MovieTime.App.csproj -p:Platform=x64
```

### 5. Build the Standalone Installer
To package the standalone `River-Setup-x64.exe` installer and its companion SHA-256 checksum asset (`River-Setup-x64.exe.sha256`):
```powershell
powershell -ExecutionPolicy Bypass -File .\build-installer.ps1
```
Both `River-Setup-x64.exe` and `River-Setup-x64.exe.sha256` are validated and output to your desktop under `River Installer\`. Upload both files when publishing a GitHub Release.

---

## Project Status & Limitations

- **Current Version**: `v2.2.1-beta.1` (opt-in Developer Beta; Stable remains `v2.1.1`).
- **Maintenance**: Actively maintained.
- **Hardware Platform**: River is built specifically for 64-bit (`x64`) Windows. 32-bit (x86) and ARM64 architectures are not currently supported.
- **Storage Model**: River's library is designed for local and network-attached storage. Optional online streams are kept separate; River does not provide cloud synchronization or account login.
- **Online Streaming**: Optional and separate from the library. Direct files and manifests play through LibVLC; supported public websites are resolved by the verified extractor. Quality metrics report only values the engine actually exposes, and unsupported or protected sources are reported as such. See [`docs/online-streaming.md`](docs/online-streaming.md) for the compatibility matrix and manual verification requirements.
- **Performance**: Background and idle behaviour is documented in [`docs/performance.md`](docs/performance.md): the real-time watcher and 15-minute reconciliation safety interval that replace the previous every-minute full scan, the unchanged-file timestamp rules, and the profiling procedure to run on Windows x64 before any CPU figure is claimed.
- **Code Signing**: Installer binaries are currently unsigned (no Authenticode code-signing certificate is configured). In-app update verification enforces official HTTPS GitHub release origins and SHA-256 checksum verification, and inspects Windows trust status if a signed build is supplied.

---

## Credits & Author

River is created, architected, and maintained by:

**Ali Nematollahi**  
GitHub: [@alnexi](https://github.com/alnexi)  
Email: [ali_nematollahi@icloud.com]
Repository: [https://github.com/alnexi/Movie-time](https://github.com/alnexi/Movie-time)

---

## License

This project is licensed under the [MIT License](LICENSE).
