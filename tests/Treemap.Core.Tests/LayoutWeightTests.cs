using Treemap;
using Xunit;

namespace Treemap.Core.Tests;

/// <summary>
/// The layout-weight contract: a known allocation (including a known zero for a fully
/// sparse file) weighs what the disk holds without losing the apparent size, while
/// every caller that never heard of weights keeps the legacy allocated-or-apparent rule.
/// </summary>
public class LayoutWeightTests
{
    [Fact]
    public void KnownZeroSparseFileWeighsZeroButKeepsItsApparentSize()
    {
        TreemapNode sparse = TreemapNode.Create(
            2, "sparse.bin", NodeKind.File, logicalSize: 1_000_000_000, physicalSize: 0, layoutWeight: 0);

        Assert.Equal(0, sparse.LayoutSize);
        Assert.Equal(1_000_000_000, sparse.LogicalSize);
        Assert.Equal(0, sparse.PhysicalSize);
    }

    [Fact]
    public void UnknownAllocationStillFallsBackToApparentSize()
    {
        TreemapNode unknown = TreemapNode.Create(
            2, "mystery.bin", NodeKind.File, logicalSize: 1_000_000_000, physicalSize: 0);

        Assert.Equal(1_000_000_000, unknown.LayoutSize);
    }

    [Fact]
    public void KnownPositiveAllocationWeighsTheAllocation()
    {
        TreemapNode rounded = TreemapNode.Create(
            2, "rounded.bin", NodeKind.File, logicalSize: 5, physicalSize: 4096, layoutWeight: 4096);

        Assert.Equal(4096, rounded.LayoutSize);
    }

    [Fact]
    public void FolderMixesKnownAndUnknownChildrenByWeight()
    {
        TreemapNode sparse = TreemapNode.Create(
            2, "sparse.bin", NodeKind.File, logicalSize: 1_000, physicalSize: 0, layoutWeight: 0);
        TreemapNode unknown = TreemapNode.Create(
            3, "mystery.bin", NodeKind.File, logicalSize: 500, physicalSize: 0);
        TreemapNode root = TreeBuilder.Folder(1, "root", sparse, unknown);

        Assert.Equal(1500, root.LogicalSize);
        Assert.Equal(0, root.PhysicalSize);
        Assert.Equal(500, root.LayoutSize);
    }

    [Fact]
    public void AggregationPreservesKnownZeroInsteadOfResurrectingApparentSize()
    {
        TreemapNode sparse = TreemapNode.Create(
            2, "sparse.bin", NodeKind.File, logicalSize: 1_000, physicalSize: 0, layoutWeight: 0);
        TreemapNode root = TreeBuilder.Folder(1, "root", sparse);

        TreemapNode aggregated = TreemapNode.WithAggregatedSizes(root);

        Assert.Same(root, aggregated);
        Assert.Equal(0, aggregated.LayoutSize);
        Assert.Equal(1_000, aggregated.LogicalSize);
    }

    [Fact]
    public void AggregationRebuildsMixedWeightsFromChildren()
    {
        TreemapNode sparse = TreemapNode.Create(
            3, "sparse.bin", NodeKind.File, logicalSize: 1_000, physicalSize: 0, layoutWeight: 0);
        TreemapNode stale = TreemapNode.Create(
            2, "stale", NodeKind.Folder, 5, 5, null, 0, new List<TreemapNode> { sparse });

        TreemapNode aggregated = TreemapNode.WithAggregatedSizes(stale);

        Assert.Equal(1_000, aggregated.LogicalSize);
        Assert.Equal(0, aggregated.PhysicalSize);
        Assert.Equal(0, aggregated.LayoutSize);
        Assert.Same(sparse, aggregated.Children[0]);
    }

    [Fact]
    public void OverridesReplaceTheWeightLikeALeaf()
    {
        TreemapNode free = TreemapNode.WithAggregatedSizes(
            TreeBuilder.Folder(1, "drive", TreeBuilder.File(2, "a", 100)),
            logicalSizeOverride: 500,
            physicalSizeOverride: 900);

        Assert.Equal(900, free.LayoutSize);
    }

    [Fact]
    public void NegativeWeightsClampToZero()
    {
        TreemapNode node = TreemapNode.Create(
            2, "odd.bin", NodeKind.File, logicalSize: 100, physicalSize: 0, layoutWeight: -50);

        Assert.Equal(0, node.LayoutSize);
        Assert.Equal(100, node.LogicalSize);
    }

    /// <summary>
    /// The controller's filter projection rebuilds folders from kept children without
    /// knowing about weights; the weight must still ride along so a filtered map and
    /// the full map weigh the same files the same way.
    /// </summary>
    [Fact]
    public void FilterProjectionKeepsKnownZeroOutOfTheMap()
    {
        TreemapNode sparse = TreemapNode.Create(
            2, "sparse.bin", NodeKind.File, logicalSize: 1_000_000, physicalSize: 0, layoutWeight: 0);
        TreemapNode real = TreeBuilder.File(3, "real.bin", 4_096);
        TreemapNode root = TreemapNode.Create(1, "root", NodeKind.Folder, 0, 0, null, 0, [sparse, real]);

        SnapshotPublisher publisher = new(root);
        publisher.Publish(root);
        TreemapController controller = new(publisher);

        Assert.True(controller.ApplyFileFilter("*.bin"));
        Assert.Equal(4_096, controller.DisplaySnapshot.Root.LayoutSize);
        Assert.Equal(2, controller.DisplayFileCount);

        Assert.True(controller.ApplyFileFilter("sparse*"));
        Assert.Equal(0, controller.DisplaySnapshot.Root.LayoutSize);
        Assert.Equal(1, controller.DisplayFileCount);

        // Clearing the filter shows the unfiltered snapshot with its mixed weight.
        Assert.True(controller.ApplyFileFilter(null));
        Assert.Equal(4_096, controller.DisplaySnapshot.Root.LayoutSize);
    }

