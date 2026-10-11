using System.Diagnostics;
using Treemap;
using Treemap.Scanning;
using Xunit;

namespace Treemap.Scanner.Tests;

/// <summary>
/// The disk spill: past a fixed retained-entry count the collector moves file names to
/// temp files and keeps only the directory skeleton, so enumeration runs to the end
/// instead of stopping at a memory estimate. Small scans never spill and behave exactly
/// as before; these tests push past the threshold on purpose.
/// </summary>
public class ScanDiskSpillTests
{
    private const int SpilledFiles = ScanCollector.SpillAfterEntries + 2_000;

    private static string FakeRoot(string name)
        => Path.Combine(Path.GetTempPath(), "treemap-spill-" + name + "-" + Guid.NewGuid().ToString("N")[..8]);

    private static ScanCollector SpilledCollector(string? root = null)
    {
        ScanCollector collector = new(TestOptions.Verbose(), progress: null);
        ScanIdMap ids = new();
        ids.BeginBuild(root ?? FakeRoot(nameof(SpilledCollector)));
        collector.BindIdentity(ids);
        for (int i = 0; i < SpilledFiles; i++)
        {
            Assert.True(collector.TryAdd(
                Path.Combine($"d{i % 200:D3}", $"f{i:D5}.bin"), NodeKind.File, 100, 100, null));
        }

        Assert.True(collector.IsSpilled);
        return collector;
    }

    [Fact]
    public void SpillPreservesTotalsAndStreamsEveryEntryBack()
    {
        ScanCollector collector = SpilledCollector();
        try
        {
            Assert.Equal(SpilledFiles, collector.FileCount);
            Assert.Equal(0, collector.DirectoryCount);
            Assert.Equal(100L * SpilledFiles, collector.LogicalBytes);
            Assert.Equal(100L * SpilledFiles, collector.PhysicalBytes);
            Assert.Equal(100L * SpilledFiles, collector.RepresentedBytes);
            Assert.True(collector.IsComplete);

            IReadOnlyList<ScanEntry> streamed = collector.Entries;
            Assert.Equal(SpilledFiles + 200, streamed.Count);
            Assert.Contains(streamed, e => e.RelativePath == Path.Combine("d007", "f00007.bin"));
        }
        finally
        {
            collector.ReleaseStore();
        }
    }

    [Fact]
    public void SpilledViewBuildsALazyTreeWithExactLookups()
    {
        ScanCollector collector = SpilledCollector();
        ScanStoreLease? lease = null;
        try
        {
            ScanStoreView view = collector.CaptureDiskView(FakeRoot(nameof(SpilledViewBuildsALazyTreeWithExactLookups)));
            lease = view.Handle.Retain();
            Assert.Equal(SpilledFiles, view.RowFence);
            Assert.Equal(200, view.DirFence);

            TreemapNode root = ScanDiskTree.BuildRoot(view, CancellationToken.None);
            Assert.Equal(200, root.Children.Count);

            TreemapNode dir = root.Children[7];
            Assert.Equal("d007", dir.Name);
            Assert.Equal(NodeKind.Folder, dir.Kind);
            Assert.NotEmpty(dir.Children);

            ScanStoreSnapshotIndex index = new(view);
            Assert.Equal(1 + 200 + SpilledFiles, index.NodeCount);
            Assert.True(index.TryGetNode(dir.Children[0].Id, out TreemapNode leaf));
            Assert.EndsWith(".bin", leaf.Name, StringComparison.Ordinal);
            Assert.True(index.TryGetParent(leaf.Id, out int parentId));
            Assert.Equal(dir.Id, parentId);
            Assert.True(index.TryGetParent(dir.Id, out int grandparent));
            Assert.Equal(ScanIdMap.RootId, grandparent);
            Assert.False(index.TryGetParent(ScanIdMap.RootId, out _));

            using TreemapSnapshot snapshot = new(
                root, 1, DateTimeOffset.UtcNow, @"C:\spill", index, lease);
            lease = null;
            string path = snapshot.GetPath(leaf.Id);
            Assert.StartsWith(@"C:\spill", path, StringComparison.Ordinal);
            Assert.EndsWith(leaf.Name, path, StringComparison.Ordinal);
        }
        finally
        {
            lease?.Dispose();
            collector.ReleaseStore();
        }
    }

