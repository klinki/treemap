using Treemap.Scanning;
using Xunit;

namespace Treemap.Host.MacOS.Tests;

/// <summary>
/// Accounting presentation for <see cref="ScanCoordinator"/>: the Mac host scans with
/// identity deduplication on its own filesystem, and the status line must label the
/// apparent and allocated totals separately without presenting the per-file allocated
/// sum as exclusive container usage.
/// </summary>
public sealed class ScanCoordinatorAccountingTests
{
    private static ScanResult SuccessResult(string rootPath, long logical = 7_000, long physical = 5_120)
        => new()
        {
            RootPath = rootPath,
            Root = TreemapNode.Create(1, "root", NodeKind.Folder, logical, physical),
            Backend = ScanBackend.Portable,
            IsComplete = true,
            FileCount = 3,
            DirectoryCount = 1,
            TotalLogicalSize = logical,
            TotalPhysicalSize = physical,
            Duration = TimeSpan.FromSeconds(1.5),
        };

    [Fact]
    public async Task DefaultOptionsEnableMacIdentityPolicy()
    {
        ScanOptions? seen = null;
        using var coordinator = new ScanCoordinator(
            (root, publisher, options, progress, ct) =>
            {
                seen = options;
                return Task.FromResult(SuccessResult(root));
            });

        coordinator.StartScan("/Users/test/Music");
        Task? task = coordinator.ActiveScanTask;
        Assert.NotNull(task);
        await task!;

        Assert.NotNull(seen);
        Assert.Equal(ScanBackendPreference.Portable, seen!.Backend);
        Assert.True(seen.DeduplicateFileSystemObjects);
        Assert.True(seen.StayOnFileSystem);
        Assert.True(seen.QueryAllocatedSize);
    }

    [Fact]
    public async Task FinalStatusLabelsApparentAndAllocatedSizes()
    {
        using var coordinator = new ScanCoordinator(
            (root, publisher, options, progress, ct) => Task.FromResult(SuccessResult(root)));

        coordinator.StartScan("/Users/test/Music");
        Task? task = coordinator.ActiveScanTask;
        Assert.NotNull(task);
        await task!;

        string status = coordinator.CurrentState.StatusText;
        Assert.Contains("3 files", status, StringComparison.Ordinal);
        Assert.Contains("1 folders", status, StringComparison.Ordinal);
        Assert.Contains("Apparent size 7 KB", status, StringComparison.Ordinal);
        Assert.Contains("Allocated size 5 KB", status, StringComparison.Ordinal);
        Assert.Contains("shared extents", status, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProgressLabelsBytesScannedAsApparent()
    {
        await AssertLiveProgress(new ScanProgress(ScanPhase.Enumerating, null, 10, 2_048), state =>
        {
            Assert.Contains("apparent", state.ProgressText, StringComparison.Ordinal);
            Assert.Contains("2 KB", state.ProgressText, StringComparison.Ordinal);
            Assert.DoesNotContain("allocated", state.ProgressText, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task ProgressWithRepresentedBasisShowsAllocatedSeparately()
    {
        await AssertLiveProgress(new ScanProgress(ScanPhase.Enumerating, null, 10, 1_000_000_000)
        {
            RepresentedBytesScanned = 0,
        }, state =>
        {
            Assert.Contains("0 B allocated", state.ProgressText, StringComparison.Ordinal);
            Assert.Contains(SizeFormat.FormatBytes(1_000_000_000) + " apparent", state.ProgressText,
                StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task ProgressWithoutRepresentedBasisStaysCompatible()
    {
        ScanProgress legacy = new(ScanPhase.Enumerating, null, 5, 4_096);
        Assert.Null(legacy.RepresentedBytesScanned);
        await AssertLiveProgress(legacy, state =>
        {
            Assert.Contains("4 KB", state.ProgressText, StringComparison.Ordinal);
            Assert.Contains("apparent", state.ProgressText, StringComparison.Ordinal);
            Assert.DoesNotContain("allocated", state.ProgressText, StringComparison.Ordinal);
        });
    }

    private static async Task AssertLiveProgress(ScanProgress tick, Action<ScanUiState> inspect)
    {
        var reported = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var coordinator = new ScanCoordinator(async (root, publisher, options, progress, ct) =>
        {
            progress.Report(tick);
            reported.TrySetResult();
            await finish.Task.WaitAsync(ct);
            return SuccessResult(root);
        });
        coordinator.StartScan("/Users/test/Music");
        Task? scan = coordinator.ActiveScanTask;
        Assert.NotNull(scan);
        try
        {
            await reported.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(coordinator.IsScanning);
            inspect(coordinator.CurrentState);
        }
        finally
        {
            finish.TrySetResult();
            await scan!.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }
}
