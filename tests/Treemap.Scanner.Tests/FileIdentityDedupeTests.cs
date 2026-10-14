using Treemap;
using Treemap.Scanning;
using Xunit;
using UnixFileMode = Treemap.Scanning.UnixFileMode;

namespace Treemap.Scanner.Tests;

/// <summary>
/// Identity policy for the portable backend: one object counted once no matter how many
/// names or firmlinked spellings reach it, mounts below the root left out, links never
/// followed and special files never read. The metadata reader is a scripted map here,
/// so every test runs on every platform; the live macOS binding is covered by
/// <see cref="MacLstatTests"/>.
/// </summary>
public class FileIdentityDedupeTests
{
    [Fact]
    public void SkippedLinksProduceOneBoundedSummary()
    {
        ScanCollector collector = new(ScanOptions.Default, progress: null);
        for (int i = 0; i < 10_000; i++)
        {
            collector.NoteSkippedLink("/first/link");
        }

        collector.ReportDedupeSummary();
        ScanDiagnostic diagnostic = Assert.Single(collector.Diagnostics);
        Assert.Equal("/first/link", diagnostic.Path);
        Assert.Contains("not followed", diagnostic.Message, StringComparison.Ordinal);
        Assert.Equal(0, collector.SuppressedDiagnostics);
        Assert.True(collector.IsComplete);
    }

    private const long RootDevice = 7;

    /// <summary>Scripted <see cref="IFileMetadataProvider"/> keyed by full path.</summary>
    private sealed class StubProvider : IFileMetadataProvider
    {
        private readonly Dictionary<string, FileMetadata> _map = new(StringComparer.Ordinal);

        public void Add(string path, FileMetadata metadata) => _map[path] = metadata;

        public bool TryGetMetadata(string path, out FileMetadata metadata)
            => _map.TryGetValue(path, out metadata);
    }

    private static FileMetadata Dir(long device, ulong inode)
        => new(device, inode, UnixFileMode.S_IFDIR | 0x1ED, 2, 0, 0, 4096, DateTimeOffset.UtcNow);

    private static FileMetadata Reg(long device, ulong inode, long size, long blocks)
        => new(device, inode, UnixFileMode.S_IFREG | 0x1A4, 1, size, blocks, 4096, DateTimeOffset.UtcNow);

    private static FileMetadata Link(long device, ulong inode)
        => new(device, inode, UnixFileMode.S_IFLNK | 0x1FF, 1, 0, 0, 4096, DateTimeOffset.UtcNow);

    private static FileMetadata Fifo(long device, ulong inode)
        => new(device, inode, UnixFileMode.S_IFIFO | 0x1A4, 1, 0, 0, 4096, DateTimeOffset.UtcNow);

    private static ScanOptions DedupeOptions() => TestOptions.Verbose() with
    {
        DeduplicateFileSystemObjects = true,
    };

    private static FileSystemScanner ScannerWith(IFileMetadataProvider provider, IScanBackend? portableOverride = null) => new(
        portableOverride,
        null,
        null,
        provider);

    [Fact]
    public async Task FirmlinkedDirectoryIsEnumeratedOnce()
    {
        using TempTree tree = new(nameof(FirmlinkedDirectoryIsEnumeratedOnce));
        string realDir = tree.MakeDirectory("real");
        tree.MakeFile(Path.Combine("real", "file.bin"), 100);
        string aliasDir = tree.MakeDirectory("alias");
        // A decoy with its own identity proves only one of the two subtrees was walked:
        // both walked would charge 200, either one alone charges 100.
        tree.MakeFile(Path.Combine("alias", "other.bin"), 100);

        StubProvider provider = new();
        provider.Add(tree.Root, Dir(RootDevice, 1));
        // Same identity under two spellings, like /Users and /System/Volumes/Data/Users.
        provider.Add(realDir, Dir(RootDevice, 100));
        provider.Add(aliasDir, Dir(RootDevice, 100));
        provider.Add(Path.Combine(realDir, "file.bin"), Reg(RootDevice, 101, 100, 1));
        provider.Add(Path.Combine(aliasDir, "other.bin"), Reg(RootDevice, 102, 100, 1));

        ScanResult result = await ScannerWith(provider)
            .ScanAsync(tree.Root, options: DedupeOptions());

        Assert.True(result.IsComplete, result.IncompleteReason);
        Assert.Equal(100, result.TotalLogicalSize);
        Assert.Equal(1, result.FileCount);
        Assert.Equal(2, result.DirectoryCount);

        // Both spellings stay visible; exactly one of them holds the walked children.
        TreemapNode? real = TreeAssert.Find(result.Root, "real");
        TreemapNode? alias = TreeAssert.Find(result.Root, "alias");
        Assert.NotNull(real);
        Assert.NotNull(alias);
        Assert.True(real.Children.Count + alias.Children.Count == 1);

        Assert.Contains(
            result.Diagnostics,
            d => d.Severity == ScanDiagnosticSeverity.Warning && d.Message.Contains("already visited"));
    }

