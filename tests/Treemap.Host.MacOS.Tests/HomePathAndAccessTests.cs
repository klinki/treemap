using Treemap.Scanning;
using Xunit;

namespace Treemap.Host.MacOS.Tests;

/// <summary>Path-field home expansion and the Full Disk Access hint's inputs.</summary>
public sealed class HomePathAndAccessTests
{
    private static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    private static ScanResult Result(string root, params ScanDiagnostic[] diagnostics) => new()
    {
        RootPath = root,
        Root = TreemapNode.Create(1, "root", NodeKind.Folder, 0, 0),
        Backend = ScanBackend.Portable,
        IsComplete = diagnostics.Length == 0,
        Diagnostics = diagnostics,
    };

    [Fact]
    public void LeadingTildeExpandsToHome()
    {
        Assert.Equal(Home, ScanCoordinator.ExpandHome("~"));
        Assert.Equal(Path.Join(Home, "Downloads"), ScanCoordinator.ExpandHome("~/Downloads"));
    }

    [Theory]
    [InlineData("/tmp/~")]
    [InlineData("/tmp/~/a")]
    [InlineData("~someone/a")]
    [InlineData("~backup")]
    [InlineData(" ~/a")]
    [InlineData("/")]
    public void OtherPathsAreUnchanged(string path)
        => Assert.Equal(path, ScanCoordinator.ExpandHome(path));

    [Fact]
    public async Task StartScanPassesTheExpandedPathToTheScanner()
    {
        string? scanned = null;
        using ScanCoordinator coordinator = new((root, _, _, _, _) =>
        {
            scanned = root;
            return Task.FromResult(Result(root));
        });

        coordinator.StartScan("~/Downloads");
        if (coordinator.ActiveScanTask is { } scan)
        {
            await scan.WaitAsync(TimeSpan.FromSeconds(10));
        }

        Assert.Equal(Path.Join(Home, "Downloads"), scanned);
    }

    [Theory]
    [InlineData(ScanDiagnosticSeverity.Error, true)]
    [InlineData(ScanDiagnosticSeverity.Warning, false)]
    public async Task OnlyErrorsCountAsUnreadableAndTheFlagSurvivesTheIdleState(
        ScanDiagnosticSeverity severity, bool expected)
    {
        using ScanCoordinator coordinator = new((root, _, _, _, _) =>
            Task.FromResult(Result(root, new ScanDiagnostic(severity, "/x", "reason"))));

        coordinator.StartScan("/x");
        if (coordinator.ActiveScanTask is { } scan)
        {
            await scan.WaitAsync(TimeSpan.FromSeconds(10));
        }

        Assert.False(coordinator.CurrentState.IsScanning);
        Assert.Equal(expected, coordinator.CurrentState.HasUnreadableEntries);
    }

    [Fact]
    public void AccessIsMissingOnlyWhenTheProbeIsRefused()
    {
        string path = Path.GetTempFileName();
        try
        {
            Assert.False(FullDiskAccess.IsMissing(path));
            Assert.False(FullDiskAccess.IsMissing(path + ".absent"));

            // Root ignores permission bits, so the refusal cannot be staged there.
            if (!OperatingSystem.IsWindows() && Environment.UserName != "root")
            {
                File.SetUnixFileMode(path, UnixFileMode.None);
                Assert.True(FullDiskAccess.IsMissing(path));
            }
        }
        finally
        {
            File.Delete(path);
        }
    }
}
