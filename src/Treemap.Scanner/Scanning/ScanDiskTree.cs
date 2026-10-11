using System.Diagnostics.CodeAnalysis;

namespace Treemap.Scanning;

/// <summary>
/// Immutable capture of a spilled scan at one point in time. The directory skeleton is
/// shared live (it is append-only during a scan: nodes are added, never removed or
/// renamed) while every count is fenced, so a preview holds exactly the entries that
/// existed when it was captured even as the scan keeps appending behind it. Reset (on
/// fallback) runs under the preview gate, which is the only mutation besides appends.
/// </summary>
internal sealed class ScanStoreView
{
    public required ScanStoreHandle Handle { get; init; }

    /// <summary>Live directory skeleton, append-only. Only ordinals below <see cref="DirFence"/> are visible.</summary>
    public required IReadOnlyList<ScanDirectoryNode> Dirs { get; init; }

    /// <summary>Live root node (ordinal -1, id 1). Its lists are fenced below.</summary>
    public required ScanDirectoryNode RootDir { get; init; }

    public required int DirFence { get; init; }

    /// <summary>Per-directory visible file-row counts, length <see cref="DirFence"/>.</summary>
    public required int[] FileFences { get; init; }

    /// <summary>Per-directory visible child-dir counts, length <see cref="DirFence"/>.</summary>
    public required int[] ChildFences { get; init; }

    public required int RootFileFence { get; init; }

    public required int RootChildFence { get; init; }

    /// <summary>File rows below this index are visible.</summary>
    public required long RowFence { get; init; }

    public required string RootName { get; init; }

    public required NodeKind RootKind { get; init; }

    public required long RootLogical { get; init; }

    public required long RootPhysical { get; init; }

    /// <summary>Files plus directories, matching the eager entry count (the root is never an entry).</summary>
    public long EntryTotal => (long)DirFence + RowFence;

    /// <summary>
    /// Represented bytes for exactly the fenced entries, captured with the fences so a
    /// preview never mixes a newer total with an older entry list.
    /// </summary>
    public required long RepresentedBytes { get; init; }
}

/// <summary>
/// Builds lazy <see cref="TreemapNode"/> trees over a <see cref="ScanStoreView"/>.
/// Building a root is O(1): levels materialise one at a time through the view's fences
/// and repeat visits are served by the store's bounded cache, never by retained nodes.
/// </summary>
internal static class ScanDiskTree
{
    public static TreemapNode BuildRoot(ScanStoreView view, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return TreemapNode.CreateLazy(
            ScanIdMap.RootId, view.RootName, view.RootKind,
            view.RootLogical, view.RootPhysical, view.RootDir.LastWriteTime, 0,
            // The token is checked once above, never captured: a snapshot must stay
            // readable after the scan that produced it, even if the caller cancels
            // its token once the scan has returned.
            () => BuildChildList(view, view.RootDir, view.RootFileFence, view.RootChildFence, CancellationToken.None));
    }

    public static TreemapNode BuildDirectory(
        ScanStoreView view, ScanDirectoryNode dir, int fileFence, int childFence)
        => TreemapNode.CreateLazy(
            dir.Id, dir.Name, NodeKind.Folder, dir.LogicalSize, dir.PhysicalSize, dir.LastWriteTime, 0,
            () => BuildChildList(view, dir, fileFence, childFence, CancellationToken.None));

    public static TreemapNode BuildFile(ScanStoreView view, long row)
    {
        ScanStoreReader reader = view.Handle.Reader;
        reader.ReadRecord(
            row, out int id, out _, out long nameOffset, out int nameLength,
            out long logical, out long physical, out long ticks);
        string name = reader.ReadName(nameOffset, nameLength);
        return TreemapNode.Create(
            id, name, NodeKind.File, logical, physical, TicksToTime(ticks), 0);
    }

    private static TreemapNode[] BuildChildList(
        ScanStoreView view, ScanDirectoryNode parent, int fileFence, int childFence,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ScanNodeCache cache = view.Handle.Cache;
        ScanNodeCache.ChildKey key = new(parent.Ord, fileFence, childFence);
        if (cache.TryGetChildList(key, out TreemapNode[] cached))
        {
            return cached;
        }

        List<OpenChild> open = new((int)Math.Min(int.MaxValue, (long)fileFence + childFence));
        ScanStoreReader reader = view.Handle.Reader;

        int files = Math.Min(fileFence, parent.FileRows.Count);
        for (int i = 0; i < files; i++)
        {
            long row = parent.FileRows[i];
            if (row >= view.RowFence)
            {
                break;
            }

            reader.ReadRecord(
                row, out int id, out _, out long nameOffset, out int nameLength,
                out long logical, out long physical, out long ticks);
            string name = reader.ReadName(nameOffset, nameLength);
            open.Add(new OpenChild(
                name, TreemapNode.Create(id, name, NodeKind.File, logical, physical, TicksToTime(ticks), 0)));
        }

        int dirs = Math.Min(childFence, parent.ChildDirOrds.Count);
        for (int i = 0; i < dirs; i++)
        {
            int ord = parent.ChildDirOrds[i];
            if (ord < 0 || ord >= view.DirFence)
            {
                continue;
            }

            ScanDirectoryNode child = view.Dirs[ord];
            open.Add(new OpenChild(
                child.Name,
                TreemapNode.CreateLazy(
                    child.Id, child.Name, NodeKind.Folder,
                    child.LogicalSize, child.PhysicalSize, child.LastWriteTime, 0,
                    () => BuildChildList(
                        view, child,
                        view.FileFences[ord], view.ChildFences[ord],
                        CancellationToken.None))));
        }

        open.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));

        TreemapNode[] nodes = new TreemapNode[open.Count];
        long bytes = 0;
        for (int i = 0; i < open.Count; i++)
        {
            nodes[i] = open[i].Node;
            bytes += 64 + (2L * open[i].Name.Length);
        }

        cache.AddChildList(key, nodes, bytes);
        return nodes;
    }

    public static DateTimeOffset? TicksToTime(long ticks)
        => ticks < 0 ? null : new DateTimeOffset(ticks, TimeSpan.Zero);

    public static long TimeToTicks(DateTimeOffset? time)
        => time?.UtcTicks ?? -1;

    private readonly record struct OpenChild(string Name, TreemapNode Node);
}

