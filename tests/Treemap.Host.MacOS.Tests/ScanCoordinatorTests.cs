using Treemap.Scanning;
using Xunit;

namespace Treemap.Host.MacOS.Tests;

/// <summary>
/// Lifecycle contracts for <see cref="ScanCoordinator"/>: no auto-scan, no
/// overlapping scans, stale callbacks dropped, and cancellation restoring the
/// prior map. The coordinator marshals inline here, so every assertion runs
/// deterministically on the test thread.
/// </summary>
public sealed class ScanCoordinatorTests
{
    [Fact]
    public void ResolveName_UsesDisplayedSnapshotUntilNewPublicationIsAdopted()
    {
        using var coordinator = new ScanCoordinator();
        coordinator.Controller.EnablePreparedDisplayMode();
        string initialName = coordinator.ResolveName(1);
        coordinator.Publisher.Publish(
            TreemapNode.Create(1, "New root", NodeKind.Folder, 0, 0), "/new");

        Assert.Equal(initialName, coordinator.ResolveName(1));

        TreemapSnapshot source = coordinator.Publisher.Current;
        var prepared = TreemapController.PrepareFilteredDisplay(source, string.Empty);
        Assert.True(coordinator.Controller.TryAdoptPreparedDisplay(
            source, string.Empty, prepared.Display, prepared.FileCount));
        Assert.Equal("New root", coordinator.ResolveName(1));
    }

    private static ScanResult SuccessResult(string rootPath, long files = 3, long folders = 1, long bytes = 7000)
        => new()
        {
            RootPath = rootPath,
            Root = TreemapNode.Create(1, "root", NodeKind.Folder, bytes, bytes),
            Backend = ScanBackend.Portable,
            IsComplete = true,
            FileCount = files,
            DirectoryCount = folders,
            TotalLogicalSize = bytes,
            TotalPhysicalSize = bytes,
            Duration = TimeSpan.FromSeconds(1.5),
        };

