using Treemap.Scanning;
using Xunit;

namespace Treemap.Scanner.Tests;

/// <summary>Wording and percentages shared by both desktop hosts.</summary>
public sealed class ScanStatusTextTests
{
    [Theory]
    [InlineData(ScanPhase.Enumerating, null, null)]
    [InlineData(ScanPhase.Enumerating, -5, 0)]
    [InlineData(ScanPhase.Enumerating, 42, 42)]
    [InlineData(ScanPhase.Publishing, 100, 99)]
    [InlineData(ScanPhase.Finished, 100, 100)]
    public void PercentStaysBelowFullUntilFinished(ScanPhase phase, int? reported, int? shown)
        => Assert.Equal(shown, ScanStatusText.DisplayPercent(
            new ScanProgress(phase, null, 0, 0) { PercentComplete = reported }));

    [Fact]
    public void BackendNamesAnAbandonedOne()
    {
        Assert.Equal("Backend: portable", ScanStatusText.Backend(ScanBackend.Portable, null));
        Assert.Equal(
            "Backend: portable (fell back from NTFS MFT)",
            ScanStatusText.Backend(ScanBackend.Portable, ScanBackend.NtfsMft));
    }

    [Fact]
    public void FinishedReportsEveryProblemInOrder()
    {
        ScanResult result = new()
        {
            RootPath = "/x",
            Root = TreemapNode.Create(1, "x", NodeKind.Folder, 0, 0),
            Backend = ScanBackend.Portable,
            FallbackReason = "slow",
            IncompleteReason = "denied",
            FileCount = 2,
            DirectoryCount = 1,
            SuppressedDiagnostics = 3,
            Duration = TimeSpan.FromSeconds(2),
            Diagnostics =
            [
                new ScanDiagnostic(ScanDiagnosticSeverity.Error, "/x/a", "denied"),
                new ScanDiagnostic(ScanDiagnosticSeverity.Warning, "/x/b", "a link"),
            ],
        };

        string start = $"Finished in {2.0:F1}s - 2 files, 1 folders, 5 KB. Fell back: slow 1 entry could not be read.";
        const string end = " 3 further problems not listed. Incomplete: denied.";
        Assert.Equal(start + end, ScanStatusText.Finished(result, ", 5 KB."));
        Assert.Equal(
            start + " 1 scanner warning: a link" + end,
            ScanStatusText.Finished(result, ", 5 KB.", includeWarnings: true));
    }
}
