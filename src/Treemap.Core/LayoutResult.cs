namespace Treemap;

/// <summary>Tuning knobs for the layout pass.</summary>
public sealed class LayoutOptions
{
    /// <summary>
    /// Cells smaller than this on both axes are dropped along with their subtree.
    /// Descendants are strictly smaller than their parent, so culling is sound.
    /// </summary>
    public float MinCellSize { get; init; } = 1.0f;

    /// <summary>
    /// Hard recursion guard. Prevents stack exhaustion on pathological trees;
    /// also bounds work when a scan is still populating the model.
    /// The layout hard-caps effective depth at 64 for every branch (see
    /// scratch-buffer bound), so larger values saturate rather than recursing deeper.
    /// </summary>
    public int MaxDepth { get; init; } = 48;

    /// <summary>
    /// Inset applied to each node's rect before laying out its children, in pixels.
    /// Creates the visible gap between a folder block and its contents.
    /// </summary>
    public float InnerPadding { get; init; }

    /// <summary>
    /// Reserves a header strip above each folder's children. Off by default so library
    /// callers keep the historic header-free tiling; the desktop host enables it.
    /// </summary>
    public bool ShowHeaders { get; init; }

    /// <summary>
    /// Height of the folder header strip, in content units. <see cref="TreemapController"/>
    /// raises it when the window is too short for a label to fit.
    /// </summary>
    public float HeaderHeight { get; init; } = 22f;

    /// <summary>Hides the free-space block from layout when false. The snapshot is untouched.</summary>
    public bool ShowFreeSpace { get; init; } = true;

    /// <summary>Hides the unaccounted-space block from layout when false. The snapshot is untouched.</summary>
    public bool ShowUnknownSpace { get; init; } = true;

    /// <summary>
    /// Node id that shows extra descendant levels in its own branch only.
    /// -1 disables the override; the normal <see cref="MaxDepth"/> applies everywhere.
    /// </summary>
    public int TemporaryExpandedNodeId { get; init; } = -1;

    /// <summary>Extra depth levels granted to the temporary branch. 0 disables.</summary>
    public int TemporaryExtraDepth { get; init; } = 0;

    /// <summary>
    /// Precomputed ancestor path from the layout root (the controller's focus) to
    /// <see cref="TemporaryExpandedNodeId"/>, inclusive on both ends.
    /// Built by the controller from snapshot parent links in O(depth); the layout
    /// never searches the tree. Null or empty disables path-aware expansion and
    /// retains the legacy shallow single-id behavior (documented fallback for
    /// direct <see cref="SquarifyLayout"/> callers that supply no path).
    /// Ignored unless <see cref="TemporaryExpandedNodeId"/> and
    /// <see cref="TemporaryExtraDepth"/> select a temporary branch.
    /// The array is treated as immutable after assignment; the layout only reads
    /// <c>path[depth]</c> for O(1) on-path checks and never retains it.
    /// </summary>
    public int[]? TemporaryExpandedAncestorIds { get; init; }

    public static LayoutOptions Default { get; } = new();

    /// <summary>Copies these options with selected overrides.</summary>
    public LayoutOptions With(
        float? minCellSize = null,
        int? maxDepth = null,
        float? innerPadding = null,
        bool? showHeaders = null,
        float? headerHeight = null,
        bool? showFreeSpace = null,
        bool? showUnknownSpace = null,
        int? temporaryExpandedNodeId = null,
        int? temporaryExtraDepth = null,
        int[]? temporaryExpandedAncestorIds = null)
        => new()
        {
            MinCellSize = minCellSize ?? MinCellSize,
            MaxDepth = maxDepth ?? MaxDepth,
            InnerPadding = innerPadding ?? InnerPadding,
            ShowHeaders = showHeaders ?? ShowHeaders,
            HeaderHeight = headerHeight ?? HeaderHeight,
            ShowFreeSpace = showFreeSpace ?? ShowFreeSpace,
            ShowUnknownSpace = showUnknownSpace ?? ShowUnknownSpace,
            TemporaryExpandedNodeId = temporaryExpandedNodeId ?? TemporaryExpandedNodeId,
            TemporaryExtraDepth = temporaryExtraDepth ?? TemporaryExtraDepth,
            TemporaryExpandedAncestorIds = temporaryExpandedAncestorIds ?? TemporaryExpandedAncestorIds,
        };