    [Fact]
    public async Task HardlinkedNamesShareOneContribution()
    {
        using TempTree tree = new(nameof(HardlinkedNamesShareOneContribution));
        tree.MakeFile(Path.Combine("one", "shared.bin"), 500);
        tree.MakeFile(Path.Combine("two", "shared.bin"), 500);

        StubProvider provider = new();
        provider.Add(tree.Root, Dir(RootDevice, 1));
        provider.Add(Path.Combine(tree.Root, "one"), Dir(RootDevice, 10));
        provider.Add(Path.Combine(tree.Root, "two"), Dir(RootDevice, 11));
        // One object under two names.
        provider.Add(Path.Combine(tree.Root, "one", "shared.bin"), Reg(RootDevice, 42, 500, 1));
        provider.Add(Path.Combine(tree.Root, "two", "shared.bin"), Reg(RootDevice, 42, 500, 1));

        ScanResult result = await ScannerWith(provider)
            .ScanAsync(tree.Root, options: DedupeOptions());

        Assert.True(result.IsComplete, result.IncompleteReason);
        Assert.Equal(500, result.TotalLogicalSize);
        Assert.Equal(2, result.FileCount);

        // Both names stay visible; exactly one of them carries the bytes.
        TreemapNode? first = TreeAssert.Find(result.Root, "one", "shared.bin");
        TreemapNode? second = TreeAssert.Find(result.Root, "two", "shared.bin");
        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.Equal(500, first.LogicalSize + second.LogicalSize);
        Assert.True(first.LayoutSize == 0 || second.LayoutSize == 0);

        Assert.Equal(1, result.HardLinkedFileCount);
        Assert.Contains(
            result.Diagnostics,
            d => d.Severity == ScanDiagnosticSeverity.Warning && d.Message.Contains("counted once"));
    }

    [Fact]
    public async Task CrossDeviceSubtreeIsLeftOutWhenStaying()
    {
        using TempTree tree = new(nameof(CrossDeviceSubtreeIsLeftOutWhenStaying));
        tree.MakeFile("local.bin", 100);
        string mnt = tree.MakeDirectory("mnt");
        tree.MakeFile(Path.Combine("mnt", "foreign.bin"), 200);

        StubProvider provider = new();
        provider.Add(tree.Root, Dir(RootDevice, 1));
        provider.Add(Path.Combine(tree.Root, "local.bin"), Reg(RootDevice, 2, 100, 1));
        provider.Add(mnt, Dir(9, 3));
        provider.Add(Path.Combine(mnt, "foreign.bin"), Reg(9, 4, 200, 1));

        ScanResult result = await ScannerWith(provider)
            .ScanAsync(tree.Root, options: TestOptions.Verbose() with { StayOnFileSystem = true });

        Assert.True(result.IsComplete, result.IncompleteReason);
        Assert.Equal(100, result.TotalLogicalSize);
        Assert.Equal(1, result.FileCount);

        // The mount stays visible as an empty folder; its contents never enter the ledger.
        TreemapNode? mount = TreeAssert.Find(result.Root, "mnt");
        Assert.NotNull(mount);
        Assert.Empty(mount.Children);
        Assert.Null(TreeAssert.Find(result.Root, "mnt", "foreign.bin"));

        Assert.Contains(
            result.Diagnostics,
            d => d.Severity == ScanDiagnosticSeverity.Warning && d.Message.Contains("other filesystems"));
    }

