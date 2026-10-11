using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace Treemap;

/// <summary>
/// Lookup surface of a <see cref="TreemapSnapshot"/>: node and parent resolution without
/// walking the tree. Eager snapshots index every node up front; disk-backed snapshots
/// resolve through the scan store on demand, so publishing never materialises the whole
/// store into dictionaries.
/// </summary>
public interface ISnapshotIndex
{
    /// <summary>Total nodes in the snapshot, including the root.</summary>
    int NodeCount { get; }

    /// <summary>Resolves one node by id.</summary>
    bool TryGetNode(int id, [NotNullWhen(true)] out TreemapNode node);

    /// <summary>
    /// The true parent of a node in the whole snapshot. Returns false for the root and
    /// for unknown ids.
    /// </summary>
    bool TryGetParent(int id, out int parentId);
}

/// <summary>
/// Lifetime anchor for the storage behind a snapshot. Eager snapshots carry none;
/// disk-backed snapshots hold one reference each, released by <see cref="TreemapSnapshot.Dispose"/>
/// or by its finalizer, so an abandoned preview cannot keep temp files alive forever
/// while a displayed one keeps them alive as long as it is reachable.
/// </summary>
public interface ISnapshotLease : IDisposable
{
    /// <summary>
    /// Takes an additional reference sharing the same lifetime. The storage is
    /// released once every reference has been disposed or finalized.
    /// </summary>
    ISnapshotLease Retain();
}

/// <summary>
/// An immutable, atomically-published view of the model at a point in time.
/// </summary>
/// <remarks>
/// <para>
/// This is the hinge of the whole concurrency design. A snapshot is constructed
/// on a worker thread while the scanner holds its write lock, then published with a
/// single <c>Volatile.Write</c> / <c>Volatile.Read</c> pair. The render thread never
/// takes a lock: it grabs a reference and walks it freely.
/// </para>
///
/// <para>
/// Because instances are immutable and self-consistent, the renderer can hold one
/// across an entire frame — and the animator can hold <em>two</em> (previous and
/// next) simultaneously to interpolate between them. That is the capability a
/// reader/writer lock cannot provide, and the reason this design exists.
/// </para>
/// </remarks>
public sealed class TreemapSnapshot : IDisposable
{
    private readonly ISnapshotIndex _index;
    private ISnapshotLease? _lease;
    private bool _disposed;

    public TreemapSnapshot(TreemapNode root, long version, DateTimeOffset timestamp, string? rootPath = null)
        : this(root, version, timestamp, rootPath, index: null, lease: null)
    {
    }

    /// <summary>
    /// Builds a snapshot over an explicit index instead of indexing <paramref name="root"/>
    /// recursively. A disk-backed scanner passes its store index here, so publishing a
    /// full-volume preview costs no tree walk and retains no per-node dictionaries.
    /// The snapshot takes ownership of <paramref name="lease"/> when non-null.
    /// </summary>
    public TreemapSnapshot(
        TreemapNode root,
        long version,
        DateTimeOffset timestamp,
        string? rootPath,
        ISnapshotIndex? index,
        ISnapshotLease? lease = null)
    {
        ArgumentNullException.ThrowIfNull(root);

        Root = root;
        Version = version;
        Timestamp = timestamp;
        RootPath = rootPath;
        _index = index ?? EagerIndex.Build(root);
        _lease = lease;
    }

    public TreemapNode Root { get; }

    /// <summary>Monotonic counter, incremented on each publish.</summary>
    public long Version { get; }

    public DateTimeOffset Timestamp { get; }

    /// <summary>
    /// Optional source the tree was scanned from (normalized root path).
    /// Null for legacy/synthetic callers. Lets the controller tell two different
    /// scans apart when they reuse the same node ids.
    /// </summary>
    public string? RootPath { get; }

    /// <summary>The index behind <see cref="TryGetNode"/> and <see cref="TryGetParent"/>.</summary>
    public ISnapshotIndex NodeIndex => _index;

    public int NodeCount => _index.NodeCount;

    public bool TryGetNode(int id, [NotNullWhen(true)] out TreemapNode node) => _index.TryGetNode(id, out node);

    /// <summary>
    /// The true parent of a node in the whole snapshot, indexed once per publish.
    /// Returns false for the root and for unknown ids.
    /// </summary>
    public bool TryGetParent(int id, out int parentId) => _index.TryGetParent(id, out parentId);

