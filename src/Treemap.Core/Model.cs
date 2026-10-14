namespace Treemap;

/// <summary>
/// Node categories. Free space, unknown space and missing data are modelled as
/// first-class tree members so the renderer can draw them as treemap blocks.
/// </summary>
public enum NodeKind
{
    Drive,
    Folder,
    File,

    /// <summary>Unallocated space on the volume, rendered as a block.</summary>
    FreeSpace,

    /// <summary>Used volume space not represented by scanned files, including metadata and allocation differences.</summary>
    UnknownSpace,

    /// <summary>Space that is neither free nor accounted for (deallocated clusters).</summary>
    MissingData,
}

/// <summary>
/// An immutable node in a treemap tree. Instances are never mutated after
/// construction, which is what makes a published snapshot safe to consume from
/// the render thread without copying or locking.
/// </summary>
public sealed class TreemapNode
{
    private static readonly IReadOnlyList<TreemapNode> NoChildren = Array.AsReadOnly(Array.Empty<TreemapNode>());

    public int Id { get; }

    public string Name { get; }

    public NodeKind Kind { get; }

    /// <summary>Apparent size in bytes.</summary>
    public long LogicalSize { get; }

    /// <summary>Allocated size in bytes. May exceed <see cref="LogicalSize"/> for sparse files.</summary>
    public long PhysicalSize { get; }

    /// <summary>
    /// The size the treemap lays out and the scan accounts: the stored layout weight.
    /// Leaves default to the legacy rule (allocated when positive, otherwise apparent);
    /// a subtree containing an explicit known allocation (including a known zero for a
    /// fully sparse file) weighs the sum of its children's weights instead, so a mixed
    /// known/unknown subtree weighs the same through every aggregation point.
    /// </summary>
    public long LayoutSize { get; }

    /// <summary>
    /// True when this node carries an explicit known allocation itself (a file created
    /// with <c>layoutWeight</c>, including a known zero) or contains one anywhere in
    /// its subtree (a folder whose weight is the sum of children's weights rather
    /// than the legacy allocated-or-apparent rule). Parents with no explicit weight
    /// anywhere below keep the exact legacy behaviour, so a Windows tree that never
    /// heard of weights renders byte-for-byte as before.
    /// </summary>
    public bool HasExplicitLayoutWeight { get; }

    public DateTimeOffset? LastWriteTime { get; }

    /// <summary>Index into the colour table. Grouped by file type by convention.</summary>
    public int ColorGroup { get; }

    public IReadOnlyList<TreemapNode> Children { get; }

    /// <summary>True when this node's children are split as free space rather than folders/files.</summary>
    public bool IsSpace => Kind is NodeKind.FreeSpace or NodeKind.UnknownSpace or NodeKind.MissingData;

    private TreemapNode(
        int id,
        string name,
        NodeKind kind,
        long logicalSize,
        long physicalSize,
        DateTimeOffset? lastWriteTime,
        int colorGroup,
        IReadOnlyList<TreemapNode> children,
        long layoutSize,
        bool hasExplicitLayoutWeight)
    {
        Id = id;
        Name = name;
        Kind = kind;
        LogicalSize = logicalSize;
        PhysicalSize = physicalSize;
        LastWriteTime = lastWriteTime;
        ColorGroup = colorGroup;
        Children = children;
        LayoutSize = layoutSize;
        HasExplicitLayoutWeight = hasExplicitLayoutWeight;
    }

    /// <summary>
    /// Creates a node. When <paramref name="logicalSize"/> / <paramref name="physicalSize"/>
    /// are omitted for a node with children, they are computed by summing descendants,
    /// so a partially-built tree can never silently render as zero-area.
    /// </summary>
    /// <remarks>
    /// The caller's child collection is copied. Nodes are treated as immutable the
    /// moment they are built, and a published snapshot is walked from the render thread
    /// without any lock — sharing a mutable backing list or array would reintroduce the
    /// exact race the snapshot design exists to remove.
    /// </remarks>
    public static TreemapNode Create(
        int id,
        string name,
        NodeKind kind = NodeKind.File,
        long logicalSize = 0,
        long physicalSize = 0,
        DateTimeOffset? lastWriteTime = null,
        int colorGroup = 0,
        IReadOnlyList<TreemapNode>? children = null,
        long? layoutWeight = null)
    {
        IReadOnlyList<TreemapNode> kids = Freeze(children);

        if (kids.Count > 0 && logicalSize == 0 && physicalSize == 0)
        {
            long childLogical = 0;
            long childPhysical = 0;
            foreach (TreemapNode child in kids)
            {
                // Logical bytes and allocated bytes are separate totals.
                childLogical += child.LogicalSize;
                childPhysical += child.PhysicalSize;
            }

            logicalSize = childLogical;
            physicalSize = childPhysical;
        }

        // The layout weight is a third total with its own rule: an explicit value
        // records a known allocation (including a known zero for fully sparse files,
        // which must not fall back to the apparent size). A parent weighs the sum of
        // its children's weights only when an explicit weight exists in its subtree
        // or was supplied for it; otherwise it keeps the exact legacy
        // allocated-or-apparent rule over its own logical/physical totals, so a tree
        // that never heard of weights renders byte-for-byte as before. Mixed
        // known/unknown subtrees sum through every aggregation point (collector,
        // tree builder, filter projection) without each caller threading policy.
        long weight;
        bool hasExplicit;
        if (layoutWeight.HasValue)
        {
            weight = Math.Max(0, layoutWeight.Value);
            hasExplicit = true;
        }
        else if (kids.Count > 0 && HasExplicitDescendant(kids))
        {
            weight = SumLayoutWeights(kids);
            hasExplicit = true;
        }
        else if (kids.Count > 0)
        {
            // Legacy parent: no explicit weight anywhere below, so the parent weighs
            // what its own logical/physical totals say, exactly as before weights
            // existed. The totals were summed from children above when omitted.
            weight = SizeFormat.DisplaySize(logicalSize, physicalSize);
            hasExplicit = false;
        }
        else
        {
            weight = SizeFormat.DisplaySize(logicalSize, physicalSize);
            hasExplicit = false;
        }

        return new TreemapNode(id, name, kind, logicalSize, physicalSize, lastWriteTime, colorGroup, kids, weight, hasExplicit);
    }

