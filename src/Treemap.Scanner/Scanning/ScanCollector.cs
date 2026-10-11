using System.Diagnostics;
using System.Text;

namespace Treemap.Scanning;

/// <summary>Accumulates what a backend found, and owns every bound the scan works under.</summary>
/// <remarks>
/// <para>
/// The collector, not the backend, holds the limits. Both backends draw on one counter, so
/// a directory, a file and a diagnostic all cost the same thing. When it runs out the
/// collector stops accepting work and the result is marked incomplete - a scan is never
/// silently cut short.
/// </para>
///
/// <para>
/// The portable backend fills this from several workers, so every mutation is under one
/// gate: the budget claim, the list append and the counters happen together or not at all.
/// Without that, two workers can both see room for the last entry and overshoot together.
/// Progress is the one thing that leaves the gate - the record is built under the lock and
/// the caller's callback runs outside it, so a callback that blocks or cancels cannot stall
/// or deadlock the workers.
/// </para>
///
/// <para>
/// Small scans stay in memory exactly as before: entries are retained as full
/// relative-path strings. Past <see cref="SpillAfterEntries"/> retained entries the
/// collector spills to a <see cref="ScanDiskStore"/>: file names move to temp files,
/// managed heap keeps only the directory skeleton, and ids are reserved through the
/// bound <see cref="ScanIdMap"/> as entries arrive. Enumeration keeps running to the
/// end either way; the spill changes storage, never completeness.
/// </para>
///
/// <para>
/// <see cref="Reset"/> exists for the fallback path: partial data from an abandoned backend
/// must not leak into the portable retry. It also releases the collector's own store
/// reference; views already captured keep their leases, so published previews stay
/// readable while the retry starts clean.
/// </para>
/// </remarks>
internal sealed class ScanCollector
{
    /// <summary>
    /// Retained entries past which the collector spills to disk. Small scans - every
    /// unit test and every host smoke test - never reach it and behave exactly as
    /// before; a volume scan passes it in the first seconds and stays spilled.
    /// </summary>
    internal const int SpillAfterEntries = 20_000;

    private readonly ScanOptions _options;
    private readonly IProgress<ScanProgress>? _progress;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Lock _gate = new();
    private readonly long _memoryLimit;
    private readonly int _rootPathLength;

    private readonly List<ScanEntry> _entries = [];
    private readonly List<ScanDiagnostic> _diagnostics = [];

    private ScanIdMap? _ids;
    private ScanIdMap? _ownedIds;
    private bool _ownedBuildOpen;
    private ScanDiskStore? _store;
    private ScanStoreHandle? _handle;
    private List<ScanDirectoryNode>? _dirs;
    private ScanDirectoryNode? _rootDir;

    private long _files;
    private long _directories;
    private long _logicalBytes;
    private long _physicalBytes;
    private long _representedBytes;
    private long _hardLinkedFiles;
    private long _suppressedDiagnostics;
    private long _budgetUsed;
    private long _entryTotal;
    private long _estimatedMemoryBytes;
    private bool _memoryLimitReached;
    private bool _storeReleased;
    private long _nextReportAt;
    private ScanBackend? _activeBackend;
    private ScanBackend? _fallbackFrom;
    private string? _fallbackReason;
    private string? _incompleteReason;
    private bool _allocationUnavailable;
    private bool _complete = true;

    public ScanCollector(ScanOptions options, IProgress<ScanProgress>? progress, int rootPathLength = 0)
    {
        _options = options;
        _progress = progress;
        _memoryLimit = ScanMemoryBudget.ResolveLimit(options);
        _rootPathLength = rootPathLength;
    }

    /// <summary>
    /// Binds the scanner's identity map so spilled entries reserve stable ids at insert
    /// time. Without a binding the collector mints from a private map on spill, which
    /// is consistent within the scan but not across rescans.
    /// </summary>
    public void BindIdentity(ScanIdMap ids)
    {
        ArgumentNullException.ThrowIfNull(ids);
        lock (_gate)
        {
            _ids = ids;
        }
    }

    /// <summary>True once entries spill to the disk store.</summary>
    public bool IsSpilled
    {
        get
        {
            lock (_gate)
            {
                return _store is not null;
            }
        }
    }

    public IReadOnlyList<ScanEntry> Entries
    {
        get
        {
            lock (_gate)
            {
                if (_store is null || _handle is null)
                {
                    return _entries.ToArray();
                }

                return StreamEntriesLocked();
            }
        }
    }