/// <summary>
/// <see cref="ISnapshotIndex"/> over a <see cref="ScanStoreView"/> plus the synthetic
/// space overlay. Ids resolve through the handle's chunked slot log and parents through
/// one record or descriptor read each: publishing or querying never walks the store.
/// </summary>
internal sealed class ScanStoreSnapshotIndex : ISnapshotIndex
{
    private readonly ScanStoreView _view;
    private readonly IReadOnlyDictionary<int, TreemapNode> _overlay;
    private readonly int _overlayParent;
    private readonly TreemapNode? _rootOverride;

    public ScanStoreSnapshotIndex(
        ScanStoreView view,
        IReadOnlyDictionary<int, TreemapNode>? overlay = null,
        int overlayParent = ScanIdMap.RootId,
        TreemapNode? rootOverride = null)
    {
        _view = view;
        _overlay = overlay ?? new Dictionary<int, TreemapNode>();
        _overlayParent = overlayParent;
        _rootOverride = rootOverride;
    }

    /// <summary>Nodes in the store plus the overlay, saturating instead of wrapping.</summary>
    public int NodeCount
    {
        get
        {
            long total = 1L + _view.DirFence + Math.Min((long)int.MaxValue, _view.RowFence) + _overlay.Count;
            return total > int.MaxValue ? int.MaxValue : (int)total;
        }
    }

    public bool TryGetNode(int id, [NotNullWhen(true)] out TreemapNode node)
    {
        if (_overlay.TryGetValue(id, out TreemapNode extra))
        {
            node = extra;
            return true;
        }

        if (id == ScanIdMap.RootId)
        {
            // The published root, not a rebuilt one: space blocks appended after the
            // view was captured belong to it, and lookups must agree with Root.
            node = _rootOverride ?? ScanDiskTree.BuildRoot(_view, CancellationToken.None);
            return true;
        }

        ScanNodeCache cache = _view.Handle.Cache;
        if (cache.TryGetNode(id, out TreemapNode? hit))
        {
            node = hit;
            return true;
        }

        if (!_view.Handle.TryFindSlot(id, out int slot))
        {
            node = null!;
            return false;
        }

        if (slot >= 0)
        {
            if ((long)slot >= _view.RowFence)
            {
                node = null!;
                return false;
            }

            node = ScanDiskTree.BuildFile(_view, slot);
        }
        else
        {
            int ord = ~slot;
            if (ord < 0 || ord >= _view.DirFence)
            {
                node = null!;
                return false;
            }

            ScanDirectoryNode dir = _view.Dirs[ord];
            node = ScanDiskTree.BuildDirectory(_view, dir, _view.FileFences[ord], _view.ChildFences[ord]);
        }

        cache.AddNode(id, node, 128 + (2L * node.Name.Length));
        return true;
    }

    public bool TryGetParent(int id, out int parentId)
    {
        if (_overlay.ContainsKey(id))
        {
            parentId = _overlayParent;
            return true;
        }

        if (id == ScanIdMap.RootId)
        {
            parentId = 0;
            return false;
        }

        if (!_view.Handle.TryFindSlot(id, out int slot))
        {
            parentId = 0;
            return false;
        }

        if (slot >= 0)
        {
            if ((long)slot >= _view.RowFence)
            {
                parentId = 0;
                return false;
            }

            _view.Handle.Reader.ReadRecord(
                slot, out _, out int parentOrd, out _, out _, out _, out _, out _);
            if (parentOrd < 0)
            {
                parentId = ScanIdMap.RootId;
            }
            else if (parentOrd >= _view.DirFence)
            {
                parentId = 0;
                return false;
            }
            else
            {
                parentId = _view.Dirs[parentOrd].Id;
            }

            return true;
        }

        int ord = ~slot;
        if (ord < 0 || ord >= _view.DirFence)
        {
            parentId = 0;
            return false;
        }

        int dirParent = _view.Dirs[ord].ParentOrd;
        parentId = dirParent < 0 ? ScanIdMap.RootId : _view.Dirs[dirParent].Id;
        return true;
    }
}