    [Fact]
    public void DuplicatePathsOverwriteInPlaceAfterSpill()
    {
        ScanCollector collector = new(TestOptions.Verbose(), progress: null);
        try
        {
            for (int i = 0; i < ScanCollector.SpillAfterEntries; i++)
            {
                Assert.True(collector.TryAdd($"f{i:D5}.bin", NodeKind.File, 100, 100, null));
            }

            Assert.True(collector.IsSpilled);
            Assert.True(collector.TryAdd("f00001.bin", NodeKind.File, 999, 999, null));

            ScanStoreView view = collector.CaptureDiskView(FakeRoot(nameof(DuplicatePathsOverwriteInPlaceAfterSpill)));
            TreemapNode root = ScanDiskTree.BuildRoot(view, CancellationToken.None);
            Assert.Equal(ScanCollector.SpillAfterEntries, root.Children.Count);

            TreemapNode kept = root.Children.Single(c => c.Name == "f00001.bin");
            Assert.Equal(999, kept.LogicalSize);
        }
        finally
        {
            collector.ReleaseStore();
        }
    }

    [Fact]
    public void StoreReleaseDeletesTempFilesWhileLeasesKeepViewsAlive()
    {
        ScanCollector collector = SpilledCollector();
        ScanStoreView view = collector.CaptureDiskView(FakeRoot(nameof(StoreReleaseDeletesTempFilesWhileLeasesKeepViewsAlive)));
        string directory = Path.GetDirectoryName(view.Handle.Store.RecordsPath)!;
        Assert.True(Directory.Exists(directory));

        ScanStoreLease lease = view.Handle.Retain();
        try
        {
            collector.ReleaseStore();
            Assert.True(Directory.Exists(directory));

            // The leased view still reads after the collector let go.
            TreemapNode root = ScanDiskTree.BuildRoot(view, CancellationToken.None);
            Assert.NotEmpty(root.Children);
        }
        finally
        {
            lease.Dispose();
        }

        Assert.False(Directory.Exists(directory));
    }

    [Fact]
    public async Task DefaultOptionsCompleteASpilledScanWithoutTruncation()
    {
        using TempTree tree = new(nameof(DefaultOptionsCompleteASpilledScanWithoutTruncation));
        ScriptedBackend backend = new(ScanBackend.Portable);
        for (int i = 0; i < SpilledFiles; i++)
        {
            backend.Entries.Add(new ScanEntry($"f{i:D5}.bin", NodeKind.File, 100, 100, null));
        }

        ScanResult result = await new FileSystemScanner(backend, null)
            .ScanAsync(tree.Root, options: new ScanOptions { Backend = ScanBackendPreference.Portable });

        try
        {
            Assert.True(result.IsComplete);
            Assert.Null(result.IncompleteReason);
            Assert.Equal(SpilledFiles, result.FileCount);
            Assert.Equal(100L * SpilledFiles, result.TotalLogicalSize);
            Assert.Equal(SpilledFiles, result.Root.Children.Count);
            Assert.NotNull(result.StoreLease);

            // The returned tree reads through the result's own lease.
            Assert.NotNull(TreeAssert.Find(result.Root, "f00007.bin"));
        }
        finally
        {
            result.StoreLease?.Dispose();
        }
    }