    [Fact]
    public void StartScan_EmptyPath_DoesNotRunScanner()
    {
        int calls = 0;
        using var coordinator = new ScanCoordinator(
            (root, publisher, options, progress, ct) =>
            {
                calls++;
                return Task.FromResult(SuccessResult(root));
            });

        coordinator.StartScan("   ");

        Assert.Equal(0, calls);
        Assert.False(coordinator.IsScanning);
        Assert.Contains("Choose a folder", coordinator.CurrentState.StatusText, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, 4)] // never saved
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(99, 4)]
    public async Task ScanThreads_ReachTheNextScan(int chosen, int expected)
    {
        int used = 0;
        using var coordinator = new ScanCoordinator(
            (root, publisher, options, progress, ct) =>
            {
                used = options.MaxParallelism;
                return Task.FromResult(SuccessResult(root));
            });
        Assert.Equal(4, coordinator.ScanThreads);

        coordinator.ScanThreads = chosen;
        coordinator.StartScan("/data");
        await coordinator.ActiveScanTask!;

        Assert.Equal(expected, used);
        Assert.Equal(expected, coordinator.ScanThreads);
    }

    [Fact]
    public async Task StartScan_PreservesLeadingTrailingSpaces()
    {
        string? seen = null;
        using var coordinator = new ScanCoordinator(
            (root, publisher, options, progress, ct) =>
            {
                seen = root;
                return Task.FromResult(SuccessResult(root));
            });

        // macOS folder names may legitimately lead or trail with spaces.
        const string spaced = "  /tmp/My Folder  ";
        coordinator.StartScan(spaced);
        Task? task = coordinator.ActiveScanTask;
        Assert.NotNull(task);
        await task!;

        Assert.Equal(spaced, seen);
    }

    [Fact]
    public async Task StartScan_WhileScanning_IgnoresSecondScan()
    {
        int calls = 0;
        var runnerEntered = new TaskCompletionSource();
        using var coordinator = new ScanCoordinator(
            async (root, publisher, options, progress, ct) =>
            {
                calls++;
                runnerEntered.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
                return SuccessResult(root);
            });

        coordinator.StartScan("/first");
        Assert.True(coordinator.IsScanning);

        // The first scan is confirmed running before the second start, so the
        // ignored second scan cannot race the worker's first increment.
        await runnerEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, calls);

        coordinator.StartScan("/second");
        Assert.Equal(1, calls);

        coordinator.CancelScan();
        Task? task = coordinator.ActiveScanTask;
        Assert.NotNull(task);
        await task!;

        Assert.False(coordinator.IsScanning);
        Assert.Contains("cancelled", coordinator.CurrentState.StatusText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CancelledScan_RestoresPriorMap()
    {
        var previewPublished = new TaskCompletionSource();
        using var coordinator = new ScanCoordinator(Runner);
        TreemapNode priorRoot = coordinator.Publisher.Current.Root;

        coordinator.StartScan("/Volumes/Data");
        Task? task = coordinator.ActiveScanTask;
        Assert.NotNull(task);

        // Let the preview publish before cancelling, so there is something to restore.
        await previewPublished.Task.WaitAsync(TimeSpan.FromSeconds(10));

        coordinator.CancelScan();
        await task!;

        Assert.Same(priorRoot, coordinator.Publisher.Current.Root);
        Assert.Contains("previous scan", coordinator.CurrentState.StatusText, StringComparison.Ordinal);

        async Task<ScanResult> Runner(
            string root,
            SnapshotPublisher publisher,
            ScanOptions options,
            IProgress<ScanProgress> progress,
            CancellationToken ct)
        {
            TreemapSnapshot before = publisher.Current;
            publisher.Publish(
                TreemapNode.Create(50, "preview", NodeKind.Folder, 10, 10), root);
            previewPublished.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
                return SuccessResult(root);
            }
            catch (OperationCanceledException)
            {
                // Same contract as the production scanner: a cancelled scan puts
                // the last accepted map back before reporting cancellation.
                publisher.Publish(before.Root, before.RootPath);
                throw;
            }
        }
    }

    [Fact]
    public async Task SuccessfulScan_UsesPortableBackendAndShowsFinishedStatus()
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
        Assert.False(coordinator.IsScanning);
        Assert.Equal("Backend: portable", coordinator.CurrentState.BackendText);
        Assert.Equal(100, coordinator.CurrentState.PercentComplete);
        Assert.Contains("3 files", coordinator.CurrentState.StatusText, StringComparison.Ordinal);
        Assert.Contains("1 folders", coordinator.CurrentState.StatusText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CompleteResult_ReportsWarningsWithoutClaimingMissingEntries()
    {
        const string warning = "Allocated size is unavailable; logical sizes are used.";
        using var coordinator = new ScanCoordinator(
            (root, publisher, options, progress, ct) => Task.FromResult(SuccessResult(root) with
            {
                Diagnostics = [new ScanDiagnostic(ScanDiagnosticSeverity.Warning, string.Empty, warning)],
            }));

        coordinator.StartScan("/Users/test/Music");
        Task? task = coordinator.ActiveScanTask;
        Assert.NotNull(task);
        await task!;

        Assert.Contains(warning, coordinator.CurrentState.StatusText, StringComparison.Ordinal);
        Assert.Contains("1 scanner warning", coordinator.CurrentState.StatusText, StringComparison.Ordinal);
        Assert.DoesNotContain("could not be read", coordinator.CurrentState.StatusText, StringComparison.Ordinal);
        Assert.DoesNotContain("Incomplete:", coordinator.CurrentState.StatusText, StringComparison.Ordinal);
        Assert.Equal(100, coordinator.CurrentState.PercentComplete);
    }

    [Fact]
    public async Task IncompleteResult_WarnsInStatus()
    {
        using var coordinator = new ScanCoordinator(
            (root, publisher, options, progress, ct) => Task.FromResult(SuccessResult(root) with
            {
                IsComplete = false,
                IncompleteReason = "3 entries could not be read",
            }));

        coordinator.StartScan("/Users/test/Music");
        Task? task = coordinator.ActiveScanTask;
        Assert.NotNull(task);
        await task!;

        Assert.Contains("Incomplete:", coordinator.CurrentState.StatusText, StringComparison.Ordinal);
        Assert.Contains("3 entries could not be read", coordinator.CurrentState.StatusText, StringComparison.Ordinal);
        Assert.Equal(100, coordinator.CurrentState.PercentComplete);
    }

    [Fact]
    public async Task ProgressTick_AfterFinish_IsDropped()
    {
        IProgress<ScanProgress>? captured = null;
        using var coordinator = new ScanCoordinator(
            (root, publisher, options, progress, ct) =>
            {
                captured = progress;
                return Task.FromResult(SuccessResult(root));
            });

        coordinator.StartScan("/Users/test/Music");
        Task? task = coordinator.ActiveScanTask;
        Assert.NotNull(task);
        await task!;

        Assert.NotNull(captured);
        string finishedStatus = coordinator.CurrentState.StatusText;

        // A late tick from the finished scan must not refill cleared state.
        captured!.Report(new ScanProgress(ScanPhase.Enumerating, null, 999_999, 999_999));

        Assert.Equal(finishedStatus, coordinator.CurrentState.StatusText);
        Assert.Equal("Backend: portable", coordinator.CurrentState.BackendText);
        Assert.Equal(100, coordinator.CurrentState.PercentComplete);
    }
}
