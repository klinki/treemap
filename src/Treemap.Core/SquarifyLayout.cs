namespace Treemap;

/// <summary>
/// Squarified treemap layout (Bruls, Huizing &amp; van Wijk, 2000).
///
/// <para>
/// Children are sorted by descending area and packed into rows. A row is extended
/// while doing so improves its worst aspect ratio; once the next item would make
/// it worse the row is committed and a new one begins. Most cells therefore land
/// near 1:1, which reads far better than the extreme slivers slice-and-dice
/// produces.
/// </para>
///
/// <para>Child areas are normalised so they exactly tile the parent's content rect,
/// which keeps the recursion self-correcting and makes drift impossible.</para>
///
/// <para>Pure geometry with no platform or renderer dependencies.</para>
/// </summary>
public static class SquarifyLayout
{
    /// <summary>Working item. A struct so the hot loop does not allocate per node.</summary>
    private struct Entry
    {
        public TreemapNode Node;
        public double Area;
    }

    public static LayoutResult Compute(TreemapNode root, RectF bounds, LayoutOptions? options = null)
    {
        options ??= LayoutOptions.Default;

        if (root is null || bounds.IsEmpty || options.MaxDepth <= 0)
        {
            return LayoutResult.Empty;
        }

        // Path-aware expansion: the controller supplies the focus-to-target id path
        // (inclusive) built from snapshot parent links in O(depth). Direct callers
        // with no path keep the legacy shallow single-id behavior.
        int[]? validPath = GetValidAncestorPath(options, root.Id);
        int targetDepth = validPath is null ? -1 : validPath.Length - 1;
        int globalLimit = Math.Min(64, options.MaxDepth);
        int extendedLimit = ExtendedLimitFor(options, targetDepth);
        bool tempActive = options.TemporaryExpandedNodeId >= 0 && options.TemporaryExtraDepth > 0;
        int effectiveMax = tempActive ? extendedLimit : globalLimit;
        List<LayoutCell> cells = new(capacity: 512);

        // One reusable scratch buffer per depth level. Depth is bounded by
        // the effective (temporarily extended) max, capped at 64, so this is
        // a fixed small allocation instead of per-node churn.
        Entry[][] buffers = new Entry[effectiveMax + 2][];
        for (int i = 0; i < buffers.Length; i++)
        {
            buffers[i] = Array.Empty<Entry>();
        }

        float totalArea = bounds.Area;

        int rootCell = -1;
        if (IsRenderable(bounds, options))
        {
            RectF header = RectF.Empty;
            RectF content = bounds;
            bool rootIsTarget = tempActive && root.Id == options.TemporaryExpandedNodeId;
            bool rootIsOnPath = IsOnPath(validPath, depth: 0, root.Id);
            bool rootUseExtended = tempActive && (rootIsTarget || rootIsOnPath);
            bool rootExpandedSubtree = rootIsTarget;
            if (WantsHeader(hasChildren: root.Children.Count > 0, root.Kind, options)
                && IsExpanded(root, depth: 0, bounds, options, rootUseExtended, globalLimit, extendedLimit))
            {
                float strip = options.HeaderHeight;
                RectF remainder = new(bounds.X, bounds.Y + strip, bounds.Width, bounds.Height - strip);
                if (!remainder.IsEmpty)
                {
                    header = new RectF(bounds.X, bounds.Y, bounds.Width, strip);
                    content = remainder;
                }
            }

            if (options.InnerPadding > 0f)
            {
                content = content.InsetUniform(options.InnerPadding);
            }

            rootCell = cells.Count;
            cells.Add(new LayoutCell
            {
                NodeId = root.Id,
                Bounds = bounds,
                Depth = 0,
                Kind = root.Kind,
                ColorGroup = root.ColorGroup,
                AreaFraction = 1f,
                HasChildren = root.Children.Count > 0,
                ParentIndex = -1,
                HeaderBounds = header,
                LogicalSize = root.LogicalSize,
                PhysicalSize = root.PhysicalSize,
                LayoutWeight = root.LayoutSize,
            });

            if (root.Children.Count > 0 && IsExpanded(root, depth: 0, bounds, options, rootUseExtended, globalLimit, extendedLimit) && !content.IsEmpty)
            {
                buffers[1] = Fill(buffers[1], root.Children, options, out int rootChildCount);
                Normalize(buffers[1], rootChildCount, content.Area);
                Squarify(
                    buffers[1], rootChildCount, content, depth: 1, parentIndex: rootCell,
                    options, cells, buffers, totalArea, rootExpandedSubtree,
                    validPath, globalLimit, extendedLimit);
            }
        }

        return LayoutResult.Build(cells, rootCell);
    }