    public IReadOnlyList<ScanDiagnostic> Diagnostics
    {
        get
        {
            lock (_gate)
            {
                return _diagnostics.ToArray();
            }
        }
    }

    public int SuppressedDiagnostics
    {
        get
        {
            lock (_gate)
            {
                return (int)Math.Min(int.MaxValue, _suppressedDiagnostics);
            }
        }
    }

    public long FileCount
    {
        get
        {
            lock (_gate)
            {
                return _files;
            }
        }
    }

    public long DirectoryCount
    {
        get
        {
            lock (_gate)
            {
                return _directories;
            }
        }
    }

    public long LogicalBytes
    {
        get
        {
            lock (_gate)
            {
                return _logicalBytes;
            }
        }
    }

    public long PhysicalBytes
    {
        get
        {
            lock (_gate)
            {
                return _physicalBytes;
            }
        }
    }

    /// <summary>
    /// Sum of the per-file layout weights: the allocated size where it is known and
    /// positive, otherwise the apparent size. This is what the treemap actually draws
    /// for each file (see <see cref="TreemapNode.LayoutSize"/>), so it is the basis the
    /// unaccounted-space residual is measured against.
    /// </summary>
    public long RepresentedBytes
    {
        get
        {
            lock (_gate)
            {
                return _representedBytes;
            }
        }
    }

    public long HardLinkedFileCount
    {
        get
        {
            lock (_gate)
            {
                return _hardLinkedFiles;
            }
        }
    }

    /// <summary>
    /// Cached used-byte total for volume progress. Set once before enumeration; null
    /// means unknown. <see cref="Report"/> returns 100 for <see cref="ScanPhase.Finished"/>
    /// regardless, null for an unavailable total, 0 for an empty used-byte total,
    /// otherwise 0..99.
    /// </summary>
    public long? UsedBytesForProgress { get; set; }

    /// <summary>Sets the backend triple under one gate so a tick never sees a partial update.</summary>
    public void SetBackend(ScanBackend? activeBackend, ScanBackend? fallbackFrom, string? fallbackReason)
    {
        lock (_gate)
        {
            _activeBackend = activeBackend;
            _fallbackFrom = fallbackFrom;
            _fallbackReason = fallbackReason;
        }
    }

    /// <summary>False as soon as anything failed, was truncated or was approximated.</summary>
    public bool IsComplete
    {
        get
        {
            lock (_gate)
            {
                return _complete;
            }
        }
    }

    public string? IncompleteReason
    {
        get
        {
            lock (_gate)
            {
                return _incompleteReason;
            }
        }
    }

    /// <summary>
    /// True once the shared budget is spent, and marks the result incomplete when it is: a
    /// walk that stops here left something unseen. Callers stop walking and stop draining
    /// the queue when it is true.
    /// </summary>
    public bool ShouldStop()
    {
        lock (_gate)
        {
            if (_memoryLimitReached || _estimatedMemoryBytes >= _memoryLimit)
            {
                MarkMemoryLimitLocked();
                return true;
            }

            if (_budgetUsed < _options.MaxEntries)
            {
                return false;
            }

            MarkIncompleteLocked($"Stopped after {_options.MaxEntries} entries, the configured budget.");
            return true;
        }
    }

    /// <summary>
    /// Records one entry. Returns false once the budget is spent, which tells a backend to
    /// stop walking rather than keep paying for entries nobody will see.
    /// </summary>
    /// <remarks>
    /// False is a reason to stop, never a reason to try another backend - the budget applies
    /// to the portable retry too.
    /// </remarks>
    /// <remarks>
    /// True for the second and later names a hard-linked file appears under, so
    /// <see cref="HardLinkedFileCount"/> is the number of extra nodes rather than of files.
    /// </remarks>
    public bool TryAdd(
        string relativePath,
        NodeKind kind,
        long logicalSize,
        long physicalSize,
        DateTimeOffset? lastWriteTime,
        bool isExtraHardLinkEntry = false)
    {
        lock (_gate)
        {
            if (_store is null)
            {
                long cost = ScanMemoryBudget.EstimateEntry(relativePath);
                if (kind == NodeKind.Folder)
                {
                    // Portable discovery retains absolute paths for queued folders.
                    cost += 2L * _rootPathLength;
                }

                if (!ClaimLocked(cost))
                {
                    return false;
                }

                _entries.Add(new ScanEntry(relativePath, kind, logicalSize, physicalSize, lastWriteTime));
                CountEntryLocked(kind, logicalSize, physicalSize, isExtraHardLinkEntry);

                if (_entries.Count >= SpillAfterEntries)
                {
                    SpillLocked();
                }

                return true;
            }

            return TryAddSpilledLocked(
                relativePath, kind, logicalSize, physicalSize, lastWriteTime, isExtraHardLinkEntry);
        }
    }

