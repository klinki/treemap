using Treemap;
using Xunit;

namespace Treemap.Core.Tests;

/// <summary>
/// Lazy nodes and index-backed snapshots: the storage contracts the disk-backed
/// scanner publishes through. Factories run per access without caching here, so a held
/// root never pins its subtree; bounded caching lives in the store behind the factory.
/// </summary>
public class LazyNodeTests
{
    [Fact]
    public void LazyChildrenMaterialisePerAccessWithoutPinning()
    {
        int runs = 0;
        TreemapNode leaf = TreeBuilder.File(2, "a.txt", 100);
        TreemapNode root = TreemapNode.CreateLazy(
            1, "root", NodeKind.Folder, 100, 100, null, 0,
            () =>
            {
                Interlocked.Increment(ref runs);
                return new[] { leaf };
            });

        Assert.Equal(100, root.LayoutSize);
        Assert.Single(root.Children);
        Assert.Single(root.Children);
        Assert.Equal(2, Volatile.Read(ref runs));
        Assert.Same(leaf, root.Children[0]);
    }

    [Fact]
    public void WithAppendedChildrenKeepsLazyNodesLazy()
    {
        int runs = 0;
        TreemapNode root = TreemapNode.CreateLazy(
            1, "root", NodeKind.Drive, 100, 100, null, 0,
            () =>
            {
                Interlocked.Increment(ref runs);
                return Array.AsReadOnly(Array.Empty<TreemapNode>());
            });
        TreemapNode space = TreeBuilder.Space(9, "Free space", NodeKind.FreeSpace, 50);

        TreemapNode withSpace = root.WithAppendedChildren(new[] { space }, 100, 150);

        Assert.Equal(0, Volatile.Read(ref runs));
        Assert.Equal(150, withSpace.PhysicalSize);
        TreemapNode extra = Assert.Single(withSpace.Children);
        Assert.Same(space, extra);
    }

    [Fact]
    public void WithAppendedChildrenOnEagerNodesCopies()
    {
        TreemapNode root = TreeBuilder.Folder(1, "root", TreeBuilder.File(2, "a", 100));
        TreemapNode space = TreeBuilder.Space(9, "Free space", NodeKind.FreeSpace, 50);

        TreemapNode withSpace = root.WithAppendedChildren(new[] { space }, 100, 150);

        Assert.Equal(2, withSpace.Children.Count);
        Assert.Single(root.Children);
        Assert.Equal(150, withSpace.PhysicalSize);
    }

    [Fact]
    public void IndexBackedSnapshotDelegatesWithoutIndexingTheRoot()
    {
        int factoryRuns = 0;
        TreemapNode leaf = TreeBuilder.File(2, "a", 7);
        TreemapNode root = TreemapNode.CreateLazy(
            1, "root", NodeKind.Folder, 7, 7, null, 0,
            () =>
            {
                Interlocked.Increment(ref factoryRuns);
                return new[] { leaf };
            });

        TestIndex index = new(root, leaf);
        TreemapSnapshot snapshot = new(root, 3, DateTimeOffset.UtcNow, "src", index);

        Assert.Equal(2, snapshot.NodeCount);
        Assert.True(snapshot.TryGetNode(2, out TreemapNode found));
        Assert.Same(leaf, found);
        Assert.True(snapshot.TryGetParent(2, out int parent));
        Assert.Equal(1, parent);
        Assert.Equal(0, Volatile.Read(ref factoryRuns));
    }

    [Fact]
    public void PublishSnapshotStampsVersionsAndSharesTheIndex()
    {
        SnapshotPublisher publisher = new(TreeBuilder.Folder(1, "empty"));
        TreemapNode empty = publisher.Current.Root;
        TestIndex index = new(empty, TreeBuilder.File(2, "a", 1));
        TreemapSnapshot built = new(empty, 0, DateTimeOffset.UtcNow, "src", index);
        using TreemapSnapshot transient = built;

        TreemapSnapshot first = publisher.PublishSnapshot(transient);
        TreemapSnapshot second = publisher.PublishSnapshot(transient);

        Assert.Equal(1L, first.Version);
        Assert.Equal(2L, second.Version);
        Assert.Same(first.Root, second.Root);
        Assert.Same(index, first.NodeIndex);
        Assert.Same(publisher.Current, second);
    }

    [Fact]
    public void WithVersionRetainsTheLeaseAndDisposeReleases()
    {
        CountingLease lease = new();
        TreemapNode single = TreeBuilder.Folder(1, "root");
        TreemapSnapshot snapshot = new(
            single, 1, DateTimeOffset.UtcNow, null, new TestIndex(single, TreeBuilder.File(2, "a", 1)), lease);

        TreemapSnapshot copy = snapshot.WithVersion(2, DateTimeOffset.UtcNow);
        Assert.Equal(1, lease.Retains);

        snapshot.Dispose();
        copy.Dispose();
        Assert.Equal(2, lease.Releases);
    }

    private sealed class TestIndex(TreemapNode root, TreemapNode leaf) : ISnapshotIndex
    {
        public int NodeCount => 2;

        public bool TryGetNode(int id, out TreemapNode node)
        {
            if (id == 1)
            {
                node = root;
                return true;
            }

            if (id == 2)
            {
                node = leaf;
                return true;
            }

            node = null!;
            return false;
        }