    /// <summary>
    /// Builds the ancestor id path from the layout root (focus) to
    /// <paramref name="expandedNodeId"/>, inclusive, using only snapshot parent
    /// links. O(depth): one dictionary/page lookup per level, never a tree scan.
    /// Returns null when the expansion is inactive, the target is unknown, or the
    /// target is not a descendant of the focus (unusable path: the caller falls
    /// back to legacy shallow behavior). The controller calls this on the UI
    /// thread during Relayout and hands the result to <see cref="LayoutOptions"/>
    /// as <c>TemporaryExpandedAncestorIds</c>.
    /// </summary>
    public static int[]? BuildAncestorPath(TreemapSnapshot snapshot, int focusRootId, int expandedNodeId)
    {
        if (snapshot is null || expandedNodeId < 0)
        {
            return null;
        }

        if (!snapshot.TryGetNode(expandedNodeId, out _))
        {
            return null;
        }

        // Target at the focus needs no path: the controller never expands the
        // display root (it clears instead), and the layout treats a missing path
        // as legacy. Return the single-element path so direct callers can still
        // express root-target if they must; the layout validates it like any path.
        if (expandedNodeId == focusRootId)
        {
            return [focusRootId];
        }

        // Walk parents up to the focus. Iteration is bounded by NodeCount + 1 so a
        // corrupted index cannot loop forever; depth itself bounds the allocation.
        List<int> reversed = new(capacity: 16);
        int current = expandedNodeId;
        int guard = snapshot.NodeCount + 1;
        while (guard-- > 0)
        {
            reversed.Add(current);
            if (current == focusRootId)
            {
                break;
            }

            if (!snapshot.TryGetParent(current, out int parent))
            {
                return null;
            }

            current = parent;
        }

        if (reversed.Count == 0 || reversed[^1] != focusRootId)
        {
            return null;
        }

        reversed.Reverse();
        return reversed.ToArray();
    }

    /// <summary>
    /// Validates the controller-supplied ancestor path: temporary branch active,
    /// non-empty, starting at the layout root and ending at the expanded node.
    /// Returns the path when usable, else null for legacy shallow fallback.
    /// O(1): two array-end comparisons, never a tree walk.
    /// </summary>
    internal static int[]? GetValidAncestorPath(LayoutOptions options, int rootId)
    {
        if (options.TemporaryExpandedNodeId < 0 || options.TemporaryExtraDepth <= 0)
        {
            return null;
        }

        int[]? path = options.TemporaryExpandedAncestorIds;
        if (path is null || path.Length == 0)
        {
            return null;
        }

        if (path[0] != rootId)
        {
            return null;
        }

        if (path[path.Length - 1] != options.TemporaryExpandedNodeId)
        {
            return null;
        }

        return path;
    }

    /// <summary>O(1) on-path test: the only on-path node at a layout depth is the path entry there.</summary>
    private static bool IsOnPath(int[]? validPath, int depth, int nodeId)
    {
        if (validPath is null)
        {
            return false;
        }

        if ((uint)depth >= (uint)validPath.Length)
        {
            return false;
        }

        return validPath[depth] == nodeId;
    }

