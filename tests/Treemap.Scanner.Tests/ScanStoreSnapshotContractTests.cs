using Treemap;
using Treemap.Scanning;
using Xunit;

namespace Treemap.Scanner.Tests;

public class ScanStoreSnapshotContractTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LazyDirectorySizesAndChildrenRemainSpecificToCapturedPreview(bool readBeforeInsert)
    {
        using TempTree tree = new(nameof(LazyDirectorySizesAndChildrenRemainSpecificToCapturedPreview));
        ScanIdMap ids = new();
        ids.BeginBuild(tree.Root);
        ScanCollector collector = SpilledCollector(ids);
        try
        {
            using TreemapSnapshot before = Snapshot(collector, tree.Root);
            int folderId = ids.ReserveRelative("folder");
            if (readBeforeInsert)
            {
                Assert.True(before.TryGetNode(folderId, out TreemapNode oldFolder));
                Assert.Equal(100, oldFolder.LogicalSize);
                Assert.Single(oldFolder.Children);
            }

            Assert.True(collector.TryAdd(Path.Combine("folder", "second.txt"), NodeKind.File, 200, 0, null));
            using TreemapSnapshot after = Snapshot(collector, tree.Root);
            Assert.True(after.TryGetNode(folderId, out TreemapNode newFolder));
            Assert.Equal(300, newFolder.LogicalSize);
            Assert.Equal(2, newFolder.Children.Count);
            Assert.True(before.TryGetNode(folderId, out TreemapNode originalFolder));
            Assert.Equal(100, originalFolder.LogicalSize);
            Assert.Single(originalFolder.Children);
        }
        finally
        {
            collector.ReleaseStore();
            ids.Abort();
        }
    }

    [Fact]
    public void WarmingLatestNodeCacheCannotExposeNewFileThroughOlderSnapshot()
    {
        using TempTree tree = new(nameof(WarmingLatestNodeCacheCannotExposeNewFileThroughOlderSnapshot));
        ScanIdMap ids = new();
        ids.BeginBuild(tree.Root);
        ScanCollector collector = SpilledCollector(ids);
        try
        {
            using TreemapSnapshot before = Snapshot(collector, tree.Root);
            string path = Path.Combine("folder", "second.txt");
            Assert.True(collector.TryAdd(path, NodeKind.File, 200, 0, null));
            int id = ids.ReserveRelative(path);
            using TreemapSnapshot after = Snapshot(collector, tree.Root);
            Assert.True(after.TryGetNode(id, out _));
            Assert.False(before.TryGetNode(id, out _));
            Assert.False(before.TryGetParent(id, out _));
        }
        finally
        {
            collector.ReleaseStore();
            ids.Abort();
        }
    }

    private static ScanCollector SpilledCollector(ScanIdMap ids)
    {
        ScanCollector collector = new(ScanOptions.Default, null);
        collector.BindIdentity(ids);
        Assert.True(collector.TryAdd(Path.Combine("folder", "first.txt"), NodeKind.File, 100, 0, null));
        for (int i = 1; i < ScanCollector.SpillAfterEntries; i++)
        {
            Assert.True(collector.TryAdd(Path.Combine("filler", $"file-{i}.txt"), NodeKind.File, 1, 0, null));
        }
        Assert.True(collector.IsSpilled);
        return collector;
    }

    private static TreemapSnapshot Snapshot(ScanCollector collector, string rootPath)
    {
        ScanStoreView view = collector.CaptureDiskView(rootPath);
        return new TreemapSnapshot(
            ScanDiskTree.BuildRoot(view, CancellationToken.None), 1, DateTimeOffset.UtcNow,
            rootPath, new ScanStoreSnapshotIndex(view), view.Handle.Retain());
    }
}
