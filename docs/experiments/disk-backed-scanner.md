# Disk-backed scanner experiment

This branch preserves the unfinished storage draft for a later evaluation. It is
not part of the current application repair. The user asked to shelve it on
2026-10-11 and specified a 2 GB app memory budget for a full scan of C:.

The draft moves file names and scan records into temporary binary files, retains
a directory skeleton, adds disk-backed identity lookup, and exposes lazy snapshot
nodes and filtering. It was developed against the earlier 512 MiB process budget.
The supervisor cancelled implementation before its final review completed.

## Verification state

The existing core tests passed before the newest draft edits. Two additional
supervisor checks failed: filtered node counts double-count nested files, and the
lazy overlay observes subsequent mutation of the caller collection. Scanner
preview-isolation checks have been added but not executed. No full C: scan has
validated this draft, and compilation of the final draft is unverified.

## Work before evaluation

- Freeze directory totals and metadata per preview, rather than reading live values.
- Prevent cached nodes and child lists from leaking data between preview versions.
- Preserve old file rows when a duplicate entry changes during discovery.
- Keep storage alive while a root or child remains reachable without its snapshot.
- Correct filtered node counts and reject parents of excluded nodes.
- Copy caller-owned overlay collections before publishing a lazy root.
- Integrate file-count and filter projection APIs into the controller without a
  full inventory walk on every UI preview.
- Review identity-map cleanup, cancellation, fallback, and temporary-file ownership.
- Build and run the new contract tests under a hard cap before a full-volume test.

The current main branch continues with the in-memory architecture. Reconsider this
experiment only if measurements show it solves a real memory or performance issue.
