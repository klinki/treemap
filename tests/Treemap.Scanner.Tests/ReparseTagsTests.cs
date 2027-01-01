using Treemap.Scanning.Windows;
using Xunit;

namespace Treemap.Scanner.Tests;

public class ReparseTagsTests
{
    [Theory]
    [InlineData(0x8000_0017U, true)] // Compressed by Windows.
    [InlineData(0x9000_001AU, true)] // Cloud, no provider flags.
    [InlineData(0x9000_701AU, true)] // A OneDrive root.
    [InlineData(0x9000_E01AU, true)] // A OneDrive folder.
    [InlineData(0xA000_000CU, false)] // Symbolic link.
    [InlineData(0xA000_0003U, false)] // Junction or mount point.
    [InlineData(0x8000_0018U, false)] // Container layer folder.
    [InlineData(0x9000_1018U, false)] // Container layer placeholder.
    [InlineData(0x8000_001BU, false)] // Store app alias.
    [InlineData(0U, false)]
    public void OnlyCompressedAndCloudEntriesHoldTheirOwnContent(uint tag, bool expected)
        => Assert.Equal(expected, ReparseTags.HoldsContent(tag));

    [Fact]
    public void AnOrdinaryFileAndAMissingOneHaveNoTag()
    {
        using TempTree tree = new(nameof(AnOrdinaryFileAndAMissingOneHaveNoTag));
        tree.MakeFile("plain.txt", 8);

        Assert.Null(ReparseTags.Read(Path.Combine(tree.Root, "plain.txt")));
        Assert.Null(ReparseTags.Read(Path.Combine(tree.Root, "missing.txt")));
    }
}
