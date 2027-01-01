# Treemap

Disk-usage treemap with squarified layout, SkiaSharp rendering, hit-testing,
animation, and immutable snapshot publication. `Treemap.Scanner` scans real
directories through portable .NET enumeration or a read-only Windows NTFS MFT
backend. Windows uses WinForms; macOS uses native AppKit controls through the
.NET for macOS bindings. Both hosts share the portable .NET 10 scanner, layout,
navigation, and SkiaSharp renderer.

[![CI](https://github.com/klinki/treemap/actions/workflows/ci.yml/badge.svg)](https://github.com/klinki/treemap/actions/workflows/ci.yml)

This project is heavily inspired by [SpaceSniffer](https://www.uderzo.it/main_products/space_sniffer/).

## macOS

The Mac host targets macOS 14 or later. It uses native windows, menus, rounded
buttons, text fields, switches, progress indicators, and the folder picker. Scan
and navigation buttons share one row below the filters. The green window button enters
full screen; Option-click zooms to the available screen area. The treemap
is a custom AppKit view rendered with SkiaSharp 4 through a software bitmap and
CoreGraphics. Scan a folder by entering a path and pressing Enter, or choose one
with Browse and click Scan. A leading `~` means your home folder. Launching without
a path leaves the app idle.
The map stays fitted to the pane. Use clicks and navigation buttons to explore folders.
Right-click or Control-click an item to reveal it in Finder, copy its path, or go to
the parent folder. VoiceOver can read each visible cell and open folders.
Starting a scan resets detail to level 1 and clears temporary expansion. Detail
buttons and single-click expansion stay disabled until the scan finishes, is
cancelled, or fails. Hover and navigation remain available.

Install .NET SDK 10.0.401 (selected by `global.json`), the `macos` workload,
and the Xcode version required by that workload. See Microsoft's
[.NET for Apple releases](https://github.com/dotnet/macios/releases) for matching
SDK and Xcode versions. The Windows solution remains separate, so Windows builds
do not require the Mac workload.

If the build stops because Xcode is slightly newer than the workload expects, add
`-p:ValidateXcodeVersion=false` to try it anyway. Prefer a matching pair for releases.

```sh
dotnet workload install macos
dotnet build Treemap.macOS.slnx -c Release -m:1 --disable-build-servers \
  -p:UseSharedCompilation=false -p:BuildInParallel=false
dotnet test Treemap.macOS.slnx -c Release --no-build

open src/Treemap.Host.macOS/bin/Release/net10.0-macos/TreemapMacOS.app
# Or launch with an explicit folder:
open src/Treemap.Host.macOS/bin/Release/net10.0-macos/TreemapMacOS.app \
  --args "$HOME/Downloads"
```

Release builds produce a universal app. For a single architecture, build the
host project with `-p:RuntimeIdentifier=osx-arm64` or `osx-x64`; its app is then
under that runtime's output directory. The development bundle has not been
notarized for distribution.

macOS hides some folders from apps without Full Disk Access. When that affects a scan,
the window offers a button to the right System Settings page; reopen the app and scan
again after granting it. The development bundle is ad-hoc signed, so macOS can ask
for the grant again after a rebuild.

When switching between universal and single-architecture builds, start with
clean host output. Mixed incremental bundles can fail while merging the native
Skia library; a clean universal rebuild resolved this during verification.

The Mac scanner uses portable enumeration with native no-follow metadata. It
counts each device/inode once, skips repeated firmlinked directories, retains
hard-link aliases with zero contribution, and excludes mounts on other devices.
An external volume selected directly uses its own device as the boundary.
The map uses allocated blocks, including a genuine zero for fully sparse files;
apparent file lengths are reported separately and can exceed disk capacity.
Per-file allocated totals can still count APFS shared extents more than once;
they are not exclusive container usage. See Apple's
[APFS explanation](https://developer.apple.com/documentation/foundation/about-apple-file-system).
Selecting a mounted path other than `/` currently produces a folder map without
synthetic free/unaccounted blocks.
Filters and file counts are prepared on a background worker. Layout and drawing
run on the main thread, so very large trees can still cause pauses.

## Windows prerequisites

- Windows — the bounded runner enforces caps through kernel32 job objects.
- PowerShell 5.1 or PowerShell 7+.
- .NET 10 SDK 10.0.401 (selected by `global.json`).

## Windows bounded execution

`tools/Invoke-Bounded.ps1` runs one process under hard caps: **512 MiB per process,
1 GiB per job, 120 s wall clock**. The process is assigned to the job while still
suspended, so its earliest descendants inherit the caps — for a benchmark run that
includes the build and every BenchmarkDotNet child process.

The whole job is killed on a job memory event, at 90% of either cap, or at the
deadline. It fails closed: an unresolvable program or a failed job, completion port, or
log file throws rather than falling back to an unbounded run.

For the current desktop scan investigation, memory limits are disabled explicitly
with `-DisableMemoryLimits`. This removes kernel memory caps and inherited .NET
heap caps while keeping the deadline, process cleanup, and peak measurements.
`-Visible` shows the app window. The wrapper's default capped mode is unchanged.

## Restore the Windows solution

Run once, and again after any package change. Bounded like everything else:

```powershell
& ./tools/Invoke-Bounded.ps1 -Application dotnet -Arguments 'restore Treemap.slnx --disable-parallel -m:1'
```

## Build and test the Windows solution

`--no-restore` is safe because the restore above went through the same wrapper.
`-m:1` serializes the MSBuild node graph; `--disable-build-servers`,
`-p:UseSharedCompilation=false`, and `-p:BuildInParallel=false` stop the compiler
server and parallel project builds from multiplying process count and memory.

```powershell
& ./tools/Invoke-Bounded.ps1 -Application dotnet -LogPath artifacts/verification/build.log -Arguments 'build Treemap.slnx -c Release --no-restore -m:1 --disable-build-servers -p:UseSharedCompilation=false -p:BuildInParallel=false'

& ./tools/Invoke-Bounded.ps1 -Application dotnet -LogPath artifacts/verification/tests.log -Arguments 'test Treemap.slnx -c Release --no-restore -m:1 --disable-build-servers -p:UseSharedCompilation=false -p:BuildInParallel=false'
```

## Scan a directory

Start the desktop host, then enter a path, browse for a folder, or select a ready
volume and click Scan. Cancel stops the current scan and keeps the previous tree.
The status reports the backend, fallback reason, progress, and incomplete results.
Launching without a path does not scan automatically.

```powershell
& ./tools/Invoke-Bounded.ps1 -Application 'src/Treemap.Host.WinForms/bin/Release/net10.0-windows/TreemapHost.exe' -DisableMemoryLimits -Visible -TimeoutSeconds 600 -Arguments '--no-elevation'
```

Append a quoted directory path to that argument string to scan it after the window
opens. The wrapper closes the entire application at its deadline or memory limit;
choose a suitable deadline for an interactive session. `--no-elevation` disables the
automatic UAC restart below, which every bounded session should pass: a
broker-created elevated process does not inherit the wrapper's job limits.

The scanner is also usable without the desktop host:

```csharp
using Treemap.Scanning;

var scanner = new FileSystemScanner();
var result = await scanner.ScanAsync(
    rootPath,
    publisher: snapshotPublisher,
    progress: progress,
    cancellationToken: cancellationToken);
```

Reuse the scanner to preserve node IDs for paths present in consecutive scans.
Scans on one instance run serially. Enumeration, tree assembly, and the optional
`SnapshotPublisher.Publish` run on background threads. Progress uses the supplied
`IProgress<ScanProgress>`; construct `Progress<T>` on the UI thread to marshal it.
Library calls publish once after enumeration by default, including explicitly
incomplete results. Set `ScanOptions.PublishIntermediateSnapshots = true` to receive
immutable previews while scanning. `SnapshotInterval` defaults to 500 ms, with a
10 ms scheduling floor. Preview construction is serialized and skips unchanged
entry sets. The desktop enables previews by default.

For whole-volume scans with capacity available, the first preview contains free
space and the full unaccounted used space before enumeration begins. Discovered
files replace that residual in later previews. The desktop shows a whole-number
percentage beside the progress bar. Native scans use known MFT traversal across
two passes: folder indexing contributes 0–50%, and entry reading contributes
50–99%. During each pass, the status shows the current and total MFT table size
and an approximate time remaining for that pass. Vacant slots count toward table
position; extra fragment reads and changing throughput affect the time estimate.
The scan reaches 100% when its result is accepted.

Portable whole-volume scans estimate discovered storage as a fraction of used
volume bytes, capped at 99% until completion. Portable folder scans and unavailable
capacity use indeterminate progress with an ellipsis instead of a percentage.

With previews enabled, cancellation or failure restores the previous tree and its
source path after draining any preview in progress. Abandoning an NTFS attempt
discards its previews before portable enumeration starts. Without previews,
cancellation before publication preserves the previous snapshot. A throwing final
publication subscriber still leaves the published tree visible in this legacy mode.

`FileSystemScanner.GetReadyVolumesAsync` lists ready volumes. `ScanOptions.Backend`
can force portable enumeration. When a whole volume is scanned on Windows, Auto tries
NTFS and falls back to directory enumeration when the volume cannot be opened, its
metadata is unsupported, or a record cannot be trusted. A single folder always uses
directory enumeration under Auto: the NTFS reader has to read the whole volume's table
for any folder, which is slower and needs administrator rights. `NtfsMft` forces it.
Without those rights, folders Windows protects are reported as unreadable. The scanner
library reports access denied without requesting elevation. UNC paths and other
filesystems use the portable backend.

The desktop host restarts itself automatically when scanning a whole NTFS volume needs raw
volume access the current process lacks: it probes read-only access first, then
relaunches its own executable with `runas` and resumes the absolute chosen root in
the elevated window. Declining UAC or a failed launch keeps the original window and
runs the regular scan with an explanation. Pass `--no-elevation` to disable the
automatic restart; an elevated child started this way does not inherit the bounded
runner's limits.

The default limits are four directory workers, directory depth 256, and 200 retained
diagnostics. Four workers suit solid-state storage; for a mechanical disk, choose
1 or 2 scan threads in the app, which remembers the choice, or set `MaxParallelism`.
The NTFS MFT backend does not use this setting. There is no default entry-count or memory limit. Callers can set
`MaxEntries` or `MemoryBudgetBytes` explicitly. A requested memory budget estimates
file nodes, basenames, folders, diagnostics, backend workspace, and snapshot
construction. Discovery stops before accepting an entry that exceeds it and
publishes an explicitly incomplete map, including volume-space blocks. Hidden
and system entries are included unless
`SkipAttributes` requests otherwise. Links retain zero-byte placeholders and are
never followed; a link selected as the root is rejected.

The in-memory tree stores basenames and shares immutable file nodes across previews.
A rescan takes node ids from the previous tree, so a scanner keeps its last result
alive until the next one finishes. Names that differ only in case are separate
entries on every platform, as in a case-sensitive Windows directory.
Finalization releases working dictionaries as it freezes folders. Snapshot lookups
use compact pages for dense IDs and a dictionary for sparse IDs. Large scans slow
previews to reduce allocation pressure. If an intermediate preview runs out of
memory before publication, previews pause and enumeration continues toward the
final map; final allocation failures still fail the scan.

The MFT reader follows resident and nonresident `$ATTRIBUTE_LIST` values to
resolve metadata in extension records. It validates references and merges only
the named attributes; continuation data never adds to the file's size. Unsupported
or inconsistent metadata falls back to portable scanning with a reason. See
[Microsoft's MFT description](https://learn.microsoft.com/en-us/windows/win32/devnotes/master-file-table).

Logical sizes count the unnamed file stream. By default, every visible hard-link
name receives its own node and full size, so totals can count shared clusters
repeatedly. The native Windows backend reports extra hard-link entries. The macOS
host enables native identity deduplication and allocated-block sizing; other
portable callers keep per-name counting unless they opt into
`DeduplicateFileSystemObjects`. Windows supplies allocated sizes when available;
unsupported platforms report zero with a warning. Legacy layout falls back to
logical size when allocation is zero. An explicit known allocation, including
zero, overrides that fallback on macOS. Whole-volume scans can include free and
unaccounted space even when the result is incomplete. Folder scans include neither.
The scanner reads total volume capacity and total free space once per scan. The
unaccounted block is the nonnegative difference between used volume bytes and the
sum of each file's layout weight. It can include unscanned files, inaccessible
entries, filesystem metadata, and allocation differences. It does not measure
access-denied files alone. Duplicate hard links can reduce this residual to zero.
`TotalLogicalSize` and `TotalPhysicalSize` remain file totals; `FreeSpaceBytes` and
`UnknownSpaceBytes` report the separate synthetic blocks. Live scans are observations
over time, not atomic filesystem snapshots.

See the [scanner design](docs/features/filesystem-scanner/implementation-plan.md)
and [review evidence](docs/features/filesystem-scanner/verification.md).

## Explore the map

The desktop reserves folder headers above their children and shows names and sizes
inside visible cells. Hover highlights the node and its ancestor headers. The
tooltip shows the absolute path and logical or allocated size from the snapshot.

- Single-click a folder to show one extra level inside its current rectangle.
  The displayed root stays in place. Selecting another node returns the previous
  subtree to the global detail level. Clicking a deeper folder keeps its ancestor
  path open and reveals its immediate children at the default detail level.
- Double-click a folder to focus its subtree. Back and Forward restore previous
  folder views, refitted if the window size has changed. Up moves to the actual parent; Home returns to the
  scan root and fits the camera.
- Backspace or Left goes back, Right goes forward, Up goes to the parent, and Home
  or middle-click returns home. The Mac pane stays fitted to its window, and
  right-click opens a menu. On Windows, right-click goes to the parent, the wheel
  zooms around the cursor, and dragging pans.
- More detail and Less detail change visible descendant depth from 1 to 64 without
  rescanning. The desktop starts at level 1, showing only the
  immediate folders and files; level 2 shows their children, and so on. Each More
  step reveals exactly one further generation, and Less reverses it, bounded at
  level 1.
- Free space and Unaccounted space independently show green and gray blocks.
  Both start visible. Toggling them reflows the map while preserving scan data and
  totals.
- Apply a filename filter such as `*.mp4` with Apply or Enter. `*` and `?` match
  filenames without regard to case. Matching files retain their ancestor folders,
  whose displayed logical and allocated totals are recalculated. Clear or a blank
  filter restores the original tree. Active filters omit volume-space blocks;
  clearing restores the user's space visibility choices. Filtering never rescans.

Navigation history resets when a new source is scanned. Same-source previews keep
the current focus where it still exists, and active filters apply to each preview.
The map follows the viewport's proportions to fill wide and portrait windows.
Resizing refits the camera immediately and debounces the geometry rebuild until
the size settles. The frame timer stops when animation settles.

See the [reference interaction plan](docs/features/reference-interactions/implementation-plan.md)
and [verification evidence](docs/features/reference-interactions/verification.md).
The [scan exploration plan](docs/features/scan-exploration/implementation-plan.md)
and [review evidence](docs/features/scan-exploration/verification.md) cover the
progress, filtering, and click behavior updates.

## One real benchmark

`Layout10K` lays out 10,000 generated files plus their folders and free space. `ShortRun` is the default job.
The build and the benchmark's own child processes stay inside the same kernel caps.

```powershell
& ./tools/Invoke-Bounded.ps1 -Application dotnet -TimeoutSeconds 180 -LogPath artifacts/verification/benchmark.log -Arguments 'tests/Treemap.Performance/bin/Release/net10.0/Treemap.Performance.dll --filter *LayoutBenchmarks.Layout10K'
```

Other entry points: `--list`, `--job dry` for a one-iteration smoke test, and `--full`
for BenchmarkDotNet's default thorough job. Tree size is capped at 100,000 files
(`PerfConfig.MaxFileCount`).

## Evidence

Every bounded run writes a console log and a sibling `.json` file recording exit code,
stop reason, elapsed seconds, and peak process and job memory:

```
artifacts/verification/bounded-run.log
artifacts/verification/bounded-run.log.json
```

`artifacts/` is git-ignored. In capped mode the wrapper sets `DOTNET_GCHeapHardLimit`
for the launched process. That managed heap limit supplements the kernel caps.
`-DisableMemoryLimits` clears .NET heap-limit variables and omits kernel memory
caps; the result JSON records `MemoryLimitsEnabled: false`.

Dated verification records are in [docs/verification](docs/verification):
[macOS](docs/verification/macos.md) and
[scanner and Windows](docs/verification/scanner-and-windows.md).