    /// <summary>
    /// Display path of a node, built from the snapshot alone with no filesystem I/O.
    /// With a <see cref="RootPath"/>, the root resolves to that absolute source and
    /// descendants append with the source's own separator style; otherwise segments
    /// are joined with '/' and the root comes first.
    /// </summary>
    public string GetPath(int id)
    {
        if (!_index.TryGetNode(id, out TreemapNode node))
        {
            return id.ToString(CultureInfo.InvariantCulture);
        }

        List<string> segments = [node.Name];
        int current = id;
        while (_index.TryGetParent(current, out int parent)
            && _index.TryGetNode(parent, out TreemapNode parentNode))
        {
            segments.Add(parentNode.Name);
            current = parent;
        }

        segments.Reverse();

        if (RootPath is { Length: > 0 } source)
        {
            if (segments.Count <= 1)
            {
                return source;
            }

            char sep = source.Contains('\\') ? '\\'
                : source.Contains('/') ? '/'
                : Path.DirectorySeparatorChar;
            string trimmed = source.TrimEnd('\\', '/');
            return trimmed + sep + string.Join(sep, segments.Skip(1));
        }

        return string.Join("/", segments);
    }

    /// <summary>Builds a snapshot with a fresh version number.</summary>
    public static TreemapSnapshot Create(TreemapNode root, long version, string? rootPath = null)
        => new(root, version, DateTimeOffset.UtcNow, rootPath);

    /// <summary>Builds a lazy snapshot with a fresh version number over an explicit index.</summary>
    public static TreemapSnapshot Create(
        TreemapNode root, long version, string? rootPath, ISnapshotIndex index, ISnapshotLease? lease = null)
        => new(root, version, DateTimeOffset.UtcNow, rootPath, index, lease);

    /// <summary>
    /// Returns a copy carrying <paramref name="version"/> and <paramref name="timestamp"/>
    /// over the same root, index and storage. The publisher uses it to stamp a
    /// scanner-built snapshot without re-indexing; the lease is retained, so the copy
    /// and this instance share the lifetime.
    /// </summary>
    public TreemapSnapshot WithVersion(long version, DateTimeOffset timestamp)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return new TreemapSnapshot(Root, version, timestamp, RootPath, _index, _lease?.Retain());
    }

    /// <summary>
    /// Releases this snapshot's reference on the scan storage behind it. Eager
    /// snapshots hold nothing. After disposal, lookups still work while another live
    /// snapshot retains the storage, but the caller must not rely on that.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        ISnapshotLease? lease = Interlocked.Exchange(ref _lease, null);
        lease?.Dispose();
        GC.SuppressFinalize(this);
    }

    ~TreemapSnapshot()
    {
        ISnapshotLease? lease = Interlocked.Exchange(ref _lease, null);
        try
        {
            lease?.Dispose();
        }
        catch
        {
        }
    }

    /// <summary>
    /// The recursive index behind the legacy constructor. Unchanged behaviour, moved
    /// out of the snapshot so index-backed snapshots can skip it entirely.
    /// </summary>
    private sealed class EagerIndex : ISnapshotIndex
    {
        private readonly Dictionary<int, TreemapNode> _nodesById;
        private readonly Dictionary<int, int> _parentById;

        private EagerIndex(Dictionary<int, TreemapNode> nodesById, Dictionary<int, int> parentById)
        {
            _nodesById = nodesById;
            _parentById = parentById;
        }

        public static EagerIndex Build(TreemapNode root)
        {
            // Pre-size both maps from a counting pass to avoid resize array overlap.
            int count = CountNodes(root);
            Dictionary<int, TreemapNode> map = new(count);
            Dictionary<int, int> parents = new(count);
            Index(map, parents, root, parentId: -1);
            return new EagerIndex(map, parents);
        }

        public int NodeCount => _nodesById.Count;

        public bool TryGetNode(int id, [NotNullWhen(true)] out TreemapNode node) => _nodesById.TryGetValue(id, out node!);

        public bool TryGetParent(int id, out int parentId) => _parentById.TryGetValue(id, out parentId);

        /// <summary>
        /// Counts nodes so the lookup dictionaries can be pre-sized.
        /// Duplicate ids count once per visit: slight over-sizing is harmless.
        /// </summary>
        private static int CountNodes(TreemapNode node)
        {
            int count = 1;
            checked
            {
                IReadOnlyList<TreemapNode> children = node.Children;
                for (int i = 0; i < children.Count; i++)
                {
                    count += CountNodes(children[i]);
                }
            }

            return count;
        }

        private static void Index(
            Dictionary<int, TreemapNode> map, Dictionary<int, int> parents, TreemapNode node, int parentId)
        {
            map[node.Id] = node;
            if (parentId >= 0)
            {
                parents[node.Id] = parentId;
            }

            foreach (TreemapNode child in node.Children)
            {
                Index(map, parents, child, node.Id);
            }
        }
    }
}

