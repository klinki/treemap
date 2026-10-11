using Treemap;
using Xunit;

namespace Treemap.Core.Tests;

public class SnapshotProjectionContractTests
{
    [Fact]
    public void FilteredIndexCountsEachDescendantOnceAndRejectsRemovedParents()
    {
        TreemapNode root = TreemapNode.Create(1, "root", NodeKind.Folder, children:
        [
            TreemapNode.Create(2, "folder", NodeKind.Folder, children:
            [
                TreemapNode.Create(3, "nested", NodeKind.Folder, children:
                [TreemapNode.Create(4, "video.mp4", logicalSize: 100)]),
                TreemapNode.Create(5, "other.mp4", logicalSize: 200),
            ]),
            TreemapNode.Create(6, "excluded.txt", logicalSize: 300),
        ]);
        TreemapSnapshot source = TreemapSnapshot.Create(root, 1);
        using TreemapSnapshot filtered = SnapshotFilter.CreateFiltered(source, "*.mp4");

        Assert.Equal(5, filtered.NodeCount);
        Assert.Equal(300, filtered.Root.LogicalSize);
        Assert.True(filtered.TryGetParent(4, out int parent));
        Assert.Equal(3, parent);
        Assert.False(filtered.TryGetNode(6, out _));
        Assert.False(filtered.TryGetParent(6, out _));
    }

    [Fact]
    public void AppendingSpaceToLazyRootCopiesTheCallerCollection()
    {
        TreemapNode child = TreemapNode.Create(2, "file", logicalSize: 100);
        TreemapNode root = TreemapNode.CreateLazy(
            1, "root", NodeKind.Folder, 100, 0, null, 0,
            () => Array.AsReadOnly(new[] { child }));
        List<TreemapNode> extra =
        [TreemapNode.Create(3, "free", NodeKind.FreeSpace, physicalSize: 200)];
        TreemapNode augmented = root.WithAppendedChildren(extra, 100, 300);
        extra.Clear();

        Assert.Equal(new[] { 2, 3 }, augmented.Children.Select(node => node.Id));
        Assert.Equal(100, augmented.LogicalSize);
        Assert.Equal(300, augmented.PhysicalSize);
    }
}
