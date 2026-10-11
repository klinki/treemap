using System.Diagnostics.CodeAnalysis;
using System.IO.Enumeration;

namespace Treemap;

/// <summary>
/// Filename filtering as a lazy snapshot projection. The controller's inline projection
/// rebuilds the whole tree eagerly, which is what makes filtering a full-volume scan
/// cost a second full tree in managed heap. This helper instead walks the source once,
/// streaming, retaining only per-directory match statistics, and returns a snapshot
/// whose nodes materialise one level at a time without caching: holding the filtered
/// view pins the statistics (directories only), never the matching files.
/// </summary>
/// <remarks>
/// Semantics mirror the controller's projection exactly: space blocks are dropped,
/// files keep their nodes when their basename matches the glob, directories survive
/// only with at least one matching descendant (the root always survives), sizes are
/// saturating sums of the kept children, and ids are preserved. Like the eager
/// snapshot index, duplicate ids resolve last-visit-wins.
/// </remarks>
public static class SnapshotFilter
{
    /// <summary>
    /// Projects <paramref name="source"/> through a filename glob (<c>*</c> and
    /// <c>?</c>, case-insensitive, basenames only). Blank or <c>*</c> returns
    /// <paramref name="source"/> unchanged.
    /// </summary>
    public static TreemapSnapshot CreateFiltered(
        TreemapSnapshot source, string? pattern, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);

        if (string.IsNullOrWhiteSpace(pattern) || pattern.Trim() == "*")
        {
            return source;
        }

        string glob = pattern.Trim();
        TreemapNode sourceRoot = source.Root;

        if (sourceRoot.IsSpace || sourceRoot.Kind == NodeKind.File)
        {
            // No subtree to stream: mirror the eager projection exactly. A matching
            // file root keeps its node and counts one file; anything else is an empty
            // root that still counts as one node.
            Dictionary<int, DirStats> empty = [];
            TreemapNode single = BuildRoot(sourceRoot, glob, empty);
            return new TreemapSnapshot(
                single, source.Version, source.Timestamp, source.RootPath,
                new FilteredIndex(source, glob, empty, keptNodes: 1));
        }

        // One streaming pass, directories only retained. Files are glob-tested while
        // their names are in hand and contribute to their ancestors' accumulators on
        // the explicit stack; nothing per-file is kept.
        Dictionary<int, DirStats> stats = [];
        int keptNodes = 0;

        // Post-order with an explicit stack: frames hold the source node, its children
        // fetched once, the next child index, and the running kept-totals of the
        // children seen so far.
        List<Frame> stack = new() { new Frame(sourceRoot, isRoot: true) };
        while (stack.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Frame frame = stack[^1];
            IReadOnlyList<TreemapNode> children = frame.Children;
            if (frame.Next < children.Count)
            {
                TreemapNode child = children[frame.Next];
                frame.Next++;
                if (child.IsSpace)
                {
                    continue;
                }

                if (child.Kind == NodeKind.File)
                {
                    if (GlobMatches(child.Name, glob))
                    {
                        frame.KeptLogical = AddSaturating(frame.KeptLogical, child.LogicalSize);
                        frame.KeptPhysical = AddSaturating(frame.KeptPhysical, child.PhysicalSize);
                        frame.KeptFiles++;
                        frame.HasMatch = true;
                    }

                    continue;
                }

                stack.Add(new Frame(child));
                continue;
            }

            stack.RemoveAt(stack.Count - 1);
            bool keep = frame.IsRoot || frame.HasMatch;
            int subtree = 0;
            if (keep)
            {
                stats[frame.Node.Id] = new DirStats(
                    frame.KeptLogical, frame.KeptPhysical, frame.KeptFiles, HasMatch: true);
                subtree = checked(1 + (int)Math.Min(int.MaxValue, frame.KeptFiles) + frame.KeptChildNodes);
            }

            if (stack.Count > 0)
            {
                Frame parent = stack[^1];
                if (keep && !frame.IsRoot)
                {
                    parent.KeptLogical = AddSaturating(parent.KeptLogical, frame.KeptLogical);
                    parent.KeptPhysical = AddSaturating(parent.KeptPhysical, frame.KeptPhysical);
                    parent.KeptFiles += frame.KeptFiles;
                    parent.KeptChildNodes += subtree;
                    parent.HasMatch |= frame.HasMatch;
                }
            }
            else
            {
                keptNodes = subtree;
            }
        }