    [Fact]
    public void LegacyTreesWithoutWeightsBehaveExactlyAsBefore()
    {
        TreemapNode rounded = TreemapNode.Create(2, "rounded.bin", NodeKind.File, logicalSize: 5, physicalSize: 10);
        TreemapNode plain = TreemapNode.Create(3, "plain.bin", NodeKind.File, logicalSize: 7, physicalSize: 7);
        TreemapNode root = TreemapNode.Create(1, "root", NodeKind.Folder, 0, 0, null, 0, [rounded, plain]);

        Assert.Equal(12, root.LogicalSize);
        Assert.Equal(17, root.PhysicalSize);
        Assert.Equal(17, root.LayoutSize);

        Assert.Same(root, TreemapNode.WithAggregatedSizes(root));
    }

    /// <summary>
    /// The exact legacy-compatibility counterexample: two legacy children where one has
    /// no allocation. Legacy parents weighed allocated-or-apparent over their own totals
    /// (500 apparent, 100 allocated, so 100), not the sum of children's weights (400).
    /// A parent sums only when an explicit weight exists below; otherwise the Windows
    /// behaviour is byte-for-byte unchanged.
    /// </summary>
    [Fact]
    public void LegacyMixedAllocationParentKeepsAllocatedOrApparentRule()
    {
        TreemapNode allocated = TreemapNode.Create(2, "a.bin", NodeKind.File, logicalSize: 200, physicalSize: 100);
        TreemapNode unallocated = TreemapNode.Create(3, "b.bin", NodeKind.File, logicalSize: 300, physicalSize: 0);
        Assert.False(allocated.HasExplicitLayoutWeight);
        Assert.False(unallocated.HasExplicitLayoutWeight);

        TreemapNode root = TreemapNode.Create(1, "root", NodeKind.Folder, 0, 0, null, 0, [allocated, unallocated]);

        Assert.Equal(500, root.LogicalSize);
        Assert.Equal(100, root.PhysicalSize);
        Assert.Equal(100, root.LayoutSize);
        Assert.False(root.HasExplicitLayoutWeight);

        TreemapNode aggregated = TreemapNode.WithAggregatedSizes(root);
        Assert.Same(root, aggregated);
        Assert.Equal(100, aggregated.LayoutSize);
        Assert.False(aggregated.HasExplicitLayoutWeight);
    }

    [Fact]
    public void ExplicitWeightInSubtreeSwitchesParentToSum()
    {
        TreemapNode legacy = TreemapNode.Create(2, "a.bin", NodeKind.File, logicalSize: 200, physicalSize: 100);
        TreemapNode sparse = TreemapNode.Create(
            3, "sparse.bin", NodeKind.File, logicalSize: 300, physicalSize: 0, layoutWeight: 0);
        Assert.True(sparse.HasExplicitLayoutWeight);

        TreemapNode root = TreemapNode.Create(1, "root", NodeKind.Folder, 0, 0, null, 0, [legacy, sparse]);

        // Sum of weights (100 + 0), not legacy DisplaySize(500, 100) = 100 by coincidence
        // here; use distinct numbers so the two rules diverge in the other test.
        Assert.Equal(100, root.LayoutSize);
        Assert.True(root.HasExplicitLayoutWeight);

        // A genuinely divergent mix: legacy child weighing 300 plus a known-zero.
        TreemapNode big = TreemapNode.Create(4, "big.bin", NodeKind.File, logicalSize: 300, physicalSize: 0);
        TreemapNode mixed = TreemapNode.Create(5, "mixed", NodeKind.Folder, 0, 0, null, 0, [big, sparse]);
        Assert.Equal(300, mixed.LayoutSize);
        Assert.True(mixed.HasExplicitLayoutWeight);
        Assert.Equal(300, TreemapNode.WithAggregatedSizes(mixed).LayoutSize);
    }

    [Fact]
    public void ExplicitParentOverrideWinsAndSurvivesAsExplicit()
    {
        TreemapNode child = TreemapNode.Create(2, "a.bin", NodeKind.File, logicalSize: 100, physicalSize: 100);
        TreemapNode root = TreemapNode.Create(
            1, "root", NodeKind.Folder, 0, 0, null, 0, [child], layoutWeight: 42);

        Assert.Equal(42, root.LayoutSize);
        Assert.True(root.HasExplicitLayoutWeight);

        TreemapNode overridden = TreemapNode.WithAggregatedSizes(child, layoutWeightOverride: 7);
        Assert.Equal(7, overridden.LayoutSize);
        Assert.True(overridden.HasExplicitLayoutWeight);
    }
}
