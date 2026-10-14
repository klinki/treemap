using System.Runtime.InteropServices;
using Treemap;
using Treemap.Scanning;
using Xunit;

namespace Treemap.Scanner.Tests;

/// <summary>A fact that only makes sense where the macOS lstat binding loads.</summary>
public sealed class MacOnlyFactAttribute : FactAttribute
{
    public MacOnlyFactAttribute()
    {
        if (!OperatingSystem.IsMacOS())
        {
            Skip = "macOS-only lstat binding.";
        }
    }
}

/// <summary>
/// The live macOS binding: struct layout, no-follow semantics and the end-to-end
/// miniature of the whole-drive repro (two names, one object, counted once). The
/// identity-policy logic itself is covered everywhere by <see cref="FileIdentityDedupeTests"/>
/// through a scripted reader; these tests prove the native side answers truthfully.
/// No firmlinks or system mounts are created here.
/// </summary>
public class MacLstatTests
{
    [DllImport("libc", EntryPoint = "link", SetLastError = true)]
    private static extern int CreateHardLink(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string existing,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string created);

    [MacOnlyFact]
    public void NativeStructSizeMatchesTheSdkLayout()
    {
        Assert.Equal(144, MacLstatMetadataProvider.NativeStructSize);
    }

    [MacOnlyFact]
    public void RealFileMetadataMatchesManagedLengths()
    {
        using TempTree tree = new(nameof(RealFileMetadataMatchesManagedLengths));
        string path = tree.MakeFile("real.bin", 12_345);

        Assert.True(
            MacLstatMetadataProvider.Instance.TryGetMetadata(path, out FileMetadata meta),
            "lstat must answer for an ordinary file");

        Assert.Equal(new FileInfo(path).Length, meta.Size);
        Assert.True(meta.IsRegularFile);
        Assert.False(meta.IsDirectory);
        Assert.False(meta.IsSymbolicLink);
        Assert.False(meta.IsSpecial);
        Assert.NotEqual(0UL, meta.Inode);
        Assert.NotEqual(0, meta.Device);
        Assert.True(meta.Blocks >= 0);
        Assert.True(meta.AllocatedBytes >= 0);
        Assert.True(meta.ModificationTime > DateTimeOffset.UtcNow.AddDays(-1));
    }

    [MacOnlyFact]
    public void LstatDoesNotFollowSymlinks()
    {
        using TempTree tree = new(nameof(LstatDoesNotFollowSymlinks));
        string target = tree.MakeFile("target.bin", 100);
        string link = Path.Combine(tree.Root, "shortcut");

        File.CreateSymbolicLink(link, target);

        Assert.True(
            MacLstatMetadataProvider.Instance.TryGetMetadata(link, out FileMetadata meta),
            "lstat must answer for a symlink");

        Assert.True(meta.IsSymbolicLink);
        Assert.False(meta.IsRegularFile);
    }

    [MacOnlyFact]
    public void AllocatedSizeReadsThroughLstat()
    {
        using TempTree tree = new(nameof(AllocatedSizeReadsThroughLstat));
        string path = tree.MakeFile("sized.bin", 4_096);

        long allocated = AllocatedSize.Read(path, out bool available);

        Assert.True(available, "allocation must be available on macOS");
        Assert.True(allocated >= 0);
        Assert.True(
            MacLstatMetadataProvider.Instance.TryGetMetadata(path, out FileMetadata meta));
        Assert.Equal(meta.AllocatedBytes, allocated);
    }

    /// <summary>
    /// The whole-drive repro in miniature: two hard-linked names share one identity,
    /// and a deduplicating scan charges the bytes once while keeping both names.
    /// </summary>
    [MacOnlyFact]
    public async Task HardlinkedNamesShareIdentityAndCountOnce()
    {
        using TempTree tree = new(nameof(HardlinkedNamesShareIdentityAndCountOnce));
        string first = tree.MakeFile(Path.Combine("one", "shared.bin"), 500);
        string secondDir = tree.MakeDirectory("two");
        string second = Path.Combine(secondDir, "shared.bin");

        Assert.Equal(0, CreateHardLink(first, second));

        Assert.True(MacLstatMetadataProvider.Instance.TryGetMetadata(first, out FileMetadata a));
        Assert.True(MacLstatMetadataProvider.Instance.TryGetMetadata(second, out FileMetadata b));
        Assert.Equal(a.Device, b.Device);
        Assert.Equal(a.Inode, b.Inode);

        ScanResult result = await new FileSystemScanner(null, null, null, MacLstatMetadataProvider.Instance)
            .ScanAsync(tree.Root, options: TestOptions.Verbose() with
            {
                DeduplicateFileSystemObjects = true,
            });

        Assert.True(result.IsComplete, result.IncompleteReason);
        Assert.Equal(500, result.TotalLogicalSize);
        Assert.Equal(2, result.FileCount);
        Assert.Equal(1, result.HardLinkedFileCount);
        Assert.NotNull(TreeAssert.Find(result.Root, "one", "shared.bin"));
        Assert.NotNull(TreeAssert.Find(result.Root, "two", "shared.bin"));
    }

    [MacOnlyFact]
    public async Task LegacyWalkIsUnchangedWhenPolicyIsOff()
    {
        using TempTree tree = new(nameof(LegacyWalkIsUnchangedWhenPolicyIsOff));
        string first = tree.MakeFile(Path.Combine("one", "shared.bin"), 500);
        string second = Path.Combine(tree.MakeDirectory("two"), "shared.bin");

        Assert.Equal(0, CreateHardLink(first, second));

        // Default options: no identity policy, so the legacy per-name contract holds
        // even though the platform could answer identities.
        ScanResult result = await new FileSystemScanner()
            .ScanAsync(tree.Root, options: TestOptions.Verbose());

        Assert.True(result.IsComplete, result.IncompleteReason);
        Assert.Equal(1_000, result.TotalLogicalSize);
        Assert.Equal(0, result.HardLinkedFileCount);
    }
}