        TreemapNode root = BuildRoot(sourceRoot, glob, stats);
        FilteredIndex index = new(source, glob, stats, keptNodes);
        return new TreemapSnapshot(root, source.Version, source.Timestamp, source.RootPath, index);
    }

    /// <summary>
    /// Counts file nodes under <paramref name="root"/> iteratively, without retaining
    /// the walk. Used once per filter change, like the controller's cached count.
    /// </summary>
    public static long CountFiles(TreemapNode root, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(root);

        long count = 0;
        Stack<IReadOnlyList<TreemapNode>> stack = new();
        stack.Push(new[] { root });
        while (stack.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            IReadOnlyList<TreemapNode> level = stack.Pop();
            for (int i = 0; i < level.Count; i++)
            {
                TreemapNode node = level[i];
                if (node.Kind == NodeKind.File)
                {
                    count++;
                }
                else if (node.Children.Count > 0)
                {
                    stack.Push(node.Children);
                }
            }
        }

        return count;
    }

    private static TreemapNode BuildRoot(
        TreemapNode sourceRoot, string glob, Dictionary<int, DirStats> stats)
    {
        if (sourceRoot.IsSpace)
        {
            return TreemapNode.Create(
                sourceRoot.Id, sourceRoot.Name, sourceRoot.Kind, 0, 0,
                sourceRoot.LastWriteTime, sourceRoot.ColorGroup);
        }

        if (sourceRoot.Kind == NodeKind.File)
        {
            return GlobMatches(sourceRoot.Name, glob)
                ? sourceRoot
                : TreemapNode.Create(
                    sourceRoot.Id, sourceRoot.Name, sourceRoot.Kind, 0, 0,
                    sourceRoot.LastWriteTime, sourceRoot.ColorGroup);
        }

        stats.TryGetValue(sourceRoot.Id, out DirStats rootStats);
        return TreemapNode.CreateLazy(
            sourceRoot.Id, sourceRoot.Name, sourceRoot.Kind,
            rootStats.Logical, rootStats.Physical,
            sourceRoot.LastWriteTime, sourceRoot.ColorGroup,
            () => FilterChildren(sourceRoot, glob, stats));
    }

    private static TreemapNode BuildDir(TreemapNode source, string glob, Dictionary<int, DirStats> stats)
    {
        stats.TryGetValue(source.Id, out DirStats s);
        return TreemapNode.CreateLazy(
            source.Id, source.Name, source.Kind, s.Logical, s.Physical,
            source.LastWriteTime, source.ColorGroup,
            () => FilterChildren(source, glob, stats));
    }

    private static IReadOnlyList<TreemapNode> FilterChildren(
        TreemapNode source, string glob, Dictionary<int, DirStats> stats)
    {
        IReadOnlyList<TreemapNode> children = source.Children;
        List<TreemapNode>? kept = null;
        foreach (TreemapNode child in children)
        {
            if (child.IsSpace)
            {
                continue;
            }

            TreemapNode? match = null;
            if (child.Kind == NodeKind.File)
            {
                if (GlobMatches(child.Name, glob))
                {
                    match = child;
                }
            }
            else if (stats.TryGetValue(child.Id, out _))
            {
                match = BuildDir(child, glob, stats);
            }

            if (match is not null)
            {
                kept ??= new List<TreemapNode>();
                kept.Add(match);
            }
        }

        return kept is null
            ? Array.AsReadOnly(Array.Empty<TreemapNode>())
            : Array.AsReadOnly(kept.ToArray());
    }

    /// <summary>
    /// Filename glob with <c>*</c> (any run) and <c>?</c> (one char),
    /// case-insensitive, basename only. Same matcher the controller uses.
    /// </summary>
    private static bool GlobMatches(string name, string pattern)
        => FileSystemName.MatchesSimpleExpression(pattern, name, ignoreCase: true);

    private static long AddSaturating(long a, long b)
    {
        if (b > 0 && a > long.MaxValue - b)
        {
            return long.MaxValue;
        }

        return a + b;
    }

    private sealed class Frame
    {
        public Frame(TreemapNode node, bool isRoot = false)
        {
            Node = node;
            IsRoot = isRoot;

            // Fetched once: for a lazy source node the factory runs here and never
            // again for this frame, so the pass costs one level materialisation per
            // visited directory.
            Children = node.Children;
        }

        public TreemapNode Node { get; }

        public bool IsRoot { get; }

        public IReadOnlyList<TreemapNode> Children { get; }

        public int Next { get; set; }

        public bool HasMatch { get; set; }

        public long KeptLogical { get; set; }

        public long KeptPhysical { get; set; }

        public long KeptFiles { get; set; }

        /// <summary>Kept-node totals of completed kept-child subdirectories.</summary>
        public int KeptChildNodes { get; set; }
    }

    private readonly record struct DirStats(long Logical, long Physical, long Files, bool HasMatch);

    private sealed class FilteredIndex(
        TreemapSnapshot source, string glob, Dictionary<int, DirStats> stats, int keptNodes) : ISnapshotIndex
    {
        public int NodeCount => keptNodes;

        public bool TryGetNode(int id, [NotNullWhen(true)] out TreemapNode node)
        {
            if (!source.TryGetNode(id, out TreemapNode? current) || current.IsSpace)
            {
                node = null!;
                return false;
            }

            if (id == source.Root.Id)
            {
                node = BuildRoot(current, glob, stats);
                return true;
            }

            if (current.Kind == NodeKind.File)
            {
                if (!GlobMatches(current.Name, glob))
                {
                    node = null!;
                    return false;
                }

                node = current;
                return true;
            }

            if (!stats.TryGetValue(id, out _))
            {
                node = null!;
                return false;
            }

            node = BuildDir(current, glob, stats);
            return true;
        }

        public bool TryGetParent(int id, out int parentId)
        {
            if (id == source.Root.Id)
            {
                parentId = 0;
                return false;
            }

            int current = id;
            while (source.TryGetParent(current, out int parent))
            {
                if (parent == source.Root.Id)
                {
                    parentId = parent;
                    return true;
                }

                if (source.TryGetNode(parent, out TreemapNode? parentNode)
                    && !parentNode.IsSpace
                    && parentNode.Kind != NodeKind.File
                    && stats.TryGetValue(parent, out _))
                {
                    parentId = parent;
                    return true;
                }

                current = parent;
            }

            parentId = 0;
            return false;
        }
    }
}
