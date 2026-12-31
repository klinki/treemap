# Scanner and Windows verification log

Dated records of what was checked on one machine. They are history, not current
instructions; see the [README](../../README.md) for how to build and run.

## Verification (2026-10-11)

All 548 runnable tests passed in Release, including 78 hidden WinForms tests.
Five scanner tests were explicitly skipped because of platform or symbolic-link
permissions. All 11 projects built with zero warnings and errors. The final full
test run completed in 29.0 seconds and its process tree peaked at 149.5 MiB committed
memory. Builds, tests, and rendering fixtures used the bounded runner. Eleven hidden
window fixtures covered initial and discovered space, full-width and portrait
layouts, temporary detail, folder focus, filename filtering, no matches, and narrow
toolbar and filter wrapping. See the
[scan exploration evidence](../features/scan-exploration/verification.md).

Earlier real-directory checks verified publication, stable IDs, limits, cancellation,
and Windows access-denied fallback. See the
[scanner review evidence](../features/filesystem-scanner/verification.md) for details.

The native MFT path passed record fixtures and an elevated visible C: scan; see
[attempt 005](../bugs/002-ntfs-scan-map-reset/fix-attempt-005.md).
Linux runtime checks remain unverified. macOS evidence is recorded [separately](macos.md).

Before the scanner change, one BenchmarkDotNet 0.15.8 ShortRun measurement completed
for `Layout10K`: mean
**1.177 ms**, standard deviation **0.0277 ms**, **1.91 MB allocated per operation**,
three measured iterations. The 99.9% confidence interval is wide (0.671–1.682 ms);
this is an initial measurement under the stated caps. The complete benchmark process
tree peaked at 280.1 MiB. Other benchmark cases remain unmeasured. No benchmark was
rerun for the scanner, reference interaction, or scan exploration changes.

Logs are in `artifacts/verification/`; workload results are in
`BenchmarkDotNet/results/` below that directory. Runner JSON verifies resource use;
BenchmarkDotNet workload samples establish that the benchmark actually ran.

Live previews received during an active tween snap to the newest layout. Other
interrupted transitions can still jump from the previous target. When retained nodes
reverse ancestor relationships, the prepared draw order follows the target hierarchy.

## Large-scan verification (2026-10-12)

All 610 affected Core, scanner, desktop, and Skia tests passed; six scanner tests
were skipped. An elevated minimized diagnostic enumerated 3,542,813 C: entries
and published the final map in 179.1 seconds. Peak job memory was 1.52 GB under
the 2 GB app budget.
Every recorded frame remained at default detail 1. NTFS declined fragmented
attributes, so the portable fallback completed the accessible inventory; protected
paths remain reported as unreadable. See
[attempt 003](../bugs/002-ntfs-scan-map-reset/fix-attempt-003.md) for limits and evidence.

The subsequent visible app retest failed with an out-of-memory error. The user
then requested no memory limits. After that change, a visible, maximized C: scan
published all 3,543,334 accessible entries in 156.6 seconds, reached 100%, and
retained detail 1 without a reset. Peak process/job memory was 2.35 GB. Scanner
321 and desktop 86 tests passed, with six skips. See
[attempt 004](../bugs/002-ntfs-scan-map-reset/fix-attempt-004.md) for the updated
constraints and evidence. The user accepted the repair on 2026-10-12.

With extension-record support, an elevated visible C: scan stayed on NTFS MFT
without fallback, retained 3,544,475 discovered entries, reached 100%, and kept
detail 1. Scan time was 180.5 seconds; peak process/job memory was about 2.17 GB,
with memory limits disabled. One MFT record without a visible name still produced
an explicit incomplete result; no memory stop, reset, or crash occurred. Scanner
383 tests and host 86 tests passed, with six scanner platform skips. See
[attempt 005](../bugs/002-ntfs-scan-map-reset/fix-attempt-005.md) for verification
and remaining warnings. The user confirmed native scanning on 2026-10-12.

Native traversal progress passed 496 scanner/host checks (six scanner skips).
A visible C: run showed advancing indexing percentages before any files were
emitted, a known 4.15 GB MFT table, and approximate remaining time in both passes.
It retained the native final map at 100% and detail 1. The existing nameless-record
warning remained. See [attempt 006](../bugs/002-ntfs-scan-map-reset/fix-attempt-006.md)
for live evidence. The user confirmed this progress change on 2026-10-12.