    /// <summary>
    /// Spilled insert with the inferred-folder budget failure mapped back to a spent
    /// budget, exactly as a failed leaf claim reports false.
    /// </summary>
    private bool TryAddSpilledLocked(
        string relativePath,
        NodeKind kind,
        long logicalSize,
        long physicalSize,
        DateTimeOffset? lastWriteTime,
        bool isExtraHardLinkEntry)
    {
        try
        {
            return TryAddSpilledCoreLocked(
                relativePath, kind, logicalSize, physicalSize, lastWriteTime, isExtraHardLinkEntry);
        }
        catch (ScanBudgetExhaustedException)
        {
            return false;
        }
    }

    /// <summary>
    /// Records a problem, bounded by <see cref="ScanOptions.MaxDiagnostics"/> and charged
    /// against the shared budget either way, so a suppressed diagnostic is still counted in
    /// <see cref="SuppressedDiagnostics"/>.
    /// </summary>
    /// <remarks>
    /// Only <see cref="ScanDiagnosticSeverity.Error"/> clears <see cref="IsComplete"/>: a
    /// warning records a deliberate policy that cost some detail, which is worth saying out
    /// loud without claiming the scan failed.
    /// </remarks>
    public void AddDiagnostic(string path, string message, ScanDiagnosticSeverity severity = ScanDiagnosticSeverity.Error)
    {
        lock (_gate)
        {
            AddDiagnosticLocked(path, message, severity);
        }
    }

    private void AddDiagnosticLocked(string path, string message, ScanDiagnosticSeverity severity)
    {
        if (severity == ScanDiagnosticSeverity.Error)
        {
            MarkIncompleteLocked(message);
        }

        long cost = _diagnostics.Count < _options.MaxDiagnostics
            ? ScanMemoryBudget.EstimateDiagnostic(path, message)
            : 0;
        if (!ClaimLocked(cost) || _diagnostics.Count >= _options.MaxDiagnostics)
        {
            _suppressedDiagnostics++;
            return;
        }

        _diagnostics.Add(new ScanDiagnostic(severity, path, message));
    }

    /// <summary>Notes a truncated or approximated scan without inventing a diagnostic.</summary>
    public void MarkIncomplete(string reason)
    {
        lock (_gate)
        {
            MarkIncompleteLocked(reason);
        }
    }

    /// <summary>
    /// Says once that allocated size could not be read, so a tree reporting
    /// <c>PhysicalSize == 0</c> is not mistaken for a tree of empty files. A warning, not an
    /// error: nothing was missed, and <see cref="TreemapNode.LayoutSize"/> already falls back
    /// to the logical size.
    /// </summary>
    public void NoteAllocationUnavailable(string reason)
    {
        lock (_gate)
        {
            if (_allocationUnavailable)
            {
                return;
            }

            _allocationUnavailable = true;
            AddDiagnosticLocked(string.Empty, reason, ScanDiagnosticSeverity.Warning);
        }
    }

    /// <summary>
    /// Throttled progress, reported outside the gate because the callback is caller code and
    /// may block or cancel the scan.
    /// </summary>
    public void Report(ScanPhase phase, string? currentPath, bool force = false)
    {
        IProgress<ScanProgress>? progress = _progress;
        if (progress is null)
        {
            return;
        }

        long entries;
        long logical;
        long represented;
        ScanBackend? activeBackend;
        ScanBackend? fallbackFrom;
        string? fallbackReason;

        lock (_gate)
        {
            long now = _clock.ElapsedMilliseconds;
            if (!force && now < _nextReportAt)
            {
                return;
            }

            _nextReportAt = now + (long)_options.ProgressInterval.TotalMilliseconds;
            entries = _entryTotal;
            logical = _logicalBytes;
            represented = _representedBytes;
            activeBackend = _activeBackend;
            fallbackFrom = _fallbackFrom;
            fallbackReason = _fallbackReason;
        }

        // Computed outside the gate from the captured count and the cached used
        // total, so no tick touches capacity or the disk.
        int? percent;
        if (phase == ScanPhase.Finished)
        {
            percent = 100;
        }
        else
        {
            long? used = UsedBytesForProgress;
            if (used is null)
            {
                percent = null;
            }
            else if (used <= 0)
            {
                percent = 0;
            }
            else
            {
                double ratio = (double)represented * 100.0 / (double)used.Value;
                if (double.IsNaN(ratio) || ratio < 0)
                {
                    percent = 0;
                }
                else if (ratio >= 100)
                {
                    percent = 99;
                }
                else
                {
                    percent = (int)ratio;
                }
            }
        }

        ScanProgress tick = new(phase, currentPath, entries, logical)
        {
            PercentComplete = percent,
            ActiveBackend = activeBackend,
            FallbackFrom = fallbackFrom,
            FallbackReason = fallbackReason,
        };

        progress.Report(tick);
    }

