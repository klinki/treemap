using Treemap;
using Treemap.Scanning;
using Xunit;

namespace Treemap.Scanner.Tests;

/// <summary>
/// The identity map spills to a disk log past a small threshold in these tests, so the
/// reuse, forget, abort and aliasing contracts are exercised on the disk index rather
/// than the dictionaries. Production behaviour is identical; only the threshold moves.
/// </summary>
public class ScanDiskIdentityTests
{
    private static string FakeRoot(string name)
        => Path.Combine(Path.GetTempPath(), "treemap-diskid-" + name + "-" + Guid.NewGuid().ToString("N")[..8]);

    private static ScanIdMap SpillingMap()
        => new() { SpillThreshold = 4 };

    [Fact]
    public void SpilledMapReusesIdsAcrossCommittedBuilds()
    {
        string root = FakeRoot(nameof(SpilledMapReusesIdsAcrossCommittedBuilds));
        ScanIdMap map = SpillingMap();

        map.BeginBuild(root);
        int[] first = new int[10];
        for (int i = 0; i < first.Length; i++)
        {
            first[i] = map.ReserveRelative($"f{i:D3}.bin");
        }

        map.Commit();

        map.BeginBuild(root);
        for (int i = 0; i < first.Length; i++)
        {
            Assert.Equal(first[i], map.ReserveRelative($"f{i:D3}.bin"));
        }

        map.Commit();
    }

    [Fact]
    public void SpilledMapForgetsPathsMissingFromTheNextTree()
    {
        string root = FakeRoot(nameof(SpilledMapForgetsPathsMissingFromTheNextTree));
        ScanIdMap map = SpillingMap();

        map.BeginBuild(root);
        int kept = map.ReserveRelative("kept.bin");
        for (int i = 0; i < 10; i++)
        {
            map.ReserveRelative($"gone{i:D3}.bin");
        }

        map.Commit();

        map.BeginBuild(root);
        Assert.Equal(kept, map.ReserveRelative("kept.bin"));
        map.Commit();

        // "gone" paths were forgotten with the old tree: they mint fresh ids now.
        map.BeginBuild(root);
        map.ReserveRelative("kept.bin");
        int brandNew = map.ReserveRelative("gone000.bin");
        Assert.NotEqual(kept, brandNew);
        Assert.True(brandNew > kept);
    }

    [Fact]
    public void SpilledMapAbortsWithoutPromoting()
    {
        string root = FakeRoot(nameof(SpilledMapAbortsWithoutPromoting));
        ScanIdMap map = SpillingMap();

        map.BeginBuild(root);
        int original = map.ReserveRelative("alpha.bin");
        for (int i = 0; i < 10; i++)
        {
            map.ReserveRelative($"pad{i:D3}.bin");
        }

        map.Commit();

        map.BeginBuild(root);
        map.ReserveRelative("half-read.bin");
        map.Abort();

        map.BeginBuild(root);
        Assert.Equal(original, map.ReserveRelative("alpha.bin"));
    }

    [Fact]
    public void SpilledMapKeepsRootsApart()
    {
        string rootA = FakeRoot(nameof(SpilledMapKeepsRootsApart) + "-A");
        string rootB = FakeRoot(nameof(SpilledMapKeepsRootsApart) + "-B");
        ScanIdMap map = SpillingMap();

        map.BeginBuild(rootA);
        int idA = map.ReserveRelative("common.bin");
        for (int i = 0; i < 10; i++)
        {
            map.ReserveRelative($"pad{i:D3}.bin");
        }

        map.Commit();

        map.BeginBuild(rootB);
        Assert.NotEqual(idA, map.ReserveRelative("common.bin"));
    }

    [Fact]
    public void SpilledTrackedReservationsReportDuplicatesWithRows()
    {
        string root = FakeRoot(nameof(SpilledTrackedReservationsReportDuplicatesWithRows));
        ScanIdMap map = SpillingMap();

        map.BeginBuild(root);
        (int id, bool dup) = map.ReserveRelativeTracked("dup.bin");
        Assert.False(dup);
        map.NoteRow("dup.bin", 41);

        (int same, bool redup) = map.ReserveRelativeTracked("dup.bin");
        Assert.True(redup);
        Assert.Equal(id, same);
    }

    [Fact]
    public void DiskIndexRoundTripsRecordsWithExactVerification()
    {
        using DiskIdentityIndex index = DiskIdentityIndex.Create();
        int next = ScanIdMap.RootId + 1;
        int Mint() => next++;

        int first = index.Reserve(DiskIdentityIndex.FoldKey("a/b.bin"), Mint, reuseCommitted: true);
        int second = index.Reserve(DiskIdentityIndex.FoldKey("a/c.bin"), Mint, reuseCommitted: true);
        Assert.NotEqual(first, second);
        Assert.Equal(first, index.Reserve(DiskIdentityIndex.FoldKey("a/b.bin"), Mint, reuseCommitted: true));

        index.Commit();
        Assert.Equal(first, index.Reserve(DiskIdentityIndex.FoldKey("a/b.bin"), Mint, reuseCommitted: true));

        // A different root never reuses.
        Assert.NotEqual(first, index.Reserve(DiskIdentityIndex.FoldKey("a/b.bin"), Mint, reuseCommitted: false));

        index.ClearPending();
        index.Dispose();
    }

    [Fact]
    public void DiskIndexDisposeIsIdempotentAndCloses()
    {
        DiskIdentityIndex index = DiskIdentityIndex.Create();
        int next = ScanIdMap.RootId + 1;
        index.Reserve("some.bin", () => next++, reuseCommitted: true);

        index.Dispose();
        Assert.Throws<ObjectDisposedException>(() => index.Reserve("other.bin", () => next++, reuseCommitted: true));
        index.Dispose();
    }

    [WindowsOnlyFact]
    public void SpilledMapFoldsSeparatorAndCaseAliases()
    {
        string root = FakeRoot(nameof(SpilledMapFoldsSeparatorAndCaseAliases));
        ScanIdMap map = SpillingMap();

        map.BeginBuild(root);
        int first = map.ReserveRelative("a/b.bin");
        for (int i = 0; i < 10; i++)
        {
            map.ReserveRelative($"pad{i:D3}.bin");
        }

        map.Commit();

        map.BeginBuild(root);
        Assert.Equal(first, map.ReserveRelative("a\\b.bin"));
        Assert.Equal(first, map.ReserveRelative("A\\B.BIN"));
        map.Commit();
    }

    [UnixOnlyFact]
    public void SpilledMapKeepsBackslashInUnixNames()
    {
        string root = FakeRoot(nameof(SpilledMapKeepsBackslashInUnixNames));
        ScanIdMap map = SpillingMap();

        map.BeginBuild(root);
        int first = map.ReserveRelative("weird\\name.txt");
        for (int i = 0; i < 10; i++)
        {
            map.ReserveRelative($"pad{i:D3}.bin");
        }

        map.Commit();

        map.BeginBuild(root);
        Assert.Equal(first, map.ReserveRelative("weird\\name.txt"));
    }
}