    /// <summary>
    /// Copies <paramref name="children"/> into a read-only wrapper so neither the
    /// caller's collection nor the copy's backing array is reachable from the node.
    /// </summary>
    private static IReadOnlyList<TreemapNode> Freeze(IReadOnlyList<TreemapNode>? children)
    {
        if (children is null || children.Count == 0)
        {
            return NoChildren;
        }

        TreemapNode[] copy = new TreemapNode[children.Count];
        for (int i = 0; i < copy.Length; i++)
        {
            copy[i] = children[i];
        }

        return Array.AsReadOnly(copy);
    }

    /// <summary>Sums children's layout weights without wrapping.</summary>
    private static long SumLayoutWeights(IReadOnlyList<TreemapNode> kids)
    {
        long total = 0;
        foreach (TreemapNode child in kids)
        {
            long w = child.LayoutSize;
            if (w > 0)
            {
                total = total > long.MaxValue - w ? long.MaxValue : total + w;
            }
        }

        return total;
    }

    /// <summary>True when any child carries an explicit weight in its subtree.</summary>
    private static bool HasExplicitDescendant(IReadOnlyList<TreemapNode> kids)
    {
        foreach (TreemapNode child in kids)
        {
            if (child.HasExplicitLayoutWeight)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Returns a copy of <paramref name="node"/> with sizes summed from descendants.
    /// Optional overrides replace the computed values (used for free/unknown space,
    /// which is reported by the volume rather than by any child).
    /// </summary>
    /// <remarks>
    /// Each node is aggregated exactly once and an unchanged subtree is returned as the
    /// same instance, so cost is linear in tree size and callers holding an older node
    /// reference still see reference equality when nothing moved.
    /// </remarks>
    public static TreemapNode WithAggregatedSizes(
        TreemapNode node,
        long? logicalSizeOverride = null,
        long? physicalSizeOverride = null,
        long? layoutWeightOverride = null)
    {
        int childCount = node.Children.Count;

        // Non-null only when at least one child instance was replaced. Wrapped, never a
        // bare array: the rebuilt list is handed to a node and must stay unmodifiable.
        IReadOnlyList<TreemapNode>? rebuiltChildren = null;
        long childLogical = 0;
        long childPhysical = 0;

        if (childCount > 0)
        {
            TreemapNode[] rebuilt = new TreemapNode[childCount];
            bool anyChildChanged = false;

            for (int i = 0; i < childCount; i++)
            {
                TreemapNode child = node.Children[i];
                TreemapNode aggregated = WithAggregatedSizes(child);

                rebuilt[i] = aggregated;
                childLogical += aggregated.LogicalSize;
                childPhysical += aggregated.PhysicalSize;
                anyChildChanged |= !ReferenceEquals(child, aggregated);
            }

            if (anyChildChanged)
            {
                rebuiltChildren = Array.AsReadOnly(rebuilt);
            }
        }

        long logical = logicalSizeOverride ?? (childCount > 0 ? childLogical : node.LogicalSize);
        long physical = physicalSizeOverride ?? (childCount > 0 ? childPhysical : node.PhysicalSize);

        // The weight follows the same basis as Create: an explicit override wins;
        // explicit logical/physical overrides (free/unknown space) weigh like a legacy
        // leaf with those sizes; otherwise a parent re-sums its rebuilt children only
        // when an explicit weight exists somewhere below, and keeps the legacy
        // allocated-or-apparent rule over its own totals when it does not. A leaf
        // keeps the weight it already carries (which preserves a known-zero
        // allocation that DisplaySize would misread as apparent). A stale explicit
        // weight on the parent itself is recomputed from its children: folders never
        // carry their own explicit weight in production, so the children's basis wins.
        long weight;
        bool hasExplicit;
        if (layoutWeightOverride.HasValue)
        {
            weight = Math.Max(0, layoutWeightOverride.Value);
            hasExplicit = true;
        }
        else if (logicalSizeOverride.HasValue || physicalSizeOverride.HasValue)
        {
            weight = SizeFormat.DisplaySize(logical, physical);
            hasExplicit = false;
        }
        else if (childCount > 0)
        {
            IReadOnlyList<TreemapNode> effective = rebuiltChildren ?? node.Children;
            if (HasExplicitDescendant(effective))
            {
                weight = SumLayoutWeights(effective);
                hasExplicit = true;
            }
            else
            {
                weight = SizeFormat.DisplaySize(logical, physical);
                hasExplicit = false;
            }
        }
        else
        {
            weight = node.LayoutSize;
            hasExplicit = node.HasExplicitLayoutWeight;
        }

        if (rebuiltChildren is null && logical == node.LogicalSize && physical == node.PhysicalSize && weight == node.LayoutSize && hasExplicit == node.HasExplicitLayoutWeight)
        {
            return node;
        }

        return new TreemapNode(
            node.Id, node.Name, node.Kind, logical, physical,
            node.LastWriteTime, node.ColorGroup, rebuiltChildren ?? node.Children, weight, hasExplicit);
    }

    public override string ToString() => $"{Kind} '{Name}' ({LayoutSize} bytes)";
}