    [Fact]
    public async Task ExplicitMaxEntriesStillTruncatesASpilledScan()
    {
        using TempTree tree = new(nameof(ExplicitMaxEntriesStillTruncatesASpilledScan));
        ScriptedBackend backend = new(ScanBackend.Portable);
        for (int i = 0; i < SpilledFiles; i++)
        {
            backend.Entries.Add(new ScanEntry($"f{i:D5}.bin", NodeKind.File, 100, 100, null));
        }

        const int Bound = ScanCollector.SpillAfterEntries + 1_000;
        ScanResult result = await new FileSystemScanner(backend, null)
            .ScanAsync(tree.Root, options: TestOptions.Verbose() with { MaxEntries = Bound });

        try
        {
            Assert.False(result.IsComplete);
            Assert.Contains("budget", result.IncompleteReason!, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(Bound, result.FileCount);
        }
        finally
        {
            result.StoreLease?.Dispose();
        }
    }

    [Fact]
    public async Task SpilledRescanReusesCommittedIds()
    {
        using TempTree tree = new(nameof(SpilledRescanReusesCommittedIds));
        ScriptedBackend backend = new(ScanBackend.Portable);
        for (int i = 0; i < 500; i++)
        {
            backend.Entries.Add(new ScanEntry(Path.Combine("sub", $"f{i:D5}.bin"), NodeKind.File, 100, 100, null));
        }

        // 500 entries never spill, so force the collector over the threshold with
        // padding that the rescan replays identically.
        for (int i = 0; i < SpilledFiles; i++)
        {
            backend.Entries.Add(new ScanEntry($"pad{i:D5}.bin", NodeKind.File, 1, 1, null));
        }

        FileSystemScanner scanner = new(backend, null);
        ScanResult first = await scanner.ScanAsync(tree.Root, options: TestOptions.Verbose());
        int folderId;
        int fileId;
        try
        {
            Assert.True(first.IsComplete);
            folderId = TreeAssert.Find(first.Root, "sub")!.Id;
            fileId = TreeAssert.Find(first.Root, "sub", "f00007.bin")!.Id;
        }
        finally
        {
            first.StoreLease?.Dispose();
        }

        ScanResult second = await scanner.ScanAsync(tree.Root, options: TestOptions.Verbose());
        try
        {
            Assert.Equal(folderId, TreeAssert.Find(second.Root, "sub")!.Id);
            Assert.Equal(fileId, TreeAssert.Find(second.Root, "sub", "f00007.bin")!.Id);
        }
        finally
        {
            second.StoreLease?.Dispose();
        }
    }

    [Fact]
    public async Task SpilledPreviewKeepsStableIdsIntoTheFinalTree()
    {
        SnapshotPublisher publisher = TestPublisher.Empty();
        SpillingGatedBackend backend = new(ScanBackend.Portable);
        for (int i = 0; i < SpilledFiles; i++)
        {
            backend.Entries.Add(new ScanEntry($"f{i:D5}.bin", NodeKind.File, 100, 100, null));
        }

        static ScanOptions PreviewOptions() => new()
        {
            Backend = ScanBackendPreference.Portable,
            ProgressInterval = TimeSpan.Zero,
            PublishIntermediateSnapshots = true,
            SnapshotInterval = TimeSpan.FromMilliseconds(20),
        };

        FileSystemScanner scanner = new(backend, null);
        string root = FakeRoot(nameof(SpilledPreviewKeepsStableIdsIntoTheFinalTree));
        Task<ScanResult> scan = scanner.ScanAsync(root, publisher, PreviewOptions());

        try
        {
            Assert.True(backend.Entered.Wait(TimeSpan.FromSeconds(30)), "The backend never started.");
            TreemapSnapshot preview = await WaitForSpilledPreviewAsync(publisher, 0);
            Assert.IsType<ScanStoreSnapshotIndex>(preview.NodeIndex);
            int previewId = TreeAssert.Find(preview.Root, "f00007.bin")!.Id;

            backend.Release.Set();
            ScanResult result = await scan;

            Assert.True(result.IsComplete);
            Assert.Equal(SpilledFiles, result.FileCount);
            Assert.Equal(previewId, TreeAssert.Find(result.Root, "f00007.bin")!.Id);
            Assert.Equal(previewId, TreeAssert.Find(publisher.Current.Root, "f00007.bin")!.Id);
            result.StoreLease?.Dispose();
        }
        finally
        {
            backend.Release.Set();
        }
    }

    [Fact]
    public async Task CancellationAfterSpilledPreviewRestoresPriorMap()
    {
        SnapshotPublisher publisher = TestPublisher.Empty();
        TreemapSnapshot prior = publisher.Current;

        SpillingGatedBackend backend = new(ScanBackend.Portable);
        for (int i = 0; i < SpilledFiles; i++)
        {
            backend.Entries.Add(new ScanEntry($"f{i:D5}.bin", NodeKind.File, 100, 100, null));
        }

        using CancellationTokenSource cts = new();
        Task<ScanResult> scan = new FileSystemScanner(backend, null).ScanAsync(
            FakeRoot(nameof(CancellationAfterSpilledPreviewRestoresPriorMap)),
            publisher,
            new ScanOptions
            {
                Backend = ScanBackendPreference.Portable,
                ProgressInterval = TimeSpan.Zero,
                PublishIntermediateSnapshots = true,
                SnapshotInterval = TimeSpan.FromMilliseconds(20),
            },
            cancellationToken: cts.Token);

        try
        {
            Assert.True(backend.Entered.Wait(TimeSpan.FromSeconds(30)), "The backend never started.");
            await WaitForSpilledPreviewAsync(publisher, prior.Version);

            cts.Cancel();
            backend.Release.Set();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scan);
            Assert.Same(prior.Root, publisher.Current.Root);
        }
        finally
        {
            backend.Release.Set();
        }
    }