    /// <summary>
    /// "More detail" preset: smaller minimum cell, so more
    /// of the tree survives culling.
    /// </summary>
    public static LayoutOptions HighDetail { get; } = new() { MinCellSize = 0.75f, MaxDepth = 64 };

    /// <summary>"Less detail" preset.</summary>
    public static LayoutOptions LowDetail { get; } = new() { MinCellSize = 4.0f, MaxDepth = 32 };
}

/// <summary>One laid-out node, in draw order.</summary>
public readonly struct LayoutCell
{
    public required int NodeId { get; init; }

    public required RectF Bounds { get; init; }

    public required int Depth { get; init; }

    public required NodeKind Kind { get; init; }

    public required int ColorGroup { get; init; }

    /// <summary>Fraction of the root rect's area, useful for level-of-detail decisions.</summary>
    public required float AreaFraction { get; init; }

    public required bool HasChildren { get; init; }

    /// <summary>
    /// Index of this cell's parent, or -1 for the root. Lets the renderer walk up
    /// to the root for the ancestor highlight path without re-deriving the tree.
    /// </summary>
    public required int ParentIndex { get; init; }

    /// <summary>
    /// Header strip reserved above this cell's children. Empty for leaves and when
    /// headers are disabled, in which case labels are drawn centred in the cell.
    /// </summary>
    public RectF HeaderBounds { get; init; }

    /// <summary>Apparent size in bytes, carried for labels and tooltips.</summary>
    public long LogicalSize { get; init; }

    /// <summary>Allocated size in bytes, carried for labels and tooltips.</summary>
    public long PhysicalSize { get; init; }

    /// <summary>
    /// Actual layout weight in bytes (the node's <c>LayoutSize</c> at layout time).
    /// Null means legacy: fall back to <c>SizeFormat.DisplaySize(Logical, Physical)</c>.
    /// Null exists only for manually-constructed cells in older tests/callers;
    /// <see cref="SquarifyLayout"/> always assigns the live weight, including an
    /// explicit zero for a known-empty sparse subtree (which must not fall back to
    /// the apparent size). Never negative; never faked as 1.
    /// </summary>
    public long? LayoutWeight { get; init; }
}

/// <summary>
/// Flat, cache-friendly layout result. Parallel arrays avoid per-cell object
/// overhead, which matters when a full-disk scan yields hundreds of thousands
/// of nodes and the renderer walks them every frame.
/// </summary>
public sealed class LayoutResult
{
    private readonly Dictionary<int, int> _index;

    private LayoutResult(
        int[] nodeIds,
        RectF[] bounds,
        int[] depths,
        NodeKind[] kinds,
        int[] colorGroups,
        float[] areaFractions,
        bool[] hasChildren,
        int[] parentIndices,
        RectF[] headerBounds,
        long[] logicalSizes,
        long[] physicalSizes,
        long?[] layoutWeights,
        Dictionary<int, int> index,
        int rootCell)
    {
        NodeIds = nodeIds;
        Bounds = bounds;
        Depths = depths;
        Kinds = kinds;
        ColorGroups = colorGroups;
        AreaFractions = areaFractions;
        HasChildren = hasChildren;
        ParentIndices = parentIndices;
        HeaderBounds = headerBounds;
        LogicalSizes = logicalSizes;
        PhysicalSizes = physicalSizes;
        LayoutWeights = layoutWeights;
        _index = index;
        RootCell = rootCell;
    }

    public int[] NodeIds { get; }

    public RectF[] Bounds { get; }

    public int[] Depths { get; }

    public NodeKind[] Kinds { get; }

    public int[] ColorGroups { get; }

    public float[] AreaFractions { get; }

    public bool[] HasChildren { get; }

    /// <summary>Parent cell index per cell, or -1 for the root.</summary>
    public int[] ParentIndices { get; }

    /// <summary>Header strip per cell, or <see cref="RectF.Empty"/> when the cell has none.</summary>
    public RectF[] HeaderBounds { get; }

    /// <summary>Apparent size per cell, for labels and tooltips.</summary>
    public long[] LogicalSizes { get; }

