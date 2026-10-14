using Treemap;
using Xunit;

namespace Treemap.Core.Tests;

/// <summary>
/// Layout-weight payload: every layout cell carries the node's actual
/// <c>LayoutSize</c>, the tween and animator carry those weights to settled
/// frames, tooltips distinguish a known zero from an unknown allocation without
/// a weight flag, and manually-built cells keep the legacy fallback. Zero-weight
/// leaves correctly cull to zero area (only the root still renders); renderable
/// positive weights prove the payload round-trips. Label formatting itself is
/// covered in the Skia suite against the renderer's production helper.
/// </summary>
public class LayoutWeightPayloadTests
{
    private static readonly RectF Bounds = new(0, 0, 1000, 1000);

    private static TreemapNode SparseFile(int id, string name, long logical)
        => TreemapNode.Create(id, name, NodeKind.File, logical, 0, null, 0, null, layoutWeight: 0);

    private static TreemapNode ExplicitFile(int id, string name, long logical, long physical, long weight)
        => TreemapNode.Create(id, name, NodeKind.File, logical, physical, null, 0, null, layoutWeight: weight);

    private static int IndexOf(LayoutResult layout, int nodeId)
    {
        Assert.True(layout.TryGetIndex(nodeId, out int index), $"node {nodeId} missing from layout");
        return index;
    }

    private static int IndexOfFrame(IReadOnlyList<TweenedCell> frame, int nodeId)
    {
        for (int i = 0; i < frame.Count; i++)
        {
            if (frame[i].NodeId == nodeId)
            {
                return i;
            }
        }

        Assert.Fail($"node {nodeId} missing from frame");
        return -1;
    }

    [Fact]
    public void LayoutAssignsActualWeightToRootExpandedAndCollapsedCells()
    {
        // Explicit positive weight (renderable) + legacy file: the folder weighs
        // the sum of children's weights (300 + 500 = 800).
        TreemapNode explicitFile = ExplicitFile(2, "explicit.bin", logical: 1_000, physical: 500, weight: 300);
        TreemapNode real = TreeBuilder.File(3, "real.bin", 500);
        TreemapNode root = TreeBuilder.Folder(1, "root", explicitFile, real);

        Assert.Equal(300, explicitFile.LayoutSize);
        Assert.Equal(800, root.LayoutSize);

        LayoutResult layout = SquarifyLayout.Compute(root, Bounds);

        Assert.Equal((long?)800, layout.LayoutWeights[IndexOf(layout, 1)]);
        Assert.Equal((long?)300, layout.LayoutWeights[IndexOf(layout, 2)]);
        Assert.Equal((long?)500, layout.LayoutWeights[IndexOf(layout, 3)]);

        // Parallel arrays round-trip through GetCell/AsSpan.
        LayoutCell explicitCell = layout.GetCell(IndexOf(layout, 2));
        Assert.Equal((long?)300, explicitCell.LayoutWeight);
        Assert.Equal(1_000, explicitCell.LogicalSize);
        Assert.Equal(500, explicitCell.PhysicalSize);

        bool sawExplicit = false;
        foreach (LayoutCell cell in layout.AsSpan())
        {
            if (cell.NodeId == 2)
            {
                sawExplicit = true;
                Assert.Equal((long?)300, cell.LayoutWeight);
            }
        }

        Assert.True(sawExplicit);
    }

    [Fact]
    public void KnownZeroSparseFolderRootStillRendersWithZeroWeight()
    {
        TreemapNode sparse = SparseFile(2, "sparse.bin", 1_000_000);
        TreemapNode root = TreeBuilder.Folder(1, "root", sparse);

        Assert.Equal(0, root.LayoutSize);
        Assert.Equal(1_000_000, root.LogicalSize);

        LayoutResult layout = SquarifyLayout.Compute(root, Bounds);

        // The root cell is always emitted, even when its whole subtree weighs zero.
        int rootIndex = IndexOf(layout, 1);
        Assert.Equal((long?)0, layout.LayoutWeights[rootIndex]);
        Assert.Equal(1_000_000, layout.LogicalSizes[rootIndex]);

        // A zero-area leaf correctly culls: it carries no rectangle to draw.
        Assert.False(layout.TryGetIndex(2, out _), "zero-weight leaf must cull to zero area");

        // Legacy fallback would resurrect the apparent size; the carried weight does not.
        Assert.Equal(1_000_000, SizeFormat.DisplaySize(layout.LogicalSizes[rootIndex], layout.PhysicalSizes[rootIndex]));
        Assert.Equal((long?)0, layout.LayoutWeights[rootIndex]);
    }