    [Fact]
    public async Task FallbackAfterSpillStartsClean()
    {
        using TempTree tree = new(nameof(FallbackAfterSpillStartsClean));
        tree.MakeFile("real.txt", 77);

        ScriptedBackend fast = new(ScanBackend.NtfsMft)
        {
            Succeeds = false,
            FailureReason = "MFT unreadable",
        };
        for (int i = 0; i < SpilledFiles; i++)
        {
            fast.Entries.Add(new ScanEntry($"ghost{i:D5}.bin", NodeKind.File, 100, 100, null));
        }

        // The portable retry serves the single real file.
        ScriptedBackend portable = new(ScanBackend.Portable);
        portable.Entries.Add(new ScanEntry("real.txt", NodeKind.File, 77, 77, null));

        SnapshotPublisher publisher = TestPublisher.Empty();
        Task<ScanResult> scan = new FileSystemScanner(portable, fast).ScanAsync(
            tree.Root,
            publisher,
            new ScanOptions
            {
                Backend = ScanBackendPreference.Auto,
                ProgressInterval = TimeSpan.Zero,
                PublishIntermediateSnapshots = true,
                SnapshotInterval = TimeSpan.FromMilliseconds(20),
            });

        ScanResult result = await scan.WaitAsync(TimeSpan.FromSeconds(30));
        try
        {
            Assert.Equal(ScanBackend.Portable, result.Backend);
            Assert.Equal(ScanBackend.NtfsMft, result.FallbackFrom);
            Assert.NotNull(TreeAssert.Find(result.Root, "real.txt"));
            Assert.Null(TreeAssert.Find(result.Root, "ghost00007.bin"));
            Assert.Null(TreeAssert.Find(publisher.Current.Root, "ghost00007.bin"));
        }
        finally
        {
            result.StoreLease?.Dispose();
        }
    }

    [WindowsOnlyFact]
    public async Task VolumeRootSpilledScanShowsSpaceBlocks()
    {
        string volume = Path.GetPathRoot(Path.GetFullPath(Path.GetTempPath()))!;
        ScriptedBackend backend = new(ScanBackend.Portable);
        for (int i = 0; i < SpilledFiles; i++)
        {
            backend.Entries.Add(new ScanEntry($"f{i:D5}.bin", NodeKind.File, 100, 100, null));
        }

        SnapshotPublisher publisher = TestPublisher.Empty();
        ScanResult result = await new FileSystemScanner(backend, null, _ => new VolumeSpaceInfo(100_000_000, 20_000_000))
            .ScanAsync(volume, publisher, TestOptions.Verbose());

        try
        {
            Assert.True(result.IsComplete);
            Assert.Equal(NodeKind.Drive, result.Root.Kind);
            TreemapNode? free = TreeAssert.Find(result.Root, "Free space");
            TreemapNode? unknown = TreeAssert.Find(result.Root, "Unaccounted space");
            Assert.NotNull(free);
            Assert.NotNull(unknown);
            Assert.Equal(20_000_000, free!.PhysicalSize);
            Assert.Equal(20_000_000, result.FreeSpaceBytes);
            Assert.True(result.Snapshot!.TryGetNode(free.Id, out _));
            Assert.True(result.Snapshot.TryGetParent(free.Id, out int parent));
            Assert.Equal(ScanIdMap.RootId, parent);
            Assert.Equal(1 + SpilledFiles + 2, result.Snapshot.NodeCount);
        }
        finally
        {
            result.StoreLease?.Dispose();
        }
    }

    private static async Task<TreemapSnapshot> WaitForSpilledPreviewAsync(SnapshotPublisher publisher, long versionBefore)
    {
        Stopwatch clock = Stopwatch.StartNew();
        while (clock.Elapsed < TimeSpan.FromSeconds(30))
        {
            TreemapSnapshot current = publisher.Current;
            if (current.Version > versionBefore && current.Root.Children.Count > 0)
            {
                return current;
            }

            await Task.Delay(10);
        }

        throw new TimeoutException("No spilled preview was published before the timeout.");
    }

    /// <summary>
    /// Adds a bulk entry set, then waits for release, so previews have a window to
    /// fire mid-scan over a spilled store. Mirrors the preview suite's gated backend.
    /// </summary>
    private sealed class SpillingGatedBackend(ScanBackend id) : IScanBackend
    {
        public ScanBackend Id { get; } = id;

        public List<ScanEntry> Entries { get; } = [];

        public ManualResetEventSlim Entered { get; } = new(false);

        public ManualResetEventSlim Release { get; } = new(false);

        public bool Succeeds { get; set; } = true;

        public string? FailureReason { get; set; }

        public bool TryRun(ScanRequest request, ScanCollector collector, out string? failureReason)
        {
            failureReason = null;
            request.CancellationToken.ThrowIfCancellationRequested();

            foreach (ScanEntry entry in Entries)
            {
                request.CancellationToken.ThrowIfCancellationRequested();
                if (!collector.TryAdd(entry.RelativePath, entry.Kind, entry.LogicalSize, entry.PhysicalSize, entry.LastWriteTime))
                {
                    break;
                }
            }

            Entered.Set();

            try
            {
                Release.Wait(Timeout.InfiniteTimeSpan, request.CancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }

            failureReason = Succeeds ? null : FailureReason ?? "the gated backend declined";
            return Succeeds;
        }
    }
}