    [Fact]
    public async Task CrossDeviceSubtreeIsWalkedWithoutStaying()
    {
        using TempTree tree = new(nameof(CrossDeviceSubtreeIsWalkedWithoutStaying));
        string mnt = tree.MakeDirectory("mnt");
        tree.MakeFile(Path.Combine("mnt", "foreign.bin"), 200);

        StubProvider provider = new();
        provider.Add(tree.Root, Dir(RootDevice, 1));
        provider.Add(mnt, Dir(9, 3));
        provider.Add(Path.Combine(mnt, "foreign.bin"), Reg(9, 4, 200, 1));

        ScanResult result = await ScannerWith(provider)
            .ScanAsync(tree.Root, options: TestOptions.Verbose());

        Assert.True(result.IsComplete, result.IncompleteReason);
        Assert.Equal(200, result.TotalLogicalSize);
        Assert.NotNull(TreeAssert.Find(result.Root, "mnt", "foreign.bin"));
    }

    [Fact]
    public async Task ExplicitExternalRootStaysOnItsOwnFilesystem()
    {
        // The stay basis is the root's own device, never a hardcoded "/": a volume
        // selected as its own root scans normally while mounts below it are excluded.
        using TempTree tree = new(nameof(ExplicitExternalRootStaysOnItsOwnFilesystem));
        tree.MakeFile("data.bin", 300);
        string mnt = tree.MakeDirectory("mnt");
        tree.MakeFile(Path.Combine("mnt", "foreign.bin"), 400);

        StubProvider provider = new();
        provider.Add(tree.Root, Dir(11, 1));
        provider.Add(Path.Combine(tree.Root, "data.bin"), Reg(11, 2, 300, 1));
        provider.Add(mnt, Dir(13, 3));
        provider.Add(Path.Combine(mnt, "foreign.bin"), Reg(13, 4, 400, 1));

        ScanResult result = await ScannerWith(provider)
            .ScanAsync(tree.Root, options: TestOptions.Verbose() with { StayOnFileSystem = true });

        Assert.True(result.IsComplete, result.IncompleteReason);
        Assert.Equal(300, result.TotalLogicalSize);
        Assert.NotNull(TreeAssert.Find(result.Root, "data.bin"));
        Assert.Null(TreeAssert.Find(result.Root, "mnt", "foreign.bin"));
    }

    [Fact]
    public async Task SparseFileWithKnownZeroBlocksWeighsZero()
    {
        using TempTree tree = new(nameof(SparseFileWithKnownZeroBlocksWeighsZero));
        string path = tree.MakeFile("sparse.bin", 10);

        StubProvider provider = new();
        provider.Add(tree.Root, Dir(RootDevice, 1));
        provider.Add(path, Reg(RootDevice, 2, 1_000_000_000, 0));

        ScanResult result = await ScannerWith(provider)
            .ScanAsync(tree.Root, options: DedupeOptions());

        Assert.True(result.IsComplete, result.IncompleteReason);

        TreemapNode? node = TreeAssert.Find(result.Root, "sparse.bin");
        Assert.NotNull(node);
        Assert.Equal(1_000_000_000, node.LogicalSize);
        Assert.Equal(0, node.PhysicalSize);
        Assert.Equal(0, node.LayoutSize);

        Assert.Equal(1_000_000_000, result.TotalLogicalSize);
        Assert.Equal(0, result.TotalPhysicalSize);
        Assert.Equal(0, result.Root.LayoutSize);
    }

    [Fact]
    public async Task TurningOffAllocatedSizeKeepsIntentionalLogicalSizing()
    {
        using TempTree tree = new(nameof(TurningOffAllocatedSizeKeepsIntentionalLogicalSizing));
        string path = tree.MakeFile("sparse.bin", 10);

        StubProvider provider = new();
        provider.Add(tree.Root, Dir(RootDevice, 1));
        provider.Add(path, Reg(RootDevice, 2, 1_000_000_000, 200));

        ScanResult result = await ScannerWith(provider)
            .ScanAsync(tree.Root, options: DedupeOptions() with { QueryAllocatedSize = false });

        TreemapNode? node = TreeAssert.Find(result.Root, "sparse.bin");
        Assert.NotNull(node);
        Assert.Equal(1_000_000_000, node.LogicalSize);
        Assert.Equal(0, node.PhysicalSize);
        Assert.Equal(1_000_000_000, node.LayoutSize);
    }

