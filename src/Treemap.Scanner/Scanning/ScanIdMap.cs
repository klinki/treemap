namespace Treemap.Scanning;

/// <summary>
/// Hands out <see cref="TreemapNode.Id"/> values that stay attached to the same path
/// from one returned tree to the next. Production builds reserve below-root paths
/// scoped to their scan root (<see cref="BeginBuild(string)"/>); the absolute-path
/// entry point remains for the legacy contract.
/// </summary>
/// <remarks>
/// <para>
/// Not positional numbering: the controller keeps focus by node id, so adding one sibling
/// would renumber everything after it and move the focus onto a different folder.
/// </para>
///
/// <para>
/// <b>Guaranteed:</b> a path present in two consecutive returned trees keeps its id in
/// both. That is narrower than "stable forever" - a path that disappeared and came back is
/// a new node, because the tree in between never showed it. Only paths the new tree
/// contains are carried over, so retention needs no bookkeeping.
/// </para>
///
/// <para>
/// A build becomes the committed map only once a result exists, so a cancelled or failed
/// scan cannot rewrite the identity of the tree the user is looking at. The scan root is
/// id 1 and is in neither map; keys use <see cref="ScanPath.NameComparer"/>.
/// </para>
///
/// <para>
/// One active transaction: a single pending map plus the root that scopes it (null for
/// the legacy absolute-path mode). Opening a build discards any uncommitted one,
/// including one opened in the other mode. Committed ids are reused only when the
/// committed root matches the pending one - same root and same mode - so a different
/// root never reuses a wrong path's id.
/// </para>
///
/// <para>
/// Small maps live in dictionaries exactly as before. Past <see cref="SpillThreshold"/>
/// entries the map spills to a <see cref="DiskIdentityIndex"/>: keys move to temp log
/// files and managed heap keeps only hash-to-offset slots, so a full-volume scan keeps
/// stable ids without retaining every path string. Behaviour, including the reuse,
/// forget and abort rules above, is unchanged across the spill.
/// </para>
/// </remarks>
internal sealed class ScanIdMap
{
    /// <summary>The scan root's id, outside the map.</summary>
    public const int RootId = 1;

    private readonly Lock _gate = new();
    private Dictionary<string, int> _committed = new(ScanPath.NameComparer);

    /// <summary>
    /// The root the committed map belongs to, or null for a legacy absolute-path
    /// commit. Null until the first scoped commit; only replaced by a commit, so an
    /// aborted rescan of another root leaves it - and its ids - untouched.
    /// </summary>
    private string? _committedRoot;

    private Dictionary<string, int>? _pending;

    /// <summary>Null for a legacy build, otherwise the normalized scoped root.</summary>
    private string? _pendingRoot;

    private DiskIdentityIndex? _spilled;

    // Ids 0 and 1 belong to the root, which is not in the map, so the first reserved id
    // is 2. Numbers are never reused: a path that disappears and comes back is a new
    // node, and reusing its number would let a stale snapshot claim it.
    private long _nextId = RootId + 1;

    /// <summary>
    /// Entries (committed plus pending) past which the map spills to disk. Tests lower
    /// it to exercise the disk index on tiny trees; production scans of a volume pass
    /// it early and stay spilled.
    /// </summary>
    internal int SpillThreshold { get; set; } = 200_000;

    /// <summary>Opens a legacy absolute-path build, discarding any uncommitted build.</summary>
    public void BeginBuild() => OpenBuild(null);

    /// <summary>Opens a root-scoped build for <see cref="ReserveRelative(string)"/>.</summary>
    public void BeginBuild(string rootPath) => OpenBuild(ScanPath.Normalize(rootPath));

    private void OpenBuild(string? root)
    {
        lock (_gate)
        {
            bool match = root is null
                ? _committedRoot is null
                : _committedRoot is not null && string.Equals(_committedRoot, root, ScanPath.NameComparison);
            _pending = new Dictionary<string, int>(match ? _committed.Count + 64 : 64, ScanPath.NameComparer);
            _pendingRoot = root;
            _spilled?.ClearPending();
        }
    }