        public bool TryGetParent(int id, out int parentId)
        {
            parentId = id == 2 ? 1 : 0;
            return id == 2;
        }
    }

    private sealed class CountingLease : ISnapshotLease
    {
        public int Retains { get; private set; }

        public int Releases { get; private set; }

        public ISnapshotLease Retain()
        {
            Retains++;
            return this;
        }

        public void Dispose()
        {
            Releases++;
        }
    }
}

/// <summary>
/// The lazy filter projection keeps the controller's exact semantics without building
/// an eager projection: streaming statistics pass, per-level factories, ids preserved,
/// space dropped, root always kept.
/// </summary>
public class SnapshotFilterTests
{
    private static TreemapSnapshot Source()
    {
        TreemapNode root = TreeBuilder.Drive(1, "C:",
            TreeBuilder.Folder(2, "docs",
                TreeBuilder.File(3, "a.txt", 100),
                TreeBuilder.File(4, "b.bin", 200)),
            TreeBuilder.Folder(5, "pics",
                TreeBuilder.File(6, "c.txt", 300)),
            TreeBuilder.Space(7, "Free space", NodeKind.FreeSpace, 900));
        return TreemapSnapshot.Create(root, 1, rootPath: @"C:\");
    }

    [Fact]
    public void BlankPatternReturnsTheSourceUnchanged()
    {
        TreemapSnapshot source = Source();

        Assert.Same(source, SnapshotFilter.CreateFiltered(source, null));
        Assert.Same(source, SnapshotFilter.CreateFiltered(source, "  "));
        Assert.Same(source, SnapshotFilter.CreateFiltered(source, "*"));
    }

    [Fact]
    public void FilterKeepsMatchingFilesAndPrunesEmptyBranches()
    {
        TreemapSnapshot filtered = SnapshotFilter.CreateFiltered(Source(), "*.txt");

        Assert.Equal(5, filtered.NodeCount);
        TreemapNode root = filtered.Root;
        Assert.Equal(2, root.Children.Count);
        Assert.Equal(400, root.LogicalSize);

        Assert.NotNull(Find(root, "docs"));
        Assert.NotNull(Find(root, "docs", "a.txt"));
        Assert.Null(Find(root, "docs", "b.bin"));
        Assert.NotNull(Find(root, "pics", "c.txt"));
        Assert.Null(Find(root, "Free space"));

        Assert.Equal(2, SnapshotFilter.CountFiles(root));
        Assert.Equal(3, Find(root, "docs", "a.txt")!.Id);
        Assert.Equal(2, Find(root, "docs")!.Id);
    }

    [Fact]
    public void FilterWithNoMatchKeepsAnEmptyRoot()
    {
        TreemapSnapshot filtered = SnapshotFilter.CreateFiltered(Source(), "*.nomatch");

        Assert.Equal(1, filtered.NodeCount);
        Assert.Empty(filtered.Root.Children);
        Assert.Equal(0, filtered.Root.LogicalSize);
        Assert.Equal(1, filtered.Root.Id);
        Assert.Equal(0, SnapshotFilter.CountFiles(filtered.Root));
    }

    [Fact]
    public void FilteredLookupsResolveThroughParents()
    {
        TreemapSnapshot filtered = SnapshotFilter.CreateFiltered(Source(), "*.txt");

        Assert.True(filtered.TryGetNode(6, out TreemapNode leaf));
        Assert.Equal("c.txt", leaf.Name);
        Assert.True(filtered.TryGetParent(6, out int parent));
        Assert.Equal(5, parent);
        Assert.True(filtered.TryGetParent(5, out int grandparent));
        Assert.Equal(1, grandparent);
        Assert.False(filtered.TryGetParent(1, out _));
        Assert.False(filtered.TryGetNode(4, out _));
        Assert.False(filtered.TryGetNode(7, out _));
        Assert.Equal(@"C:\docs\a.txt", filtered.GetPath(3));
    }

    [Fact]
    public void FilterOverLazySourceStreamsWithoutRetaining()
    {
        int runs = 0;
        TreemapNode leaf = TreeBuilder.File(3, "match.txt", 50);
        TreemapNode sub = TreemapNode.CreateLazy(
            2, "sub", NodeKind.Folder, 50, 50, null, 0,
            () =>
            {
                Interlocked.Increment(ref runs);
                return new[] { leaf };
            });
        TreemapNode root = TreemapNode.CreateLazy(
            1, "root", NodeKind.Folder, 50, 50, null, 0,
            () => new[] { sub });
        TreemapSnapshot source = TreemapSnapshot.Create(root, 1);

        TreemapSnapshot filtered = SnapshotFilter.CreateFiltered(source, "*.txt");

        Assert.Equal(3, filtered.NodeCount);
        Assert.NotNull(Find(filtered.Root, "sub", "match.txt"));
        Assert.Equal(1, SnapshotFilter.CountFiles(filtered.Root));
    }

    private static TreemapNode? Find(TreemapNode root, params string[] segments)
    {
        TreemapNode node = root;
        foreach (string segment in segments)
        {
            TreemapNode? next = null;
            foreach (TreemapNode child in node.Children)
            {
                if (child.Name == segment)
                {
                    next = child;
                    break;
                }
            }

            if (next is null)
            {
                return null;
            }

            node = next;
        }

        return node;
    }
}