    [Fact]
    public void MixedExplicitLegacySubtreeWeighsChildrenWeights()
    {
        TreemapNode sparse = SparseFile(2, "sparse.bin", 1_000);
        TreemapNode unknown = TreemapNode.Create(3, "mystery.bin", NodeKind.File, 500, 0);
        TreemapNode legacy = TreeBuilder.File(4, "plain.bin", 200);
        TreemapNode weighted = ExplicitFile(5, "weighted.bin", logical: 900, physical: 100, weight: 700);
        TreemapNode root = TreeBuilder.Folder(1, "root", sparse, unknown, legacy, weighted);

        // sparse 0 + unknown legacy 500 + legacy 200 + explicit 700 = 1400.
        Assert.Equal(1400, root.LayoutSize);

        LayoutResult layout = SquarifyLayout.Compute(root, Bounds);

        Assert.False(layout.TryGetIndex(2, out _), "zero-weight sparse leaf culls");
        Assert.Equal((long?)500, layout.LayoutWeights[IndexOf(layout, 3)]);
        Assert.Equal((long?)200, layout.LayoutWeights[IndexOf(layout, 4)]);
        Assert.Equal((long?)700, layout.LayoutWeights[IndexOf(layout, 5)]);
        Assert.Equal((long?)1400, layout.LayoutWeights[IndexOf(layout, 1)]);
    }

    [Fact]
    public void TweenCarriesTargetWeightForRetainedAndEnteringAndSourceForLeaving()
    {
        // All weights positive so every endpoint cell is renderable: retained node 2
        // moves from legacy 100 to an explicit 300; node 4 enters with 700; node 3 leaves.
        TreemapNode from = TreeBuilder.Folder(1, "root",
            TreeBuilder.File(2, "a.bin", 100),
            TreeBuilder.File(3, "leaving.bin", 300));
        TreemapNode retainedTarget = ExplicitFile(2, "a.bin", logical: 1_000, physical: 500, weight: 300);
        TreemapNode entering = ExplicitFile(4, "entering.bin", logical: 2_000, physical: 100, weight: 700);
        TreemapNode to = TreeBuilder.Folder(1, "root",
            retainedTarget,
            TreeBuilder.File(5, "other.bin", 400),
            entering);

        LayoutResult fromLayout = SquarifyLayout.Compute(from, Bounds);
        LayoutResult toLayout = SquarifyLayout.Compute(to, Bounds);
        LayoutTween tween = new(fromLayout, toLayout);

        List<TweenedCell> mid = [];
        tween.Evaluate(0.5f, mid);

        // Retained: target weight wins (300, not the old 100).
        TweenedCell retained = mid[IndexOfFrame(mid, 2)];
        Assert.Equal((long?)300, retained.LayoutWeight);
        Assert.Equal(1_000, retained.LogicalSize);

        // Entering: target weight.
        TweenedCell born = mid[IndexOfFrame(mid, 4)];
        Assert.True(born.IsEntering);
        Assert.Equal((long?)700, born.LayoutWeight);

        // Leaving: source weight is kept where it was.
        TweenedCell gone = mid[IndexOfFrame(mid, 3)];
        Assert.False(gone.IsEntering);
        Assert.True(fromLayout.TryGetIndex(3, out int fromIdx));
        Assert.Equal(fromLayout.LayoutWeights[fromIdx], gone.LayoutWeight);

        // Settled frame equals the target weights.
        List<TweenedCell> settled = [];
        tween.Evaluate(1f, settled);
        Assert.Equal((long?)300, settled[IndexOfFrame(settled, 2)].LayoutWeight);
        Assert.Equal((long?)700, settled[IndexOfFrame(settled, 4)].LayoutWeight);
    }

    [Fact]
    public void AnimatorSnapCarriesWeightsToTheSettledFrame()
    {
        TreemapNode weighted = ExplicitFile(2, "weighted.bin", logical: 1_000, physical: 500, weight: 300);
        TreemapNode real = TreeBuilder.File(3, "real.bin", 500);
        TreemapNode root = TreeBuilder.Folder(1, "root", weighted, real);
        LayoutResult layout = SquarifyLayout.Compute(root, Bounds);

        TreemapAnimator animator = new();
        animator.Snap(layout);

        Assert.Equal(layout.Count, animator.CurrentFrame.Count);
        for (int i = 0; i < layout.Count; i++)
        {
            Assert.Equal(layout.LayoutWeights[i], animator.CurrentFrame[i].LayoutWeight);
        }
    }