    /// <summary>Promotes the current build. Call only once a result exists.</summary>
    public void Commit()
    {
        lock (_gate)
        {
            if (_spilled is not null)
            {
                _spilled.Commit();
            }
            else if (_pending is not null)
            {
                _committed = _pending;
                MaybeSpillLocked();
            }

            _committedRoot = _pendingRoot;
            _pending = null;
            _pendingRoot = null;
        }
    }

    /// <summary>
    /// Drops the current build without promoting it. Called from where a commit would have
    /// happened, so a failed or cancelled scan leaves no half-read mapping behind.
    /// </summary>
    public void Abort()
    {
        lock (_gate)
        {
            _pending = null;
            _pendingRoot = null;
            _spilled?.ClearPending();
        }
    }

    /// <summary>
    /// Returns the id bound to <paramref name="absolutePath"/>. Legacy mode only.
    /// </summary>
    /// <exception cref="InvalidOperationException">No legacy build is open, or the 32-bit id space is exhausted.</exception>
    public int Reserve(string absolutePath)
    {
        lock (_gate)
        {
            if (_pending is null || _pendingRoot is not null)
            {
                throw new InvalidOperationException("No scan build is open.");
            }

            if (_spilled is not null)
            {
                return _spilled.Reserve(
                    DiskIdentityIndex.FoldKey(absolutePath), MintLocked, _committedRoot is null);
            }

            return ReserveLocked(absolutePath, _committedRoot is null);
        }
    }

    /// <summary>
    /// Returns the id bound to <paramref name="relativePath"/> below the build's root.
    /// The caller passes the canonical below-root spelling and may share the
    /// <see cref="ScanEntry.RelativePath"/> string itself: the map keeps the reference.
    /// Past the spill threshold the key is copied to the disk log instead and the
    /// caller's string is free as soon as this returns.
    /// </summary>
    /// <exception cref="InvalidOperationException">No scoped build is open, or the 32-bit id space is exhausted.</exception>
    public int ReserveRelative(string relativePath)
    {
        string key = CanonicalRelative(relativePath);
        lock (_gate)
        {
            string? pendingRoot = _pendingRoot;
            if (_pending is null || pendingRoot is null)
            {
                throw new InvalidOperationException("No scan build is open.");
            }

            bool reuse = _committedRoot is not null
                && string.Equals(_committedRoot, pendingRoot, ScanPath.NameComparison);
            if (_spilled is not null)
            {
                return _spilled.Reserve(DiskIdentityIndex.FoldKey(key), MintLocked, reuse);
            }

            return ReserveLocked(key, reuse);
        }
    }

    /// <summary>
    /// Tracked reservation for the disk-spill path: reserves like
    /// <see cref="ReserveRelative(string)"/> and reports whether the key was already
    /// bound in the pending build (a duplicate path within the scan, which the
    /// collector overwrites in place). The row itself travels in the disk log once
    /// spilled, so no per-file heap is needed to find it again.
    /// </summary>
    /// <exception cref="InvalidOperationException">No scoped build is open, or the 32-bit id space is exhausted.</exception>
    internal (int Id, bool IsDuplicate) ReserveRelativeTracked(string relativePath)
    {
        string key = CanonicalRelative(relativePath);
        lock (_gate)
        {
            string? pendingRoot = _pendingRoot;
            if (_pending is null || pendingRoot is null)
            {
                throw new InvalidOperationException("No scan build is open.");
            }

            bool reuse = _committedRoot is not null
                && string.Equals(_committedRoot, pendingRoot, ScanPath.NameComparison);
            if (_spilled is not null)
            {
                return _spilled.ReserveTracked(DiskIdentityIndex.FoldKey(key), MintLocked, reuse);
            }

            Dictionary<string, int> pending = _pending;
            if (pending.TryGetValue(key, out int id))
            {
                return (id, true);
            }

            if (reuse && _committed.TryGetValue(key, out id))
            {
                pending[key] = id;
                MaybeSpillLocked();
                return (id, false);
            }

            id = MintLocked();
            pending[key] = id;
            MaybeSpillLocked();
            return (id, false);
        }
    }