    /// <summary>
    /// Extended depth for the temporary branch: the normal budget extended for the
    /// target subtree, with the target's own depth folded in so a nested target
    /// already at depth 3 still shows its extra generations beneath it
    /// (max(globalDepth, targetDepth) + extra, capped at 64). A missing path
    /// (<paramref name="targetDepth"/> &lt; 0) keeps the legacy globalDepth + extra.
    /// The controller's single-click policy passes extra 1; direct callers may pass
    /// any value (including 2) through the same generic formula.
    /// </summary>
    private static int ExtendedLimitFor(LayoutOptions options, int targetDepth)
    {
        if (options.TemporaryExpandedNodeId < 0 || options.TemporaryExtraDepth <= 0)
        {
            return Math.Min(64, options.MaxDepth);
        }

        if (targetDepth < 0)
        {
            return CappedWithExtra(options.MaxDepth, options.TemporaryExtraDepth);
        }

        int basis = options.MaxDepth > targetDepth ? options.MaxDepth : targetDepth;
        return CappedWithExtra(basis, options.TemporaryExtraDepth);
    }

    /// <summary>
    /// Deepest depth the layout may reach: the normal budget, extended for the
    /// temporary branch only. Both branches are hard-capped at 64 so scratch
    /// buffers stay fixed-size; larger <see cref="LayoutOptions.MaxDepth"/> or
    /// <see cref="LayoutOptions.TemporaryExtraDepth"/> values saturate at 64
    /// rather than allocating unbounded buffers or recursing past them.
    /// Legacy overload without a layout root: path-aware depth cannot be derived,
    /// so this keeps the shallow globalDepth + extra semantics. <see cref="Compute"/>
    /// uses the root-aware overload below when a path is present.
    /// </summary>
    internal static int EffectiveMaxDepth(LayoutOptions options)
    {
        if (options.TemporaryExpandedNodeId < 0 || options.TemporaryExtraDepth <= 0)
        {
            return Math.Min(64, options.MaxDepth);
        }

        return CappedWithExtra(options.MaxDepth, options.TemporaryExtraDepth);
    }

    /// <summary>
    /// Path-aware effective max for a layout rooted at <paramref name="rootId"/>:
    /// max(globalDepth, targetDepth) + extra when a valid ancestor path is present,
    /// else the legacy overload. Still hard-capped at 64.
    /// </summary>
    internal static int EffectiveMaxDepth(LayoutOptions options, int rootId)
    {
        if (options.TemporaryExpandedNodeId < 0 || options.TemporaryExtraDepth <= 0)
        {
            return Math.Min(64, options.MaxDepth);
        }

        int[]? path = GetValidAncestorPath(options, rootId);
        if (path is null)
        {
            return CappedWithExtra(options.MaxDepth, options.TemporaryExtraDepth);
        }

        return ExtendedLimitFor(options, path.Length - 1);
    }

    /// <summary>
    /// Base depth plus extra levels, saturated at 64 without int overflow.
    /// A base already at or above 64 returns 64 directly, so huge option values
    /// (including <see cref="int.MaxValue"/>) never overflow the addition.
    /// </summary>
    private static int CappedWithExtra(int baseDepth, int extraDepth)
    {
        if (extraDepth <= 0)
        {
            return Math.Min(64, baseDepth);
        }

        if (baseDepth >= 64)
        {
            return 64;
        }

        long sum = (long)baseDepth + extraDepth;
        return sum >= 64 ? 64 : (int)sum;
    }

    /// <summary>
    /// Headers belong to folders and drives that actually have children to show
    /// beneath them. Files and space blocks never carry one.
    /// </summary>
    private static bool WantsHeader(bool hasChildren, NodeKind kind, LayoutOptions options)
        => hasChildren
            && options.ShowHeaders
            && options.HeaderHeight > 0f
            && kind is NodeKind.Folder or NodeKind.Drive;