    [Fact]
    public void TooltipDistinguishesKnownZeroFromUnknownAllocation()
    {
        TreemapNode sparse = SparseFile(2, "sparse.bin", 1_000_000);
        TreemapNode unknown = TreemapNode.Create(3, "mystery.bin", NodeKind.File, 1_000_000, 0);
        TreemapNode root = TreeBuilder.Folder(1, "root", sparse, unknown);
        SnapshotPublisher publisher = new(root);
        publisher.Publish(root);
        TreemapController controller = new(publisher);
        controller.SetViewport(new RectF(0, 0, 800, 600));
        controller.Relayout(animate: false);

        string sparseText = controller.GetTooltipText(2);
        Assert.Contains("sparse.bin", sparseText, StringComparison.Ordinal);
        Assert.Contains("logical", sparseText, StringComparison.Ordinal);
        Assert.Contains("allocated", sparseText, StringComparison.Ordinal);
        Assert.Contains(SizeFormat.FormatBytes(0), sparseText, StringComparison.Ordinal);

        string unknownText = controller.GetTooltipText(3);
        Assert.Contains("mystery.bin", unknownText, StringComparison.Ordinal);
        Assert.DoesNotContain("allocated", unknownText, StringComparison.Ordinal);

        // Same distinction through the production formatter without a controller.
        string viaHelper = TreemapController.FormatTooltipText("/sparse.bin", sparse);
        Assert.Contains("logical", viaHelper, StringComparison.Ordinal);
        Assert.Contains("allocated", viaHelper, StringComparison.Ordinal);
        string viaHelperUnknown = TreemapController.FormatTooltipText("/mystery.bin", unknown);
        Assert.DoesNotContain("allocated", viaHelperUnknown, StringComparison.Ordinal);
    }

    [Fact]
    public void ManuallyCreatedCellsFallBackToLegacyDisplaySize()
    {
        LayoutCell manual = new()
        {
            NodeId = 9,
            Bounds = new RectF(0, 0, 10, 10),
            Depth = 0,
            Kind = NodeKind.File,
            ColorGroup = 0,
            AreaFraction = 1f,
            HasChildren = false,
            ParentIndex = -1,
            LogicalSize = 1_000,
            PhysicalSize = 0,
        };
        Assert.Null(manual.LayoutWeight);
        Assert.Equal(1_000, SizeFormat.DisplaySize(manual.LogicalSize, manual.PhysicalSize));

        TweenedCell manualFrame = new()
        {
            NodeId = 9,
            Bounds = new RectF(0, 0, 10, 10),
            Alpha = 1f,
            Depth = 0,
            Kind = NodeKind.File,
            ColorGroup = 0,
            AreaFraction = 1f,
            HasChildren = false,
            IsEntering = false,
            ParentIndex = -1,
            LogicalSize = 1_000,
            PhysicalSize = 0,
        };
        Assert.Null(manualFrame.LayoutWeight);
        Assert.Equal(1_000, SizeFormat.DisplaySize(manualFrame.LogicalSize, manualFrame.PhysicalSize));

        Assert.Equal(0, LayoutResult.Empty.Count);
        Assert.Empty(LayoutResult.Empty.LayoutWeights);
    }

    [Fact]
    public void ControllerRelayoutKeepsWeightsOnSuccessiveExpansions()
    {
        TreemapNode weighted = ExplicitFile(4, "weighted.bin", logical: 5_000, physical: 1_000, weight: 2_000);
        TreemapNode inner = TreeBuilder.Folder(3, "inner", weighted, TreeBuilder.File(5, "b.bin", 500));
        TreemapNode root = TreeBuilder.Folder(1, "root",
            TreeBuilder.Folder(2, "docs", inner, TreeBuilder.File(6, "c.bin", 500)));
        SnapshotPublisher publisher = new(root);
        publisher.Publish(root);
        TreemapController controller = new(publisher, new LayoutOptions { MaxDepth = 1, MinCellSize = 0f });
        controller.SetViewport(new RectF(0, 0, 800, 600));
        controller.Relayout(animate: false);

        foreach (int target in new[] { 2, 3 })
        {
            controller.ExpandNodeTemporarily(target);
            controller.Relayout(animate: false);
            int visibleWeightedId = target == 2 ? 3 : 4;
            long expectedWeight = target == 2 ? 2_500 : 2_000;
            bool sawWeighted = false;
            bool sawWeightedFile = false;
            foreach (TweenedCell cell in controller.CurrentFrame)
            {
                sawWeightedFile |= cell.NodeId == 4;
                if (cell.NodeId == visibleWeightedId)
                {
                    sawWeighted = true;
                    Assert.Equal((long?)expectedWeight, cell.LayoutWeight);
                }
            }

            Assert.True(sawWeighted, $"visible node {visibleWeightedId} must retain its weight when expanding {target}");
            Assert.Equal(target == 3, sawWeightedFile);
        }
    }
}
