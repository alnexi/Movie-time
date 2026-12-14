# River — Performance Notes

This document records the performance work on River's idle CPU consumption and background resource use:
the methodology, the bottlenecks that were found, what was changed, and what remains.

It deliberately separates what was **measured** from what was found by **code inspection**.

## Scope

This pass targets unnecessary CPU consumption, above all while River is open but the user is not interacting
with it. It does not change features, UI design, database schema, playback behaviour, appearance, or the
installer.

## Methodology and Limitations

The profiling scenarios below are the intended baseline. River is a WinUI 3 / .NET 10 x64 Windows application,
so profiling must be done on Windows with a Release build. The environment in which these changes were authored
had no Windows host and no .NET SDK, so **no runtime profile could be taken**, and no CPU, memory, thread, disk
or startup figures are claimed for this change.

Intended baseline and re-measurement procedure (Release x64, same machine, same library, `dotnet counters` and
PerfView / Windows Performance Recorder):

1. Startup to first usable Home screen.
2. Home screen fully loaded and idle, 5 minutes.
3. Idle, 15 minutes.
4. Library import of an existing library with no filesystem changes.
5. Browsing Movies and TV Shows.
6. Local playback and online playback.
7. Multiple simultaneous playback windows.
8. Minimised / background.

Metrics to record per scenario: process CPU (not system CPU) average and peak over time, working set,
private bytes, managed heap and GC counts, thread count, disk read/write bytes, and any visible UI delays.
Report a "before/after" table only from those measurements; use `N/A` where a metric is unavailable.

All findings below are static code findings, confirmed by reading the code paths involved.

## Bottlenecks Found (ranked by expected idle impact)

1. **60-second full library reconciliation.** `LibraryAutoSyncService` armed a repeating timer that, on every
   tick, refreshed watchers *and* ran a complete `LibraryImportService.ImportAsync` for as long as the app was
   open. Each run recursively enumerated every scan root, read file metadata, issued per-file database queries,
   and wrote an `UPDATE` to the `MediaFiles` table for every unchanged file. On a library of a few thousand
   files this was a continuous, wholly unnecessary disk, SQLite and CPU load during idle.
2. **Full library view rebuilds after every scan.** Home, Movies, TV Shows and Settings all subscribed to
   `ImportCompleted` and rebuilt their collections on the UI thread, including after scans that changed nothing.
3. **Moved-file matching cost per import.** `LibraryImportService` performed one `File.Exists` per existing
   database row on every import, before knowing whether any matching was needed.
4. **Uncapped ambient scene rendering.** `PixelDitherThemeControl` re-rendered a 360×640 canvas pixel by pixel on
   every composition frame for as long as the Settings page stayed loaded, even with no interaction.

## Changes

### Adaptive library auto-sync (`LibraryAutoSyncService`)

- The periodic timer is now an **availability check** that runs every 60 seconds and only queries scan roots and
  checks drive readiness. It never enumerates media files.
- A full reconciliation runs only when it is needed: once shortly after startup (so files added while River was
  closed appear promptly), when a previously offline scan root becomes available again, after a
  `FileSystemWatcher` error (buffer overflow), or when the safety interval elapses.
- The safety interval is `ReconciliationIntervalSeconds`, default changed from `60` to `900` seconds. It is still
  clamped to a 5-second minimum and remains configurable.
- A requested reconciliation that is skipped because another import holds the import lock is retried on the next
  cycle rather than being dropped.
- Real-time detection is unchanged: `FileSystemWatcher` events still arm the existing 2-second debounce, so
  library changes still appear immediately.

Rationale: with a working watcher, the periodic full scan was redundant belt-and-braces work. Keeping a cheap
one-minute availability check preserves offline-drive detection and watcher recovery, while the safety interval
and explicit triggers preserve the guarantee that the library eventually reconciles even if watcher events are
lost (for example on network shares).

### Change-aware library reloads (`LibraryImportResult`, view models)

- `LibraryImportResult` gained `FilesRestored` (both restore paths now count) and `HasLibraryChanges`.
- Home, Movies and TV Shows return immediately when an import changed nothing, instead of reloading.
- Settings still reloads the registered-library list on every sync completion so the "Last scanned" time stays
  current, and now does not depend on how often full scans happen.

### Lazy moved-file matching (`LibraryImportService`)

The unlocated-candidate list is built on first use inside a scan root instead of up front, removing one
`File.Exists` per database row from every import that adds nothing new. Move detection itself is unchanged.

### Ambient scene frame cap (`PixelDitherThemeControl`)

The render loop caps itself at 30 fps while the pointer is outside the scene and the slider is not in use.
Full frame rate is kept during interaction, so parallax, ripples and dragging are unaffected. Animation
remains continuous; only the ambient rate changes. The existing Reduced Motion and Ambient Water Shimmer
settings are unchanged.

## Preserved Behaviour

Local Movies and TV Shows library, registered library folders and drive availability handling, the SQLite
database and its schema, local playback, online streaming, explicit downloads, the Classic and Minimal HUD,
keyboard shortcuts, multi-window playback, settings, update channels, and installer identity/paths/upgrade
behaviour are all untouched.

## Remaining Bottlenecks

- A full reconciliation still reads metadata for every file, and rewrites the `LastScannedAt` column of every
  unchanged row. That column is what the *Recently Added* row orders by, so it was left alone; a future change
  could stop rewriting it and order by insertion time instead. The cost now falls on the safety interval rather
  than every minute.
- Per-file exclusion lookups during an import are still one query per file.
- The render loop is `CompositionTarget.Rendering`-driven, which the framework stops when the window is minimised
  or occluded; suspending it explicitly while the page is merely off-screen was not required for this pass.

## Verification

`build-installer.ps1` and `.github/workflows/windows-ci.yml` remain the source of truth for build and test
health: the workflow builds Debug x64 and Release x64 and runs the full test suite. Any performance claim for
this change should be backed by a re-run of the scenarios above on Windows x64.
