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
/// id 1 and is never looked up.
/// </para>
///
/// <para>
/// <b>No per-path table.</b> A scanned entry finds its previous id in the last accepted
/// tree itself: every node there already holds its name and id, and its children are
/// sorted. The string maps below only serve the legacy absolute-path mode, the legacy
/// builder and the two synthetic space blocks.
/// </para>
///
/// <para>
/// One active transaction: a single pending map plus the root that scopes it (null for
/// the legacy absolute-path mode). Opening a build discards any uncommitted one,
/// including one opened in the other mode. Committed ids are reused only when the
/// committed root matches the pending one - same root and same mode - so a different
/// root never reuses a wrong path's id.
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

    /// <summary>
    /// The last accepted tree, which is also the previous id of every path in it. Shared
    /// with the published snapshot, so remembering it costs nothing while it is on screen.
    /// </summary>
    private TreemapNode? _committedTree;

    /// <summary>The committed tree when the open build may reuse its ids, otherwise null.</summary>
    private TreemapNode? _pendingPrior;

    // Ids 0 and 1 belong to the root, which is not in the map, so the first reserved id
    // is 2. Numbers are never reused: a path that disappears and comes back is a new
    // node, and reusing its number would let a stale snapshot claim it.
    private long _nextId = RootId + 1;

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
            _pendingPrior = match && root is not null ? _committedTree : null;
        }
    }

    /// <summary>
    /// The tree whose ids the open build may reuse: the last accepted tree of the same
    /// scan root, or null for a first scan or another root.
    /// </summary>
    public TreemapNode? PriorRoot
    {
        get
        {
            lock (_gate)
            {
                return _pendingPrior;
            }
        }
    }

    /// <summary>
    /// Promotes the current build. Call only once a result exists. <paramref name="tree"/>
    /// is that result's root; the next build of the same root takes its ids from it.
    /// </summary>
    public void Commit(TreemapNode? tree = null)
    {
        lock (_gate)
        {
            if (_pending is null)
            {
                return;
            }

            _committed = _pending;
            _committedRoot = _pendingRoot;
            _committedTree = tree;
            _pending = null;
            _pendingRoot = null;
            _pendingPrior = null;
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
            _pendingPrior = null;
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

            return ReserveLocked(absolutePath, _committedRoot is null);
        }
    }

    /// <summary>
    /// Returns the id bound to <paramref name="relativePath"/> below the build's root.
    /// The caller passes the canonical below-root spelling and may share the
    /// <see cref="ScanEntry.RelativePath"/> string itself: the map keeps the reference.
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
            return ReserveLocked(key, reuse);
        }
    }

    // Caller holds the gate. Reuses the pending id, else the committed one when allowed,
    // else mints a fresh id.
    private int ReserveLocked(string key, bool reuseCommitted)
    {
        Dictionary<string, int> pending = _pending!;
        if (pending.TryGetValue(key, out int id)
            || (reuseCommitted && _committed.TryGetValue(key, out id)))
        {
            pending[key] = id;
            return id;
        }

        id = MintLocked();
        pending[key] = id;
        return id;
    }

    /// <summary>Scoped map key: folds the alternate separator to the primary one.</summary>
    private static string CanonicalRelative(string relativePath)
    {
        if (relativePath.Length == 0)
        {
            return relativePath;
        }

        char primary = Path.DirectorySeparatorChar;
        char alt = Path.AltDirectorySeparatorChar;
        foreach (char c in relativePath)
        {
            if (c == alt && alt != primary)
            {
                return relativePath.Replace(alt, primary);
            }
        }

        return relativePath;
    }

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

    /// <summary>
    /// Returns an id for a name the caller has not seen in its folder yet: the one it had
    /// in the last accepted tree, or a fresh one. Names match exactly, so names differing
    /// only in case are separate entries, as they are on a case-sensitive directory.
    /// The caller keeps the id for as long as it keeps the entry; asking again for a name
    /// that is not in the last accepted tree mints another id.
    /// </summary>
    /// <param name="priorParent">The folder's node in the last accepted tree, if it was there.</param>
    /// <param name="name">Basename of the entry.</param>
    /// <param name="prior">The entry's own node in the last accepted tree, or null.</param>
    /// <exception cref="InvalidOperationException">No scoped build is open, or the 32-bit id space is exhausted.</exception>
    public int ReserveChild(TreemapNode? priorParent, string name, out TreemapNode? prior)
    {
        ArgumentNullException.ThrowIfNull(name);
        prior = priorParent is null ? null : FindChild(priorParent, name);

        lock (_gate)
        {
            if (_pending is null || _pendingRoot is null)
            {
                throw new InvalidOperationException("No scan build is open.");
            }

            return prior?.Id ?? MintLocked();
        }
    }

    /// <summary>
    /// Binary search over a built folder. Builds sort children by ordinal name; only the
    /// root may carry synthetic space blocks, and those trail the sorted entries.
    /// </summary>
    private static TreemapNode? FindChild(TreemapNode parent, string name)
    {
        IReadOnlyList<TreemapNode> children = parent.Children;
        int high = children.Count - 1;
        while (high >= 0 && children[high].IsSpace)
        {
            high--;
        }

        int low = 0;
        while (low <= high)
        {
            int middle = low + ((high - low) / 2);
            TreemapNode candidate = children[middle];
            int order = string.CompareOrdinal(candidate.Name, name);
            if (order == 0)
            {
                return candidate;
            }

            if (order < 0)
            {
                low = middle + 1;
            }
            else
            {
                high = middle - 1;
            }
        }

        return null;
    }

    // Caller holds the gate. Never clamps: a saturated id would alias later nodes.
    private int MintLocked()
    {
        if (_nextId >= int.MaxValue)
        {
            throw new InvalidOperationException(
                "Node id space exhausted. This scanner instance has seen more distinct paths than a 32-bit id can address; create a new FileSystemScanner.");
        }

        return (int)_nextId++;
    }
}