    [Fact]
    public async Task UnreadableMetadataIsIncompleteRatherThanFollowed()
    {
        using TempTree tree = new(nameof(UnreadableMetadataIsIncompleteRatherThanFollowed));
        tree.MakeFile("good.bin", 100);
        tree.MakeFile("bad.bin", 200);

        StubProvider provider = new();
        provider.Add(tree.Root, Dir(RootDevice, 1));
        provider.Add(Path.Combine(tree.Root, "good.bin"), Reg(RootDevice, 2, 100, 1));
        // "bad.bin" has no metadata: the scan must not fall back to opening it.

        ScanResult result = await ScannerWith(provider)
            .ScanAsync(tree.Root, options: DedupeOptions());

        Assert.False(result.IsComplete);
        Assert.Equal(100, result.TotalLogicalSize);
        Assert.Equal(1, result.FileCount);
        Assert.Contains(result.Diagnostics, d => d.Severity == ScanDiagnosticSeverity.Error);
    }

    [Fact]
    public async Task StatedLinkIsRecordedButNeverFollowed()
    {
        using TempTree tree = new(nameof(StatedLinkIsRecordedButNeverFollowed));
        string target = tree.MakeFile("target.bin", 5_000);

        StubProvider provider = new();
        provider.Add(tree.Root, Dir(RootDevice, 1));
        // The metadata says link even though a real file sits there: the lstat
        // reading wins over any managed handle, and nothing is opened or read.
        provider.Add(target, Link(RootDevice, 2));

        ScanResult result = await ScannerWith(provider)
            .ScanAsync(tree.Root, options: DedupeOptions());

        Assert.True(result.IsComplete, result.IncompleteReason);

        TreemapNode? link = TreeAssert.Find(result.Root, "target.bin");
        Assert.NotNull(link);
        Assert.Equal(0, link.LogicalSize);
        Assert.Equal(0, link.LayoutSize);
        Assert.Equal(0, result.TotalLogicalSize);
        Assert.Contains(
            result.Diagnostics,
            d => d.Severity == ScanDiagnosticSeverity.Warning && d.Path.Contains("target.bin"));
    }

    [Fact]
    public async Task SpecialFileContributesZeroWithoutReads()
    {
        using TempTree tree = new(nameof(SpecialFileContributesZeroWithoutReads));
        string path = tree.MakeFile("pipe", 100);

        StubProvider provider = new();
        provider.Add(tree.Root, Dir(RootDevice, 1));
        provider.Add(path, Fifo(RootDevice, 2));

        ScanResult result = await ScannerWith(provider)
            .ScanAsync(tree.Root, options: DedupeOptions());

        Assert.True(result.IsComplete, result.IncompleteReason);
        Assert.Equal(0, result.TotalLogicalSize);

        TreemapNode? node = TreeAssert.Find(result.Root, "pipe");
        Assert.NotNull(node);
        Assert.Equal(0, node.LayoutSize);
        Assert.Contains(
            result.Diagnostics,
            d => d.Severity == ScanDiagnosticSeverity.Warning && d.Message.Contains("special"));
    }

    [Fact]
    public async Task RescansDoNotSuppressPreviouslySeenIdentities()
    {
        using TempTree tree = new(nameof(RescansDoNotSuppressPreviouslySeenIdentities));
        tree.MakeFile("a.bin", 100);

        StubProvider provider = new();
        provider.Add(tree.Root, Dir(RootDevice, 1));
        provider.Add(Path.Combine(tree.Root, "a.bin"), Reg(RootDevice, 2, 100, 1));

        FileSystemScanner scanner = ScannerWith(provider);
        ScanResult first = await scanner.ScanAsync(tree.Root, options: DedupeOptions());
        ScanResult second = await scanner.ScanAsync(tree.Root, options: DedupeOptions());

        Assert.Equal(100, first.TotalLogicalSize);
        Assert.Equal(100, second.TotalLogicalSize);
        Assert.Equal(first.FileCount, second.FileCount);
    }