    /// <summary>
    /// One consistent picture for a preview build: the entries copied under the gate
    /// together with the represented total for exactly those entries, so a preview never
    /// mixes a newer total with an older entry list. Spilled scans should prefer
    /// <see cref="CaptureDiskView"/>: this streams every name back off the disk.
    /// </summary>
    public (ScanEntry[] Entries, long RepresentedBytes) CapturePreview()
    {
        lock (_gate)
        {
            return _store is null || _handle is null
                ? (_entries.ToArray(), _representedBytes)
                : (StreamEntriesLocked(), _representedBytes);
        }
    }

    /// <summary>
    /// Captures an immutable fenced view of the spilled scan for one preview or final
    /// build. Flushes the store and freezes the slot log under the gate, so the view
    /// holds exactly the entries present now. The caller owns a store reference for
    /// the view: retain a lease for every snapshot built from it.
    /// </summary>
    /// <exception cref="InvalidOperationException">The scan has not spilled.</exception>
    public ScanStoreView CaptureDiskView(string rootPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);
        lock (_gate)
        {
            if (_store is null || _handle is null || _dirs is null || _rootDir is null)
            {
                throw new InvalidOperationException("The scan has not spilled to disk.");
            }

            _store.Flush();
            _handle.FreezeSlots();

            int dirCount = _dirs.Count;
            int[] fileFences = new int[dirCount];
            int[] childFences = new int[dirCount];
            for (int i = 0; i < dirCount; i++)
            {
                fileFences[i] = _dirs[i].FileRows.Count;
                childFences[i] = _dirs[i].ChildDirOrds.Count;
            }

            return new ScanStoreView
            {
                Handle = _handle,
                Dirs = _dirs,
                RootDir = _rootDir,
                DirFence = dirCount,
                FileFences = fileFences,
                ChildFences = childFences,
                RootFileFence = _rootDir.FileRows.Count,
                RootChildFence = _rootDir.ChildDirOrds.Count,
                RowFence = _store.RowCount,
                RootName = ScanTreeBuilder.RootName(rootPath),
                RootKind = ScanTreeBuilder.IsVolumeRoot(rootPath) ? NodeKind.Drive : NodeKind.Folder,
                RootLogical = _logicalBytes,
                RootPhysical = _physicalBytes,
                RepresentedBytes = _representedBytes,
            };
        }
    }

    /// <summary>
    /// How many entries are held, without copying them. The preview loop reads this
    /// first so an unchanged entry set costs no tree copy.
    /// </summary>
    public int EntryCount
    {
        get
        {
            lock (_gate)
            {
                return _store is null ? _entries.Count : (int)Math.Min(int.MaxValue, _entryTotal);
            }
        }
    }

    /// <summary>Drops everything a failed backend collected, so a retry starts clean.</summary>
    public void Reset()
    {
        lock (_gate)
        {
            _entries.Clear();
            _entries.TrimExcess();
            _diagnostics.Clear();
            _diagnostics.TrimExcess();
            ReleaseStoreLocked();
            _store = null;
            _handle = null;
            _dirs = null;
            _rootDir = null;
            _storeReleased = false;
            _ownedIds?.Abort();
            _ownedBuildOpen = false;
            _files = 0;
            _directories = 0;
            _logicalBytes = 0;
            _physicalBytes = 0;
            _representedBytes = 0;
            _hardLinkedFiles = 0;
            _suppressedDiagnostics = 0;
            _budgetUsed = 0;
            _entryTotal = 0;
            _estimatedMemoryBytes = 0;
            _memoryLimitReached = false;
            _incompleteReason = null;
            _allocationUnavailable = false;
            _complete = true;
        }
    }

    /// <summary>
    /// Releases the collector's own store reference at the end of a scan. Published
    /// snapshots hold their own leases, so their temp files survive until the last
    /// reader lets go; unreleased temp files are deleted when nothing references them.
    /// </summary>
    public void ReleaseStore()
    {
        lock (_gate)
        {
            ReleaseStoreLocked();
        }
    }

    /// <summary>Claims one unit of the shared budget. Caller holds the gate.</summary>
    private bool ClaimLocked(long memoryCost)
    {
        if (_memoryLimitReached)
        {
            return false;
        }

        if (_budgetUsed >= _options.MaxEntries)
        {
            MarkIncompleteLocked($"Stopped after {_options.MaxEntries} entries, the configured budget.");
            return false;
        }

        if (!ReserveMemoryLocked(memoryCost))
        {
            return false;
        }

        _budgetUsed++;
        return true;
    }

    /// <summary>Charges backend workspace, including the NTFS directory map.</summary>
    public bool TryReserveMemory(long bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        lock (_gate)
        {
            return ReserveMemoryLocked(bytes);
        }
    }

    private bool ReserveMemoryLocked(long bytes)
    {
        if (_memoryLimitReached || bytes > _memoryLimit - _estimatedMemoryBytes)
        {
            MarkMemoryLimitLocked();
            return false;
        }

        _estimatedMemoryBytes += bytes;
        return true;
    }

    private void MarkMemoryLimitLocked()
    {
        _memoryLimitReached = true;
        _complete = false;
        // Resource truncation must remain visible even after an access diagnostic.
        _incompleteReason = $"Stopped after {_entryTotal:N0} entries to stay within the scan memory budget. Scan a smaller folder for more detail";
    }

    private void MarkIncompleteLocked(string reason)
    {
        _complete = false;
        _incompleteReason ??= reason;
    }

    /// <summary>Sums without wrapping: a total that has silently gone negative is worse than one that saturates.</summary>
    private static long SaturatingAdd(long running, long value)
    {
        long add = value > 0 ? value : 0;
        return running > long.MaxValue - add ? long.MaxValue : running + add;
    }

    private void CountEntryLocked(NodeKind kind, long logicalSize, long physicalSize, bool isExtraHardLinkEntry)
    {
        _entryTotal++;
        if (kind == NodeKind.Folder)
        {
            _directories++;
            return;
        }

        _files++;
        _logicalBytes = SaturatingAdd(_logicalBytes, logicalSize);
        _physicalBytes = SaturatingAdd(_physicalBytes, physicalSize);
        _representedBytes = SaturatingAdd(_representedBytes, physicalSize > 0 ? physicalSize : logicalSize);

        if (isExtraHardLinkEntry)
        {
            _hardLinkedFiles++;
        }
    }

    private ScanIdMap ActiveIdsLocked()
    {
        if (_ids is not null && _ids.HasOpenScopedBuild)
        {
            return _ids;
        }

        if (_ids is not null)
        {
            // The bound map has no open build, so it cannot serve this scan. Fall back
            // to the private map for the rest of this collector's life; rows already
            // reserved keep the ids they were given.
            _ids = null;
        }

        // Direct collectors (tests, the NTFS probe path) never bound a map: mint from
        // a private one scoped to this collector. Consistent within the scan; the
        // scanner binds its own map for cross-scan stability.
        _ownedIds ??= new ScanIdMap();
        if (!_ownedBuildOpen)
        {
            _ownedIds.BeginBuild("spill-local");
            _ownedBuildOpen = true;
        }

        return _ownedIds;
    }

    private void ReleaseStoreLocked()
    {
        if (_storeReleased)
        {
            return;
        }

        _storeReleased = true;
        try
        {
            _handle?.Release();
        }
        catch
        {
        }

        _handle = null;
        _store = null;
    }

    /// <summary>
    /// Moves everything retained so far to the disk store. Caller holds the gate with
    /// a full entry list; afterwards the list is empty and inserts go to the store.
    /// Identity reservations replay in entry order, reusing the committed map exactly
    /// as a build would, so ids match what the eager path would have minted for the
    /// same rescan.
    /// </summary>
    private void SpillLocked()
    {
        ScanDiskStore store = ScanDiskStore.Create();
        ScanStoreHandle handle;
        try
        {
            handle = new ScanStoreHandle(store);
        }
        catch
        {
            store.Dispose();
            throw;
        }

        List<ScanDirectoryNode> dirs = [];
        ScanDirectoryNode rootDir = new(string.Empty, -1, ScanIdMap.RootId, -2);

        ScanDiskStore? previousStore = _store;
        ScanStoreHandle? previousHandle = _handle;
        List<ScanDirectoryNode>? previousDirs = _dirs;
        ScanDirectoryNode? previousRoot = _rootDir;

        _store = store;
        _handle = handle;
        _dirs = dirs;
        _rootDir = rootDir;

        try
        {
            foreach (ScanEntry entry in _entries)
            {
                AddSpilledLocked(
                    entry.RelativePath, entry.Kind, entry.LogicalSize, entry.PhysicalSize,
                    entry.LastWriteTime, chargeImplicit: false);
            }
        }
        catch
        {
            _store = previousStore;
            _handle = previousHandle;
            _dirs = previousDirs;
            _rootDir = previousRoot;
            try
            {
                handle.Release();
            }
            catch
            {
            }

            throw;
        }

        _entries.Clear();
        _entries.TrimExcess();
    }

    /// <summary>Spilled insert. Caller holds the gate. See <see cref="TryAdd"/>.</summary>
    private bool TryAddSpilledCoreLocked(
        string relativePath,
        NodeKind kind,
        long logicalSize,
        long physicalSize,
        DateTimeOffset? lastWriteTime,
        bool isExtraHardLinkEntry)
    {
        string[] segments = relativePath.Split(ScanPath.Separators, StringSplitOptions.RemoveEmptyEntries);
        long cost = kind == NodeKind.Folder
            ? ScanMemoryBudget.EstimateSpilledDirectory(segments.Length > 0 ? segments[^1].Length : 0, _rootPathLength)
            : ScanMemoryBudget.EstimateSpilledEntry(segments.Length > 0 ? segments[^1].Length : 0);
        if (!ClaimLocked(cost))
        {
            return false;
        }

        AddSpilledLocked(relativePath, kind, logicalSize, physicalSize, lastWriteTime, chargeImplicit: true);
        CountEntryLocked(kind, logicalSize, physicalSize, isExtraHardLinkEntry);
        return true;
    }

    /// <summary>
    /// Structural half of a spilled insert: resolves the directory chain, appends or
    /// overwrites the file record, and aggregates sizes. Budget claims and counters are
    /// the caller's job (migration replays already-charged entries; live inserts charge
    /// first). Caller holds the gate.
    /// </summary>
    private void AddSpilledLocked(
        string relativePath,
        NodeKind kind,
        long logicalSize,
        long physicalSize,
        DateTimeOffset? lastWriteTime,
        bool chargeImplicit)
    {
        ScanDirectoryNode root = _rootDir!;
        string[] segments = relativePath.Split(ScanPath.Separators, StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            return;
        }

        ScanDirectoryNode parent = root;
        string relative = string.Empty;
        for (int i = 0; i < segments.Length - 1; i++)
        {
            relative = ScanPath.Join(relative, segments[i]);
            parent = EnsureDirLocked(parent, segments[i], relative, isLeaf: false, lastWriteTime: null, charge: chargeImplicit);
        }

        string leafName = segments[^1];
        string leafRelative = IsCanonicalRelative(relativePath, parent, leafName)
            ? relativePath
            : ScanPath.Join(RelativeOfLocked(parent), leafName);

        if (kind == NodeKind.Folder)
        {
            EnsureDirLocked(parent, leafName, leafRelative, isLeaf: true, lastWriteTime, charge: false);
            return;
        }

        ScanIdMap ids = ActiveIdsLocked();
        (int id, bool isDuplicate) = ids.ReserveRelativeTracked(leafRelative);

        byte[] nameBytes = Encoding.UTF8.GetBytes(leafName);
        long ticks = ScanDiskTree.TimeToTicks(lastWriteTime);
        if (isDuplicate)
        {
            int existing = FindRowLocked(parent, id);
            if (existing >= 0)
            {
                // Last write wins, matching the eager builder's collapse rule. The old
                // sizes come back out of every ancestor first so the aggregates always
                // equal the sums of the rows, exactly as a rebuilt tree would.
                _handle!.Reader.ReadRecord(
                    existing, out _, out _, out _, out _, out long oldLogicalRaw, out long oldPhysicalRaw, out _);
                AggregateDeltaLocked(parent, -Math.Max(0, oldLogicalRaw), -Math.Max(0, oldPhysicalRaw));
                _store!.UpdateFile(existing, parent.Ord, nameBytes, id, logicalSize, physicalSize, ticks);
                AggregateSizesLocked(parent, logicalSize, physicalSize);
                return;
            }
            // A duplicate reservation with no row (identity spilled mid-scan and the
            // row travelled in the old format): fall through and append.
        }

        int row = _store!.AppendFile(parent.Ord, nameBytes, id, logicalSize, physicalSize, ticks);
        parent.FileRows.Add(row);
        _handle!.LogSlot(id, row);
        NoteRowLocked(ids, leafRelative, row);
        AggregateSizesLocked(parent, logicalSize, physicalSize);
    }

    private void NoteRowLocked(ScanIdMap ids, string leafRelative, int row)
    {
        try
        {
            ids.NoteRow(leafRelative, row);
        }
        catch (InvalidOperationException)
        {
        }
    }

    /// <summary>Finds the row already bound to <paramref name="id"/> in a duplicate's directory. Rare path only.</summary>
    private int FindRowLocked(ScanDirectoryNode parent, int id)
    {
        ScanStoreReader reader = _handle!.Reader;
        foreach (int row in parent.FileRows)
        {
            reader.ReadRecord(row, out int rowId, out _, out _, out _, out _, out _, out _);
            if (rowId == id)
            {
                return row;
            }
        }

        return -1;
    }

    private void AggregateSizesLocked(ScanDirectoryNode parent, long logicalSize, long physicalSize)
    {
        // Walks ordinals up to the root, which carries ordinal -1 and is processed
        // last: every ancestor including the root aggregates every file below it,
        // exactly as the eager builder sums children into parents.
        int ord = parent.Ord;
        while (true)
        {
            ScanDirectoryNode node = ord < 0 ? _rootDir! : _dirs![ord];
            node.LogicalSize = SaturatingAdd(node.LogicalSize, logicalSize);
            node.PhysicalSize = SaturatingAdd(node.PhysicalSize, physicalSize);
            if (ord < 0)
            {
                return;
            }

            ord = node.ParentOrd;
        }
    }

    /// <summary>Signed counterpart for duplicate overwrites, clamped at zero.</summary>
    private void AggregateDeltaLocked(ScanDirectoryNode parent, long logicalDelta, long physicalDelta)
    {
        int ord = parent.Ord;
        while (true)
        {
            ScanDirectoryNode node = ord < 0 ? _rootDir! : _dirs![ord];
            node.LogicalSize = logicalDelta >= 0
                ? SaturatingAdd(node.LogicalSize, logicalDelta)
                : Math.Max(0, node.LogicalSize + logicalDelta);
            node.PhysicalSize = physicalDelta >= 0
                ? SaturatingAdd(node.PhysicalSize, physicalDelta)
                : Math.Max(0, node.PhysicalSize + physicalDelta);
            if (ord < 0)
            {
                return;
            }

            ord = node.ParentOrd;
        }
    }

    private ScanDirectoryNode EnsureDirLocked(
        ScanDirectoryNode parent, string name, string relative, bool isLeaf, DateTimeOffset? lastWriteTime, bool charge)
    {
        parent.ChildDirs ??= new Dictionary<string, ScanDirectoryNode>(ScanPath.NameComparer);
        if (parent.ChildDirs.TryGetValue(name, out ScanDirectoryNode? existing))
        {
            if (isLeaf)
            {
                existing.LastWriteTime = lastWriteTime;
            }

            return existing;
        }

        if (charge)
        {
            long cost = ScanMemoryBudget.EstimateSpilledDirectory(name.Length, _rootPathLength);
            if (!ClaimLocked(cost))
            {
                // The leaf cannot be retained without its folder. The caller treats a
                // false insert as budget-spent; the claim already marked the scan
                // incomplete, and this exception maps back to false.
                throw new ScanBudgetExhaustedException();
            }
        }

        ScanIdMap ids = ActiveIdsLocked();
        (int id, bool _) = ids.ReserveRelativeTracked(relative);

        ScanDirectoryNode created = new(name, _dirs!.Count, id, parent.Ord);
        created.LastWriteTime = lastWriteTime;
        _dirs.Add(created);
        parent.ChildDirs[name] = created;
        parent.ChildDirOrds.Add(created.Ord);
        _handle!.LogSlot(id, ~created.Ord);
        return created;
    }

    private string RelativeOfLocked(ScanDirectoryNode node)
    {
        // Rebuilds the below-root spelling from the skeleton for non-canonical input
        // (alternate separators, doubled separators). Depth-bounded and rare.
        Stack<string> parts = new();
        ScanDirectoryNode? current = node;
        while (current is not null && current.Ord >= 0)
        {
            parts.Push(current.Name);
            current = current.ParentOrd >= 0 ? _dirs![current.ParentOrd] : null;
        }

        return string.Join(Path.DirectorySeparatorChar, parts);
    }

    private static bool IsCanonicalRelative(string relativePath, ScanDirectoryNode parent, string leafName)
    {
        if (relativePath.Length == 0)
        {
            return false;
        }

        char primary = Path.DirectorySeparatorChar;
        char alt = Path.AltDirectorySeparatorChar;
        bool prevSeparator = true;
        foreach (char c in relativePath)
        {
            if (c == primary)
            {
                if (prevSeparator)
                {
                    return false;
                }

                prevSeparator = true;
            }
            else if (c == alt)
            {
                return false;
            }
            else
            {
                prevSeparator = false;
            }
        }

        if (prevSeparator)
        {
            return false;
        }

        // Canonical only when the leaf's parent chain spells this exact string; the
        // common single-level and well-formed cases land here and share the string.
        return parent.Ord < 0
            ? string.Equals(relativePath, leafName, StringComparison.Ordinal)
            : relativePath.EndsWith(
                string.Concat(primary, leafName), StringComparison.Ordinal);
    }

    /// <summary>
    /// Streams every retained entry back. Order is unspecified; the tree builder sorts.
    /// Only used for compatibility (the scanner builds spilled trees lazily instead).
    /// Inferred directories appear as folder entries here, which the eager list never
    /// held: counts and totals are unaffected, and no caller depends on their absence.
    /// </summary>
    private ScanEntry[] StreamEntriesLocked()
    {
        List<ScanEntry> all = new((int)Math.Min(int.MaxValue, _entryTotal));
        ScanStoreReader reader = _handle!.Reader;
        StreamDirLocked(reader, _rootDir!, string.Empty, all);
        foreach (ScanDirectoryNode dir in _dirs!)
        {
            // Folder entries for the skeleton itself (see the note above).
            all.Add(new ScanEntry(RelativeOfFullLocked(dir), NodeKind.Folder, 0, 0, dir.LastWriteTime));
        }

        return all.ToArray();
    }

    private void StreamDirLocked(
        ScanStoreReader reader, ScanDirectoryNode dir, string prefix, List<ScanEntry> all)
    {
        foreach (int row in dir.FileRows)
        {
            reader.ReadRecord(
                row, out _, out _, out long nameOffset, out int nameLength,
                out long logical, out long physical, out long ticks);
            string name = reader.ReadName(nameOffset, nameLength);
            string relative = prefix.Length == 0 ? name : string.Concat(prefix, Path.DirectorySeparatorChar, name);
            all.Add(new ScanEntry(relative, NodeKind.File, logical, physical, ScanDiskTree.TicksToTime(ticks)));
        }

        foreach (int ord in dir.ChildDirOrds)
        {
            ScanDirectoryNode child = _dirs![ord];
            string relative = prefix.Length == 0 ? child.Name : string.Concat(prefix, Path.DirectorySeparatorChar, child.Name);
            StreamDirLocked(reader, child, relative, all);
        }
    }

    private string RelativeOfFullLocked(ScanDirectoryNode dir)
    {
        Stack<string> parts = new();
        ScanDirectoryNode? current = dir;
        while (current is not null && current.Ord >= 0)
        {
            parts.Push(current.Name);
            current = current.ParentOrd >= 0 ? _dirs![current.ParentOrd] : null;
        }

        return string.Join(Path.DirectorySeparatorChar, parts);
    }

    /// <summary>
    /// Thrown past the budget while creating an inferred folder mid-insert. Caught by
    /// <see cref="TryAdd"/>'s spill path and reported as a spent budget, like any
    /// other failed claim.
    /// </summary>
    private sealed class ScanBudgetExhaustedException : Exception
    {
    }
}