    /// <summary>True while a root-scoped build is open for <see cref="ReserveRelative(string)"/>.</summary>
    internal bool HasOpenScopedBuild
    {
        get
        {
            lock (_gate)
            {
                return _pending is not null && _pendingRoot is not null;
            }
        }
    }

    /// <summary>
    /// Records the scan-store row alongside a tracked reservation. No-op before the
    /// spill (the dictionary build needs no rows); afterwards it patches the pending
    /// log so a duplicate path within the scan overwrites its own record.
    /// </summary>
    /// <exception cref="InvalidOperationException">No scoped build is open.</exception>
    internal void NoteRow(string relativePath, int row)
    {
        lock (_gate)
        {
            if (_pending is null || _pendingRoot is null)
            {
                throw new InvalidOperationException("No scan build is open.");
            }

            _spilled?.UpdatePendingRow(DiskIdentityIndex.FoldKey(CanonicalRelative(relativePath)), row);
        }
    }

    // Caller holds the gate. Reuses the pending id, else the committed one when allowed,
    // else mints a fresh id. Never clamps: a saturated id would alias later nodes.
    private int ReserveLocked(string key, bool reuseCommitted)
    {
        Dictionary<string, int> pending = _pending!;
        if (pending.TryGetValue(key, out int id)
            || (reuseCommitted && _committed.TryGetValue(key, out id)))
        {
            pending[key] = id;
            MaybeSpillLocked();
            return id;
        }

        id = MintLocked();
        pending[key] = id;
        MaybeSpillLocked();
        return id;
    }

    // Caller holds the gate.
    private int MintLocked()
    {
        if (_nextId >= int.MaxValue)
        {
            throw new InvalidOperationException(
                "Node id space exhausted. This scanner instance has seen more distinct paths than a 32-bit id can address; create a new FileSystemScanner.");
        }

        return (int)_nextId++;
    }

    // Caller holds the gate. Moves both dictionaries to the disk index once they no
    // longer fit the heap budget comfortably, then drops the strings.
    private void MaybeSpillLocked()
    {
        if (_spilled is not null)
        {
            return;
        }

        long entries = (long)_committed.Count + (long)(_pending?.Count ?? 0);
        if (entries < SpillThreshold)
        {
            return;
        }

        DiskIdentityIndex spilled = DiskIdentityIndex.Create();
        try
        {
            spilled.Import(_committed, _pending ?? new Dictionary<string, int>(ScanPath.NameComparer));
        }
        catch
        {
            spilled.Dispose();
            throw;
        }

        _spilled = spilled;
        _committed = new Dictionary<string, int>(ScanPath.NameComparer);
    }

    /// <summary>Scoped map key: folds the alternate separator to the primary one.</summary>
    private static string CanonicalRelative(string relativePath)
        => DiskIdentityIndex.FoldKey(relativePath);

    /// <summary>Id for the synthetic free-space block of the build's root scan.</summary>
    /// <remarks>
    /// Keyed on a path no filesystem can produce - NUL is illegal in a path on every
    /// platform the scanner runs on - so it can never collide with a real entry.
    /// </remarks>
    public int ReserveFreeSpaceScoped() => ReserveRelative("\0#free-space");

    /// <summary>
    /// Id for the synthetic unaccounted-space block, keyed like
    /// <see cref="ReserveFreeSpaceScoped"/> under its own suffix so the two blocks never
    /// share an id with each other or with a real entry.
    /// </summary>
    public int ReserveUnknownSpaceScoped() => ReserveRelative("\0#unknown-space");
}