/// <summary>
/// Publishes <see cref="TreemapSnapshot"/> instances to the render thread.
///
/// <para>
/// Mutations are serialised by an internal lock so a scanner can keep the working
/// tree mutable, while readers stay completely lock-free.
/// </para>
/// </summary>
public sealed class SnapshotPublisher
{
    // System.Threading.Lock (.NET 9+) is allocation-free and faster than Monitor.
    private readonly Lock _publishLock = new();
    private TreemapSnapshot _current;
    private long _version;

    public SnapshotPublisher(TreemapNode emptyRoot, string? rootPath = null)
    {
        ArgumentNullException.ThrowIfNull(emptyRoot);

        _current = new TreemapSnapshot(emptyRoot, 0, DateTimeOffset.UtcNow, rootPath);
    }

    /// <summary>The most recently published snapshot. Safe to call from any thread.</summary>
    public TreemapSnapshot Current => Volatile.Read(ref _current);

    /// <summary>
    /// Raised once per publish, after <see cref="Current"/> has moved on. It is a wake-up
    /// signal, not a delivery: a subscriber reads <see cref="Current"/> rather than
    /// assuming anything about which snapshot is newest.
    /// </summary>
    /// <remarks>
    /// Handlers run on the publishing thread with the writer lock released, so a handler
    /// may publish again without deadlocking, and readers stay lock-free. The publishing
    /// thread is still occupied until every handler returns, and an exception from a
    /// handler propagates to that publisher once the snapshot is already visible.
    /// Racing publishers can also notify out of version order, so consumers must simply
    /// act on the newest snapshot.
    /// </remarks>
    public event Action? Published;

    /// <summary>
    /// Publishes a new snapshot built from <paramref name="root"/>. Returns the
    /// published instance so the caller can hand it straight to an animator.
    /// Each publication stores exactly the supplied <paramref name="rootPath"/>
    /// (null by default for legacy callers): nothing is inherited from the
    /// previous snapshot, so a restore passes the prior
    /// <see cref="TreemapSnapshot.RootPath"/> explicitly, including null when
    /// restoring to the initial placeholder. Production publishers always pass
    /// their source explicitly on previews, finals and restores.
    /// </summary>
    public TreemapSnapshot Publish(TreemapNode root, string? rootPath = null)
    {
        ArgumentNullException.ThrowIfNull(root);

        TreemapSnapshot snapshot;

        lock (_publishLock)
        {
            snapshot = new TreemapSnapshot(root, ++_version, DateTimeOffset.UtcNow, rootPath);

            // Release-store, issued while the writer lock is still held. The version is
            // allocated and the reference is published as one step, so two concurrent
            // publishers can never interleave into an out-of-order version sequence in
            // _current. Readers stay lock-free: they simply Volatile.Read this field.
            Volatile.Write(ref _current, snapshot);
        }

        // Outside the lock: a subscriber may republish without deadlocking against this
        // call, and readers keep running while it does.
        Published?.Invoke();
        return snapshot;
    }

    /// <summary>
    /// Publishes a scanner-built snapshot, stamping it with the next version instead of
    /// re-indexing it. A disk-backed scan passes its lazy snapshot here, so neither the
    /// preview interval nor the final publish walks the store. The published copy shares
    /// the snapshot's storage lease; the passed instance should be disposed by the
    /// caller once published.
    /// </summary>
    public TreemapSnapshot PublishSnapshot(TreemapSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        TreemapSnapshot stamped;

        lock (_publishLock)
        {
            stamped = snapshot.WithVersion(++_version, DateTimeOffset.UtcNow);
            Volatile.Write(ref _current, stamped);
        }

        Published?.Invoke();
        return stamped;
    }
}
