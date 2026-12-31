# macOS verification log

Dated records of what was checked on one machine. They are history, not current
instructions; see the [README](../../README.md) for how to build and run.

## Xcode 27.0 preview toolchain (2026-10-13)

The verification machine has Xcode 27.0 and an installed .NET macOS preview SDK
`27.0.10539-xcode27.0`. Its default workload is `26.5.10318`, which requires
Xcode 26.6. With those exact installed packs, use the explicit preview opt-in:

```sh
dotnet build Treemap.macOS.slnx -c Release -m:1 --disable-build-servers \
  -p:UseSharedCompilation=false -p:BuildInParallel=false \
  -p:TreemapMacOSPlatformVersion=27.0 \
  -p:TreemapMacOSPreviewDiagnostic=XCODE_27_0_PREVIEW
```

These properties apply only to the Mac host. They do not install the preview
workload or bypass Xcode version checks. Prefer a matching stable workload and
Xcode for normal development.

## Initial macOS verification (2026-10-13)

The universal Release bundle built with zero warnings and errors on macOS 27.0.1
using the preview toolchain above. Its executable and Skia library contain arm64
and x86_64 slices; local code-signature verification passed. Only arm64 was run.
All 638 runnable Core, scanner, Skia, and Mac coordination tests passed;
15 scanner tests were skipped for platform requirements. The Mac coordination
tests exercise the production AppKit-free scan and filter sources, including
queued dispatch, cancellation, stale results, latest-filter wins, and close.

A real fixture scan rendered through the AppKit view and reported 8 files,
5 folders, 4,861,952 logical bytes, 100%, and detail level 1. Native frame checks
at widths 1100 and 740 (minimum window 740×520) confirmed usable map dimensions,
flexible path input, and full-width status/filter summaries. Launching without
arguments stayed idle. The synthetic `--self-check output.png` also passed layout,
focus, filtering, and renderer checks; it does not exercise AppKit input.

At that stage native UI automation returned `cgWindowNotFound`, so mouse, trackpad, menus,
folder-picker interaction, and visual compositing of native buttons remain
unverified. Native content captures omit some compositor effects. Large-tree
Mac responsiveness and macOS 14 runtime compatibility have not been measured.
The Windows solution also cross-compiled with zero warnings and errors using
`EnableWindowsTargeting=true`; Windows runtime tests were not rerun on this Mac.
Logs, native frame snapshots,
and content captures are under `artifacts/verification/macos-host/` (git-ignored).

## macOS regression corrections (2026-10-13)

The native toolbar was replaced by regular rounded buttons below the filters.
Native UI checks verified scan, filter Apply/Clear, progressive single-click
expansion through Users → Library → nested, window zoom and restoration, and
full screen. Nested expansion retains its ancestor path and leaves unrelated
branches collapsed at the global detail level.

A written-file/hard-link/symlink fixture reported 1,875,968 allocated bytes.
A generated sparse file with a 3 TiB apparent length and zero allocated blocks
left the map at 1.8 MB; filtering to that file rendered a 0 B map and separately
reported its apparent length. The generated sparse file was removed before the
real `/` retest. Native identity tests and scripted regressions cover repeated
directories, hard links, mount boundaries, metadata failures, queued directory
replacement, memory estimates, preview/final weights, and legacy Windows sizing.
Skipped links are summarized without one diagnostic per link.

The final universal macOS build and Windows cross-build passed with zero warnings
and errors. All 710 runnable tests passed; 15 scanner tests were skipped for
platform requirements. Native code-signature verification passed.

A visible `/` scan finished in 261.6 seconds, retained 3,214,871 file names and
674,015 folders, and reported 537.9 GB allocated versus 1.4 TB apparent. The map
showed 926.4 GB capacity, 314.8 GB free and 73.6 GB unaccounted. The previous
per-name/root-alias walk reported 2.9 TB apparent across 6,116,897 file names.
Single-clicking the real `/Users/david/Library` then revealed its children while
retaining the Users and david ancestor headers. The corrected scan remained
explicitly incomplete because protected paths could
not be read (200 retained unreadable diagnostics, 619 further problems). These
figures reflect this live machine and its permissions, not an exact APFS exclusive
storage measurement. No default memory cap was added.

Logs and recorded observations are under
`artifacts/verification/macos-accounting/` (git-ignored). macOS 14 and x86_64 runtime
checks remain unverified; only arm64 ran here. APFS shared extents can still make
per-file allocated totals differ from exclusive container usage.

## Scan detail and single-click corrections (2026-10-14)

Mac scans now reset to detail level 1 and hold it throughout live previews.
More/Less and temporary expansion are ignored until the scan ends; successful
completion, cancellation, and failure release the lock. Each single click adds
one generation, retaining the ancestor path and the global depth of other branches.
At default detail, Users reveals david; david reveals Library; Library reveals
its immediate children.

The universal Mac build and Windows cross-build passed with zero warnings and
errors. All 719 runnable tests passed, with 15 scanner tests skipped for platform
requirements. Checks cover successive one-level clicks, weighted cells, active
previews, queued callbacks, cancellation, and failure. A native `/` scan started
after raising detail, retained a one-level map through previews, and finished in
246.7 seconds. More/Less stayed disabled during the scan; More worked afterward,
and Less returned the finished map to default detail. Native coordinate clicks
returned `noWindowsAvailable` during this review, so the new click behavior was
verified through controller/layout tests. Evidence is under
`artifacts/verification/macos-detail/` (git-ignored).