    /// <summary>
    /// True when a node has at least one layout-visible child with positive size.
    /// Hidden-only or zero-size children leave nothing to expand into, so the
    /// node renders collapsed with no header and no recursion.
    /// </summary>
    private static bool HasExpandableChildren(TreemapNode node, LayoutOptions options)
    {
        foreach (TreemapNode child in node.Children)
        {
            if (!IsSpaceVisible(child, options))
            {
                continue;
            }

            if (child.LayoutSize > 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// True when a node at <paramref name="depth"/> in <paramref name="rect"/> will
    /// actually show children: depth budget remains, a visible child exists, and
    /// the rect leaves usable child space after any header strip and padding.
    /// The temporary branch (target subtree plus on-path ancestors) uses its
    /// extended limit; every other branch keeps the normal max.
    /// </summary>
    private static bool IsExpanded(
        TreemapNode node, int depth, in RectF rect, LayoutOptions options,
        bool useExtended, int globalLimit, int extendedLimit)
    {
        int limit = useExtended ? extendedLimit : globalLimit;
        if (node.Children.Count == 0 || depth >= limit)
        {
            return false;
        }

        if (!HasExpandableChildren(node, options))
        {
            return false;
        }

        RectF inner = rect;
        if (WantsHeader(hasChildren: true, node.Kind, options))
        {
            if (rect.Height <= options.HeaderHeight)
            {
                return false;
            }

            inner = new RectF(rect.X, rect.Y + options.HeaderHeight, rect.Width, rect.Height - options.HeaderHeight);
            if (inner.IsEmpty)
            {
                return false;
            }
        }

        if (options.InnerPadding > 0f)
        {
            inner = inner.InsetUniform(options.InnerPadding);
        }

        return !inner.IsEmpty;
    }

    /// <summary>
    /// Layout-only visibility for the synthetic space blocks. Hidden kinds are
    /// skipped before normalisation, so the remaining siblings absorb their area.
    /// The snapshot tree itself is never touched.
    /// </summary>
    internal static bool IsSpaceVisible(TreemapNode node, LayoutOptions options)
    {
        if (node.Kind == NodeKind.FreeSpace)
        {
            return options.ShowFreeSpace;
        }

        if (node.Kind is NodeKind.UnknownSpace or NodeKind.MissingData)
        {
            return options.ShowUnknownSpace;
        }

        return true;
    }

    /// <summary>Lays out a sorted, normalised run of children inside <paramref name="rect"/>.</summary>
    private static void Squarify(
        Entry[] entries,
        int count,
        RectF rect,
        int depth,
        int parentIndex,
        LayoutOptions options,
        List<LayoutCell> cells,
        Entry[][] buffers,
        float totalArea,
        bool parentInExpandedSubtree = false,
        int[]? validPath = null,
        int globalLimit = 48,
        int extendedLimit = 48)
    {
        bool tempActive = options.TemporaryExpandedNodeId >= 0 && options.TemporaryExtraDepth > 0;
        RectF remaining = rect;
        int i = 0;

        while (i < count && !remaining.IsEmpty)
        {
            double shortest = remaining.ShortestSide;
            if (shortest <= 0d)
            {
                break;
            }

            // --- grow the row while its worst aspect ratio does not degrade ---
            int rowStart = i;
            double rowSum = 0d;
            double rowMin = double.MaxValue;
            double rowMax = 0d;
            double bestWorst = double.MaxValue;

            while (i < count)
            {
                double area = entries[i].Area;
                double candSum = rowSum + area;
                double candMin = Math.Min(rowMin, area);
                double candMax = Math.Max(rowMax, area);
                double candWorst = Worst(candSum, candMin, candMax, shortest);

                if (i > rowStart && candWorst > bestWorst)
                {
                    break;
                }

                rowSum = candSum;
                rowMin = candMin;
                rowMax = candMax;
                bestWorst = candWorst;
                i++;
            }

            int rowEnd = i;
            if (rowEnd <= rowStart || rowSum <= 0d)
            {
                break;
            }

            // --- commit the row along the shorter side ---
            if (remaining.Width >= remaining.Height)
            {
                // Column on the left edge; members stack vertically.
                float columnWidth = (float)(rowSum / remaining.Height);

                float y = remaining.Y;
                for (int k = rowStart; k < rowEnd; k++)
                {
                    float height = (float)(entries[k].Area / Math.Max(columnWidth, 1e-9d));
                    height = MathF.Min(height, remaining.Bottom - y);

                    RectF cell = new(remaining.X, y, columnWidth, height);
                    // Expanded-subtree flag only: on-path ancestors do NOT propagate
                    // to off-path siblings, so unrelated branches keep the global
                    // limit. The on-path child itself is recognised inside Emit via
                    // the depth-indexed path check.
                    bool childSubtree = parentInExpandedSubtree
                        || (tempActive && entries[k].Node.Id == options.TemporaryExpandedNodeId);
                    Emit(entries[k].Node, cell, depth, parentIndex, options, cells, buffers, totalArea, childSubtree, validPath, globalLimit, extendedLimit);

                    y += height;
                    if (y >= remaining.Bottom - 1e-6f)
                    {
                        break;
                    }
                }

                remaining = new RectF(
                    remaining.X + columnWidth, remaining.Y, remaining.Width - columnWidth, remaining.Height);
            }
            else
            {
                // Row across the top edge; members stack horizontally.
                float rowHeight = (float)(rowSum / remaining.Width);

                float x = remaining.X;
                for (int k = rowStart; k < rowEnd; k++)
                {
                    float width = (float)(entries[k].Area / Math.Max(rowHeight, 1e-9d));
                    width = MathF.Min(width, remaining.Right - x);

                    RectF cell = new(x, remaining.Y, width, rowHeight);
                    bool childSubtreeRow = parentInExpandedSubtree
                        || (tempActive && entries[k].Node.Id == options.TemporaryExpandedNodeId);
                    Emit(entries[k].Node, cell, depth, parentIndex, options, cells, buffers, totalArea, childSubtreeRow, validPath, globalLimit, extendedLimit);

                    x += width;
                    if (x >= remaining.Right - 1e-6f)
                    {
                        break;
                    }
                }

                remaining = new RectF(
                    remaining.X, remaining.Y + rowHeight, remaining.Width, remaining.Height - rowHeight);
            }
        }
    }

    /// <summary>Records one cell and recurses into its children. Returns the cell's index.</summary>
    private static int Emit(
        TreemapNode node,
        RectF rect,
        int depth,
        int parentIndex,
        LayoutOptions options,
        List<LayoutCell> cells,
        Entry[][] buffers,
        float totalArea,
        bool parentInExpandedSubtree = false,
        int[]? validPath = null,
        int globalLimit = 48,
        int extendedLimit = 48)
    {
        if (!IsRenderable(rect, options))
        {
            // Descendants are strictly smaller, so the whole subtree is culled.
            return -1;
        }

        bool hasChildren = node.Children.Count > 0;
        bool tempActive = options.TemporaryExpandedNodeId >= 0 && options.TemporaryExtraDepth > 0;
        bool isTarget = tempActive && node.Id == options.TemporaryExpandedNodeId;
        bool isOnPath = IsOnPath(validPath, depth, node.Id);
        bool currentExpandedSubtree = parentInExpandedSubtree || isTarget;
        bool useExtended = tempActive && (currentExpandedSubtree || isOnPath);
        int limit = useExtended ? extendedLimit : globalLimit;

        int AddCollapsed()
        {
            int index = cells.Count;
            cells.Add(new LayoutCell
            {
                NodeId = node.Id,
                Bounds = rect,
                Depth = depth,
                Kind = node.Kind,
                ColorGroup = node.ColorGroup,
                AreaFraction = totalArea > 0f ? rect.Area / totalArea : 0f,
                HasChildren = hasChildren,
                ParentIndex = parentIndex,
                HeaderBounds = RectF.Empty,
                LogicalSize = node.LogicalSize,
                PhysicalSize = node.PhysicalSize,
                LayoutWeight = node.LayoutSize,
            });
            return index;
        }

        // Collapsed when the depth budget is spent or there is nothing visible to
        // expand into: no header, no recursion, centred label.
        // The target subtree and on-path ancestors use the extended limit; other
        // branches keep the global max.
        if (!hasChildren || depth >= limit || !HasExpandableChildren(node, options))
        {
            return AddCollapsed();
        }

        // A folder header is a strip across the top of the cell; children tile
        // the remainder, so the strip never overlaps them. A cell too short to
        // leave usable child space collapses: no header, no recursion.
        RectF header = RectF.Empty;
        RectF inner = rect;
        bool wantsHeader = WantsHeader(hasChildren: true, node.Kind, options);
        if (wantsHeader)
        {
            if (rect.Height > options.HeaderHeight)
            {
                RectF remainder = new(rect.X, rect.Y + options.HeaderHeight, rect.Width, rect.Height - options.HeaderHeight);
                if (!remainder.IsEmpty)
                {
                    header = new RectF(rect.X, rect.Y, rect.Width, options.HeaderHeight);
                    inner = remainder;
                }
            }

            if (header.IsEmpty)
            {
                return AddCollapsed();
            }
        }

        if (options.InnerPadding > 0f)
        {
            inner = inner.InsetUniform(options.InnerPadding);
        }

        if (inner.IsEmpty)
        {
            return AddCollapsed();
        }

        int selfIndex = cells.Count;
        cells.Add(new LayoutCell
        {
            NodeId = node.Id,
            Bounds = rect,
            Depth = depth,
            Kind = node.Kind,
            ColorGroup = node.ColorGroup,
            AreaFraction = totalArea > 0f ? rect.Area / totalArea : 0f,
            HasChildren = hasChildren,
            ParentIndex = parentIndex,
            HeaderBounds = header,
            LogicalSize = node.LogicalSize,
            PhysicalSize = node.PhysicalSize,
            LayoutWeight = node.LayoutSize,
        });

        int nextDepth = depth + 1;
        if (nextDepth >= buffers.Length)
        {
            return selfIndex;
        }

        Entry[] buffer = buffers[nextDepth];
        buffer = Fill(buffer, node.Children, options, out int childCount);
        buffers[nextDepth] = buffer;
        Normalize(buffer, childCount, inner.Area);

        Squarify(
            buffer, childCount, inner, nextDepth, selfIndex, options, cells, buffers, totalArea, currentExpandedSubtree, validPath, globalLimit, extendedLimit);

        return selfIndex;
    }

    /// <summary>
    /// Loads visible children into the scratch buffer for a depth level, growing it if
    /// needed. Returns the (possibly new) buffer — the caller must store it back
    /// into <c>buffers[depth]</c>, since Array.Resize copies on growth.
    /// </summary>
    private static Entry[] Fill(
        Entry[] buffer, IReadOnlyList<TreemapNode> children, LayoutOptions options, out int count)
    {
        if (buffer.Length < children.Count)
        {
            int capacity = Math.Max(children.Count, buffer.Length * 2);
            Array.Resize(ref buffer, capacity);
        }

        count = 0;
        for (int i = 0; i < children.Count; i++)
        {
            TreemapNode child = children[i];
            if (!IsSpaceVisible(child, options))
            {
                continue;
            }

            long size = child.LayoutSize;
            buffer[count] = new Entry { Node = child, Area = size > 0 ? size : 0d };
            count++;
        }

        return buffer;
    }

    /// <summary>Scales logical sizes to pixel areas filling <paramref name="rectArea"/>.</summary>
    private static void Normalize(Entry[] buffer, int count, float rectArea)
    {
        double sum = 0d;
        for (int i = 0; i < count; i++)
        {
            sum += buffer[i].Area;
        }

        if (sum <= 0d || rectArea <= 0f)
        {
            return;
        }

        double scale = rectArea / sum;
        for (int i = 0; i < count; i++)
        {
            buffer[i].Area *= scale;
        }

        Array.Sort(buffer, 0, count, AreaComparer.Instance);
    }

    private static bool IsRenderable(in RectF rect, LayoutOptions options)
        => rect.Width >= options.MinCellSize || rect.Height >= options.MinCellSize;

    /// <summary>
    /// Worst (most elongated) aspect ratio achievable within a row.
    ///
    /// <para>
    /// For a row of total area <c>S</c> laid across a side of length <c>w</c>, the
    /// extreme stretch is set by the smallest and largest members. Minimising this
    /// over row composition is what keeps cells near square.
    /// </para>
    /// </summary>
    private static double Worst(double sum, double min, double max, double w)
    {
        if (sum <= 0d || min <= 0d || w <= 0d)
        {
            return double.MaxValue;
        }

        double sumSquared = sum * sum;
        double wSquared = w * w;

        double wide = (wSquared * max) / sumSquared;
        double tall = sumSquared / (wSquared * min);

        return Math.Max(wide, tall);
    }

    private sealed class AreaComparer : IComparer<Entry>
    {
        public static AreaComparer Instance { get; } = new();

        public int Compare(Entry x, Entry y) => y.Area.CompareTo(x.Area);
    }
}