    [Fact]
    public void IdentityDedupedAliasesCountOnceAgainstTheVolumeResidual()
    {
        ScanCollector collector = new(TestOptions.Verbose(), progress: null);
        ScanIdMap ids = new();
        ids.BeginBuild(OperatingSystem.IsWindows() ? @"C:\" : "/");
        collector.AttachIds(ids);

        FileSystemIdentity shared = new(RootDevice, 42);
        Assert.True(collector.TryAdd(
            Path.Combine("one", "shared.bin"), NodeKind.File, 5_000, 5_000, null, fileIdentity: shared));
        Assert.True(collector.TryAdd(
            Path.Combine("two", "shared.bin"), NodeKind.File, 5_000, 5_000, null, fileIdentity: shared));

        Assert.Equal(5_000, collector.LogicalBytes);
        Assert.Equal(5_000, collector.RepresentedBytes);
        Assert.Equal(2, collector.FileCount);
        Assert.Equal(1, collector.HardLinkedFileCount);
        Assert.Equal(1, collector.DedupedAliasCount);

        // Used is 7000 and the two names represent 5000, so 2000 is unaccounted for -
        // the legacy per-link double count would have clamped this residual to zero.
        Assert.Equal(2_000, VolumeSpace.UnknownResidual(10_000, 3_000, collector.RepresentedBytes));
    }

    /// <summary>
    /// Workers racing the same object must charge it exactly once. The collector gate
    /// serialises the claim, so the first emission wins no matter the interleaving.
    /// </summary>
    [Fact]
    public void ConcurrentDuplicateIdentitiesContributeOnce()
    {
        ScanCollector collector = new(ScanOptions.Default, progress: null);
        ScanIdMap ids = new();
        ids.BeginBuild("/root");
        collector.AttachIds(ids);

        FileSystemIdentity shared = new(RootDevice, 42);
        Parallel.For(0, 16, i =>
        {
            Assert.True(collector.TryAdd(
                $"f{i}.bin", NodeKind.File, 1_000, 4_096, null, fileIdentity: shared));
        });

        Assert.Equal(1_000, collector.LogicalBytes);
        Assert.Equal(4_096, collector.PhysicalBytes);
        Assert.Equal(4_096, collector.RepresentedBytes);
        Assert.Equal(16, collector.FileCount);
        Assert.Equal(15, collector.HardLinkedFileCount);
        Assert.Equal(15, collector.DedupedAliasCount);
        Assert.Equal(16, collector.Entries.Count);
    }

    [Fact]
    public void UnattachedDuplicateIdentitiesKeepVisibleZeroPlaceholders()
    {
        ScanCollector collector = new(ScanOptions.Default, progress: null);
        FileSystemIdentity shared = new(RootDevice, 42);

        Assert.True(collector.TryAdd(
            Path.Combine("a", "shared.bin"), NodeKind.File, 500, 500, null, fileIdentity: shared));
        Assert.True(collector.TryAdd(
            Path.Combine("b", "shared.bin"), NodeKind.File, 500, 500, null, fileIdentity: shared));

        Assert.Equal(500, collector.LogicalBytes);
        Assert.Equal(500, collector.RepresentedBytes);
        Assert.Equal(2, collector.FileCount);
        Assert.Equal(1, collector.DedupedAliasCount);
        Assert.Equal(2, collector.Entries.Count);
        Assert.Equal(0, collector.Entries[1].LogicalSize);
        Assert.Equal((long?)0, collector.Entries[1].LayoutWeight);
    }

    [Fact]
    public async Task ExplicitWeightsAgreeBetweenTotalsAndTree()
    {
        ScriptedBackend backend = new(ScanBackend.Portable);
        backend.Entries.Add(new ScanEntry("a.bin", NodeKind.File, 1_000, 4_096, null));
        backend.Entries.Add(new ScanEntry("sparse.bin", NodeKind.File, 1_000_000_000, 0, null, 0));

        ScanResult result = await new FileSystemScanner(backend, null)
            .ScanAsync(Path.GetTempPath(), options: TestOptions.Verbose());

        Assert.True(result.IsComplete, result.IncompleteReason);
        Assert.Equal(1_000_001_000, result.TotalLogicalSize);
        Assert.Equal(4_096, result.TotalPhysicalSize);
        Assert.Equal(4_096, result.Root.LayoutSize);

        TreemapNode? sparse = TreeAssert.Find(result.Root, "sparse.bin");
        Assert.NotNull(sparse);
        Assert.Equal(0, sparse.LayoutSize);
        Assert.Equal(1_000_000_000, sparse.LogicalSize);
    }

    /// <summary>
    /// Strict root policy: requesting identity without a reader fails instead of silently
    /// counting twice. No legacy fallback, no warning that pretends the policy ran.
    /// </summary>
    [Fact]
    public async Task NativePolicyWithoutProviderFailsInsteadOfDegrading()
    {
        using TempTree tree = new(nameof(NativePolicyWithoutProviderFailsInsteadOfDegrading));
        tree.MakeFile("a.bin", 10);

        FileSystemScanner scanner = new(null, null, null, metadataProvider: null);
        ScanOptions options = TestOptions.Verbose() with
        {
            DeduplicateFileSystemObjects = true,
            StayOnFileSystem = true,
        };

        await Assert.ThrowsAsync<NotSupportedException>(
            () => scanner.ScanAsync(tree.Root, options: options));
    }

    /// <summary>
    /// Strict root policy: when the root's own metadata will not read, the scan fails
    /// before any enumeration starts, so no partial overcount is produced and no policy
    /// is falsely claimed.
    /// </summary>
    [Fact]
    public async Task NativePolicyRootFailureStartsNoEnumeration()
    {
        using TempTree tree = new(nameof(NativePolicyRootFailureStartsNoEnumeration));
        tree.MakeFile("a.bin", 10);
        tree.MakeFile("b.bin", 10);

        CountingProvider provider = new();
        // Root has no metadata: every other path would answer, but the scan must never ask.
        provider.Add(Path.Combine(tree.Root, "a.bin"), Reg(RootDevice, 2, 10, 1));
        provider.Add(Path.Combine(tree.Root, "b.bin"), Reg(RootDevice, 3, 10, 1));

        FileSystemScanner scanner = ScannerWith(provider);
        ScanOptions options = TestOptions.Verbose() with
        {
            DeduplicateFileSystemObjects = true,
            StayOnFileSystem = true,
        };

        IOException failure = await Assert.ThrowsAsync<IOException>(
            () => scanner.ScanAsync(tree.Root, options: options));

        Assert.Contains("could not be read", failure.Message, StringComparison.Ordinal);
        // Only the root was ever asked about: no directory was opened, no entry stated.
        Assert.Equal([ScanPath.Normalize(tree.Root)], provider.Requested);
    }

    /// <summary>
    /// Stay-on-filesystem applies to regular files too: a file reporting another device
    /// keeps its visible zero placeholder but contributes nothing, and the bounded summary
    /// says other filesystems were left out. The explicitly selected external root's own
    /// device still scans (covered elsewhere); this proves a foreign file below a local
    /// root is not charged.
    /// </summary>
    [Fact]
    public async Task CrossDeviceRegularFileContributesZero()
    {
        using TempTree tree = new(nameof(CrossDeviceRegularFileContributesZero));
        tree.MakeFile("local.bin", 100);
        tree.MakeFile("foreign.bin", 5_000);

        StubProvider provider = new();
        provider.Add(tree.Root, Dir(RootDevice, 1));
        provider.Add(Path.Combine(tree.Root, "local.bin"), Reg(RootDevice, 2, 100, 1));
        // Same parent directory, but the file itself reports another device.
        provider.Add(Path.Combine(tree.Root, "foreign.bin"), Reg(9, 3, 5_000, 10));

        ScanResult result = await ScannerWith(provider)
            .ScanAsync(tree.Root, options: TestOptions.Verbose() with { StayOnFileSystem = true });

        Assert.True(result.IsComplete, result.IncompleteReason);
        Assert.Equal(100, result.TotalLogicalSize);
        Assert.Equal(2, result.FileCount);

        TreemapNode? foreign = TreeAssert.Find(result.Root, "foreign.bin");
        Assert.NotNull(foreign);
        Assert.Equal(0, foreign.LogicalSize);
        Assert.Equal(0, foreign.LayoutSize);

        Assert.Contains(
            result.Diagnostics,
            d => d.Severity == ScanDiagnosticSeverity.Warning && d.Message.Contains("other filesystems"));
    }

    /// <summary>
    /// Queued directory revalidation: a directory that reads as a folder when its parent
    /// is listed but as a symlink when its own turn arrives is refused without following
    /// the replacement. Deterministic via a call-counting reader and single-threaded walk.
    /// </summary>
    [Fact]
    public async Task QueuedDirectoryReplacedBySymlinkIsRefused()
    {
        using TempTree tree = new(nameof(QueuedDirectoryReplacedBySymlinkIsRefused));
        string sub = tree.MakeDirectory("sub");
        tree.MakeFile(Path.Combine("sub", "inner.bin"), 1_000);

        FlappingProvider provider = new(tree.Root, sub);
        ScanOptions options = TestOptions.Verbose() with
        {
            MaxParallelism = 1,
            DeduplicateFileSystemObjects = true,
        };

        ScanResult result = await ScannerWith(provider)
            .ScanAsync(tree.Root, options: options);

        // The folder placeholder stays, but nothing under it was walked or charged.
        Assert.Equal(0, result.TotalLogicalSize);
        Assert.Equal(0, result.FileCount);
        TreemapNode? folder = TreeAssert.Find(result.Root, "sub");
        Assert.NotNull(folder);
        Assert.Empty(folder.Children);
        Assert.Contains(
            result.Diagnostics,
            d => d.Message.Contains("not followed", StringComparison.OrdinalIgnoreCase)
                || d.Message.Contains("changed kind")
                || d.Message.Contains("changed while"));
    }

    /// <summary>
    /// Queued directory revalidation: a directory whose identity moves between queue and
    /// dequeue is refused. The new identity is never claimed, so a later scan still sees it.
    /// </summary>
    [Fact]
    public async Task QueuedDirectoryWithChangedIdentityIsRefused()
    {
        using TempTree tree = new(nameof(QueuedDirectoryWithChangedIdentityIsRefused));
        string sub = tree.MakeDirectory("sub");
        tree.MakeFile(Path.Combine("sub", "inner.bin"), 1_000);

        IdentityMovingProvider provider = new(tree.Root, sub);
        ScanOptions options = TestOptions.Verbose() with
        {
            MaxParallelism = 1,
            DeduplicateFileSystemObjects = true,
        };

        ScanResult result = await ScannerWith(provider)
            .ScanAsync(tree.Root, options: options);

        Assert.Equal(0, result.TotalLogicalSize);
        TreemapNode? folder = TreeAssert.Find(result.Root, "sub");
        Assert.NotNull(folder);
        Assert.Empty(folder.Children);
        Assert.Contains(
            result.Diagnostics,
            d => d.Message.Contains("changed while"));
    }

    /// <summary>
    /// Identity memory is charged: two different objects need two identity reservations,
    /// while a duplicate alias needs none. Unattached collectors make the arithmetic exact.
    /// </summary>
    [Fact]
    public void IdentityReservationsAreChargedButDuplicatesAreFree()
    {
        long fileCost = ScanMemoryBudget.EstimateFile("a.bin".Length);
        long identityCost = ScanMemoryBudget.EstimateIdentity();
        // Exactly enough for one new file plus one duplicate alias, but not for two news.
        long budget = fileCost + identityCost + fileCost;

        ScanOptions options = ScanOptions.Default with { MemoryBudgetBytes = budget };

        ScanCollector first = new(options, progress: null);
        FileSystemIdentity shared = new(RootDevice, 42);
        Assert.True(first.TryAdd("a.bin", NodeKind.File, 100, 100, null, fileIdentity: shared));
        Assert.True(first.TryAdd("b.bin", NodeKind.File, 100, 100, null, fileIdentity: shared));
        Assert.Equal(1, first.DedupedAliasCount);

        ScanCollector second = new(options, progress: null);
        FileSystemIdentity other = new(RootDevice, 43);
        Assert.True(second.TryAdd("a.bin", NodeKind.File, 100, 100, null, fileIdentity: shared));
        Assert.False(second.TryAdd("b.bin", NodeKind.File, 100, 100, null, fileIdentity: other));
        Assert.True(second.ShouldStop());
    }

    /// <summary>
    /// A rejected entry never retains an uncharged identity: the failed claim leaves no
    /// membership behind, so an identical later emission on a fresh collector still counts
    /// as new rather than as a deduped alias.
    /// </summary>
    [Fact]
    public void RejectedEntryRetainsNoIdentity()
    {
        ScanOptions tiny = ScanOptions.Default with { MemoryBudgetBytes = 1 };
        ScanCollector starved = new(tiny, progress: null);
        FileSystemIdentity identity = new(RootDevice, 42);

        Assert.False(starved.TryAdd("a.bin", NodeKind.File, 100, 100, null, fileIdentity: identity));
        Assert.Equal(0, starved.DedupedAliasCount);

        ScanCollector fresh = new(ScanOptions.Default, progress: null);
        Assert.True(fresh.TryAdd("a.bin", NodeKind.File, 100, 100, null, fileIdentity: identity));
        Assert.Equal(0, fresh.DedupedAliasCount);
        Assert.True(fresh.TryAdd("b.bin", NodeKind.File, 100, 100, null, fileIdentity: identity));
        Assert.Equal(1, fresh.DedupedAliasCount);
    }

    /// <summary>
    /// Directory identity claims reserve memory too: a duplicate costs nothing, but an
    /// explicit budget refuses a genuinely new directory once the allowance is spent.
    /// </summary>
    [Fact]
    public void DirectoryClaimsAreChargedButDuplicatesAreFree()
    {
        ScanOptions options = ScanOptions.Default with
        {
            MemoryBudgetBytes = ScanMemoryBudget.EstimateIdentity(),
        };

        ScanCollector collector = new(options, progress: null);
        FileSystemIdentity first = new(RootDevice, 1);
        Assert.True(collector.TryClaimDirectory(first));
        // Duplicate: no growth, no charge, still false-as-duplicate.
        Assert.False(collector.TryClaimDirectory(first));
        // New identity with no budget left: refused like a duplicate, and the walk stops.
        Assert.False(collector.TryClaimDirectory(new FileSystemIdentity(RootDevice, 2)));
        Assert.True(collector.ShouldStop());
    }

    /// <summary>
    /// Progress carries both bases: the apparent sum stays available while the represented
    /// (layout-weight) sum rides alongside, so a sparse-heavy walk never reports apparent
    /// bytes as disk usage.
    /// </summary>
    [Fact]
    public void ProgressReportsBothApparentAndRepresentedBases()
    {
        RecordingProgress progress = new();
        ScanCollector collector = new(TestOptions.Verbose(), progress);
        ScanIdMap ids = new();
        ids.BeginBuild("/root");
        collector.AttachIds(ids);

        Assert.True(collector.TryAdd(
            "sparse.bin", NodeKind.File, 1_000_000_000, 0, null, layoutWeight: 0));
        collector.Report(ScanPhase.Enumerating, "sparse.bin", force: true);

        Assert.Single(progress.Ticks);
        ScanProgress tick = progress.Ticks[0];
        Assert.Equal(1_000_000_000, tick.BytesScanned);
        Assert.NotNull(tick.RepresentedBytesScanned);
        Assert.Equal(0, tick.RepresentedBytesScanned);
    }

    /// <summary>Counts metadata requests per normalized path, in order.</summary>
    private sealed class CountingProvider : IFileMetadataProvider
    {
        private readonly Dictionary<string, FileMetadata> _map = new(StringComparer.Ordinal);

        public List<string> Requested { get; } = [];

        public void Add(string path, FileMetadata metadata)
            => _map[ScanPath.Normalize(path)] = metadata;

        public bool TryGetMetadata(string path, out FileMetadata metadata)
        {
            string full = ScanPath.Normalize(path);
            Requested.Add(full);
            return _map.TryGetValue(full, out metadata);
        }
    }

    /// <summary>
    /// Answers a real folder at the parent listing, then a symlink for the same queued
    /// path on revalidation. The on-disk tree still holds a real directory; only the
    /// native answers flap, so no links are created.
    /// </summary>
    private sealed class FlappingProvider : IFileMetadataProvider
    {
        private readonly string _root;
        private readonly string _sub;
        private int _subCalls;

        public FlappingProvider(string root, string sub)
        {
            _root = ScanPath.Normalize(root);
            _sub = ScanPath.Normalize(sub);
        }

        public bool TryGetMetadata(string path, out FileMetadata metadata)
        {
            string full = ScanPath.Normalize(path);
            if (string.Equals(full, _root, StringComparison.Ordinal))
            {
                metadata = Dir(RootDevice, 1);
                return true;
            }

            if (string.Equals(full, _sub, StringComparison.Ordinal))
            {
                int call = System.Threading.Interlocked.Increment(ref _subCalls);
                if (call == 1)
                {
                    metadata = Dir(RootDevice, 100);
                    return true;
                }

                metadata = Link(RootDevice, 900);
                return true;
            }

            metadata = default;
            return false;
        }
    }

    /// <summary>Same folder identity at listing time, a different folder identity on revalidation.</summary>
    private sealed class IdentityMovingProvider : IFileMetadataProvider
    {
        private readonly string _root;
        private readonly string _sub;
        private int _subCalls;

        public IdentityMovingProvider(string root, string sub)
        {
            _root = ScanPath.Normalize(root);
            _sub = ScanPath.Normalize(sub);
        }

        public bool TryGetMetadata(string path, out FileMetadata metadata)
        {
            string full = ScanPath.Normalize(path);
            if (string.Equals(full, _root, StringComparison.Ordinal))
            {
                metadata = Dir(RootDevice, 1);
                return true;
            }

            if (string.Equals(full, _sub, StringComparison.Ordinal))
            {
                int call = System.Threading.Interlocked.Increment(ref _subCalls);
                metadata = Dir(RootDevice, call == 1 ? 100UL : 101UL);
                return true;
            }

            metadata = default;
            return false;
        }
    }
}