    /// <summary>Allocated size per cell, for labels and tooltips.</summary>
    public long[] PhysicalSizes { get; }

    /// <summary>
    /// Actual layout weight per cell, or null for legacy manually-built cells.
    /// Parallel to <see cref="LogicalSizes"/>; <see cref="SquarifyLayout"/> always
    /// fills it from the node's <c>LayoutSize</c> (explicit zero included).
    /// Renderers use the weight when present and fall back to
    /// <c>SizeFormat.DisplaySize</c> only when absent.
    /// </summary>
    public long?[] LayoutWeights { get; }

    /// <summary>Index of the root node's cell, or -1 for an empty layout.</summary>
    public int RootCell { get; }

    public int Count => NodeIds.Length;

    public bool IsEmpty => NodeIds.Length == 0;

    public static LayoutResult Empty { get; } = new(
        [], [], [], [], [], [], [], [], [], [], [], [], new Dictionary<int, int>(), -1);

    public LayoutCell GetCell(int i) => new()
    {
        NodeId = NodeIds[i],
        Bounds = Bounds[i],
        Depth = Depths[i],
        Kind = Kinds[i],
        ColorGroup = ColorGroups[i],
        AreaFraction = AreaFractions[i],
        HasChildren = HasChildren[i],
        ParentIndex = ParentIndices[i],
        HeaderBounds = HeaderBounds[i],
        LogicalSize = LogicalSizes[i],
        PhysicalSize = PhysicalSizes[i],
        LayoutWeight = LayoutWeights[i],
    };

    public bool TryGetIndex(int nodeId, out int index) => _index.TryGetValue(nodeId, out index);

    /// <summary>Enumerates cells in draw order without allocating.</summary>
    public ReadOnlySpan<LayoutCell> AsSpan()
    {
        LayoutCell[] cells = new LayoutCell[Count];
        for (int i = 0; i < Count; i++)
        {
            cells[i] = GetCell(i);
        }

        return cells;
    }

    internal static LayoutResult Build(
        List<LayoutCell> cells, int rootCell)
    {
        int n = cells.Count;
        int[] nodeIds = new int[n];
        RectF[] bounds = new RectF[n];
        int[] depths = new int[n];
        NodeKind[] kinds = new NodeKind[n];
        int[] colorGroups = new int[n];
        float[] areaFractions = new float[n];
        bool[] hasChildren = new bool[n];
        int[] parentIndices = new int[n];
        RectF[] headerBounds = new RectF[n];
        long[] logicalSizes = new long[n];
        long[] physicalSizes = new long[n];
        long?[] layoutWeights = new long?[n];

        Dictionary<int, int> index = new(n);
        for (int i = 0; i < n; i++)
        {
            LayoutCell c = cells[i];
            nodeIds[i] = c.NodeId;
            bounds[i] = c.Bounds;
            depths[i] = c.Depth;
            kinds[i] = c.Kind;
            colorGroups[i] = c.ColorGroup;
            areaFractions[i] = c.AreaFraction;
            hasChildren[i] = c.HasChildren;
            parentIndices[i] = c.ParentIndex;
            headerBounds[i] = c.HeaderBounds;
            logicalSizes[i] = c.LogicalSize;
            physicalSizes[i] = c.PhysicalSize;
            layoutWeights[i] = c.LayoutWeight;
            index[c.NodeId] = i;
        }

        return new LayoutResult(
            nodeIds, bounds, depths, kinds, colorGroups, areaFractions, hasChildren,
            parentIndices, headerBounds, logicalSizes, physicalSizes, layoutWeights, index, rootCell);
    }

    /// <summary>
    /// Enumerates a cell's ancestors from nearest parent to root.
    /// Drives the "highlight the path to the root" affordance.
    /// </summary>
    public AncestorEnumerable AncestorsOf(int cellIndex)
        => new(this, cellIndex);

    public readonly struct AncestorEnumerable(LayoutResult layout, int start)
    {
        public AncestorEnumerator GetEnumerator() => new(layout, start);
    }

    public struct AncestorEnumerator(LayoutResult layout, int current)
    {
        public bool MoveNext()
        {
            if (current < 0)
            {
                return false;
            }

            current = layout.ParentIndices[current];
            return current >= 0;
        }

        public readonly int Current => current;
    }
}
