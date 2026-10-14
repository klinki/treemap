using System.Collections.Concurrent;
using Treemap.Scanning;
using Xunit;

namespace Treemap.Host.MacOS.Tests;

/// <summary>
/// Scan detail lifecycle for the Mac host: a new scan resets once to the default detail
/// (level 1, no temporary branch/selection) and locks detail-raising input for the whole
/// scan; live previews stay at level 1; completion, cancellation and failure unlock; stale
/// queued callbacks never unlock a newer scan. The controller's single-click policy is one
/// extra level (see NestedTemporaryExpansionTests); this file proves the scan side.
/// No AppKit is touched here: the coordinator is exercised with an inline hop (synchronous)
/// or a deterministic queued hop (main-queue equivalent).
/// </summary>
public sealed class ScanDetailLockTests
{
    private static ScanResult SuccessResult(string rootPath)
        => new()
        {
            RootPath = rootPath,
            Root = TreemapNode.Create(1, "root", NodeKind.Folder, 7000, 7000),
            Backend = ScanBackend.Portable,
            IsComplete = true,
            FileCount = 3,
            DirectoryCount = 1,
            TotalLogicalSize = 7000,
            TotalPhysicalSize = 7000,
            Duration = TimeSpan.FromSeconds(1.5),
        };

    private static TreemapNode NestedRoot() => TreemapNode.Create(1, "/", NodeKind.Drive, 0, 0, null, 0, new[]
    {
        TreemapNode.Create(2, "Users", NodeKind.Folder, 0, 0, null, 0, new[]
        {
            TreemapNode.Create(3, "david", NodeKind.Folder, 0, 0, null, 0, new[]
            {
                TreemapNode.Create(4, "Library", NodeKind.Folder, 0, 0, null, 0, new[]
                {
                    TreemapNode.Create(5, "Caches", NodeKind.Folder, 400, 400),
                }),
            }),
        }),
    });

    private static void SetDeepDetail(TreemapController controller)
    {
        Assert.False(controller.IsDetailLocked);
        Assert.True(controller.IncreaseDetail());
        Assert.True(controller.IncreaseDetail());
        Assert.Equal(TreemapController.MinDetailDepth + 2, controller.DetailDepth);
        controller.Relayout(animate: false);
    }

    [Fact]
    public void DetailLock_DefaultOff_AndResetBypassesLock()
    {
        SnapshotPublisher publisher = new(TreemapNode.Create(1, "root", NodeKind.Folder, 100, 100));
        TreemapController controller = new(publisher, new LayoutOptions { MaxDepth = 3 });
        controller.SetViewport(new RectF(0, 0, 800, 600));
        controller.Relayout(animate: false);

        Assert.False(controller.IsDetailLocked);
        Assert.True(controller.IncreaseDetail());

        controller.SetDetailLocked(true);
        Assert.True(controller.IsDetailLocked);
        Assert.False(controller.IncreaseDetail());
        Assert.False(controller.DecreaseDetail());
        Assert.False(controller.ExpandNodeTemporarily(1));
        Assert.Equal(4, controller.DetailDepth);

        // Privileged scan-boundary reset bypasses the lock.
        Assert.True(controller.ResetDetailToDefault());
        Assert.Equal(TreemapController.MinDetailDepth, controller.DetailDepth);
        Assert.Equal(-1, controller.TemporaryExpandedNodeId);

        controller.SetDetailLocked(false);
        Assert.False(controller.IsDetailLocked);
        Assert.True(controller.IncreaseDetail());
    }

    [Fact]
    public async Task StartScan_FromDeepDetailAndTempExpansion_ResetsToDefaultAndLocks()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var coordinator = new ScanCoordinator(Runner);

        // Put the controller at a deliberate global depth with a live temporary branch.
        TreemapController controller = coordinator.Controller;
        controller.SetViewport(new RectF(0, 0, 800, 600));
        coordinator.Publisher.Publish(NestedRoot(), "/scan");
        controller.Relayout(animate: false);
        SetDeepDetail(controller);
        Assert.True(controller.ExpandNodeTemporarily(2));
        controller.Relayout(animate: false);
        Assert.Equal(2, controller.TemporaryExpandedNodeId);

        coordinator.StartScan("/scan");
        Task? task = coordinator.ActiveScanTask;
        Assert.NotNull(task);
        // Inline hop: the start reset plus lock ran synchronously before the runner blocked.
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(coordinator.IsScanning);
        Assert.True(controller.IsDetailLocked);
        Assert.Equal(TreemapController.MinDetailDepth, controller.DetailDepth);
        Assert.Equal(-1, controller.TemporaryExpandedNodeId);
        Assert.Equal(-1, controller.SelectedNodeId);

        // Attempts through detail/expansion paths are ignored while active.
        Assert.False(controller.IncreaseDetail());
        Assert.False(controller.DecreaseDetail());
        Assert.False(controller.ExpandNodeTemporarily(2));
        Assert.Equal(TreemapController.MinDetailDepth, controller.DetailDepth);
        Assert.Equal(-1, controller.TemporaryExpandedNodeId);

        // Hover/zoom/pan stay usable while locked.
        controller.PointerMoved(10, 10);
        float zoomBefore = controller.Camera.Zoom;
        controller.WheelZoom(1, 400, 300);
        Assert.True(controller.Camera.Zoom > zoomBefore);
        controller.DragBy(5, 5);

        release.TrySetResult();
        await task!.WaitAsync(TimeSpan.FromSeconds(10));

        // Successful finish unlocks but stays at the default detail.
        Assert.False(coordinator.IsScanning);
        Assert.False(controller.IsDetailLocked);
        Assert.Equal(TreemapController.MinDetailDepth, controller.DetailDepth);
        Assert.Equal(-1, controller.TemporaryExpandedNodeId);
        Assert.True(controller.IncreaseDetail());
        Assert.True(controller.ExpandNodeTemporarily(2));

        async Task<ScanResult> Runner(
            string root, SnapshotPublisher publisher, ScanOptions options,
            IProgress<ScanProgress> progress, CancellationToken ct)
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return SuccessResult(root);
        }
    }

    [Fact]
    public async Task LivePreviews_DuringActiveScan_PreserveDefaultDetail()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var coordinator = new ScanCoordinator(Runner);
        TreemapController controller = coordinator.Controller;
        controller.SetViewport(new RectF(0, 0, 800, 600));
        coordinator.Publisher.Publish(NestedRoot(), "/scan");
        controller.Relayout(animate: false);

        coordinator.StartScan("/scan");
        Task? task = coordinator.ActiveScanTask;
        Assert.NotNull(task);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(TreemapController.MinDetailDepth, controller.DetailDepth);

        // Same-source live preview with a deeper tree: relayout must not raise detail.
        // This runs on the test (UI-owner) thread while the runner blocks on its worker,
        // exactly like the main-queue preview path which never touches detail per tick.
        coordinator.Publisher.Publish(NestedRoot(), "/scan");
        controller.Relayout(animate: false);
        Assert.Equal(TreemapController.MinDetailDepth, controller.DetailDepth);
        Assert.Equal(-1, controller.TemporaryExpandedNodeId);
        Assert.True(controller.IsDetailLocked);

        // Manual attempts during the same active scan stay ignored.
        Assert.False(controller.IncreaseDetail());
        Assert.False(controller.ExpandNodeTemporarily(2));

        release.TrySetResult();
        await task!.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(controller.IsDetailLocked);

        async Task<ScanResult> Runner(
            string root, SnapshotPublisher publisher, ScanOptions options,
            IProgress<ScanProgress> progress, CancellationToken ct)
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return SuccessResult(root);
        }
    }

    [Fact]
    public async Task CancelledScan_UnlocksDetail_WithoutRestoringDeepState()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var coordinator = new ScanCoordinator(Runner);
        TreemapController controller = coordinator.Controller;
        controller.SetViewport(new RectF(0, 0, 800, 600));

        coordinator.StartScan("/cancel");
        Task? task = coordinator.ActiveScanTask;
        Assert.NotNull(task);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(controller.IsDetailLocked);

        coordinator.CancelScan();
        await task!.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(coordinator.IsScanning);
        Assert.False(controller.IsDetailLocked);
        Assert.Equal(TreemapController.MinDetailDepth, controller.DetailDepth);
        Assert.Contains("cancelled", coordinator.CurrentState.StatusText, StringComparison.OrdinalIgnoreCase);
        Assert.True(controller.IncreaseDetail());

        async Task<ScanResult> Runner(
            string root, SnapshotPublisher publisher, ScanOptions options,
            IProgress<ScanProgress> progress, CancellationToken ct)
        {
            TreemapSnapshot before = publisher.Current;
            entered.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
                return SuccessResult(root);
            }
            catch (OperationCanceledException)
            {
                publisher.Publish(before.Root, before.RootPath);
                throw;
            }
        }
    }

    [Fact]
    public async Task FailedScan_UnlocksDetail()
    {
        using var coordinator = new ScanCoordinator(
            (root, publisher, options, progress, ct) => Task.FromException<ScanResult>(
                new InvalidOperationException("disk vanished")));
        TreemapController controller = coordinator.Controller;

        coordinator.StartScan("/fail");
        Task? task = coordinator.ActiveScanTask;
        Assert.NotNull(task);
        await task!.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(coordinator.IsScanning);
        Assert.False(controller.IsDetailLocked);
        Assert.Equal(TreemapController.MinDetailDepth, controller.DetailDepth);
        Assert.Contains("disk vanished", coordinator.CurrentState.StatusText, StringComparison.Ordinal);
        Assert.True(controller.IncreaseDetail());
    }

    // ---- Queued dispatch: every controller touch runs on the marshalled thread ----

    private sealed class TestQueue : IDisposable
    {
        private readonly BlockingCollection<Action> _items = [];

        public void Marshal(Action action) => _items.Add(action);

        public void DrainOne(CancellationToken cancellationToken = default)
        {
            Action next = _items.Take(cancellationToken);
            next();
        }

        public void DrainUntilComplete(Task task, TimeSpan? timeout = null)
        {
            using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(10));
            while (!task.IsCompleted)
            {
                DrainOne(cts.Token);
            }
        }

        public void DrainAll()
        {
            while (_items.TryTake(out Action? next))
            {
                next();
            }
        }

        public void Dispose() => _items.Dispose();
    }

    [Fact]
    public async Task QueuedScan_LocksAtStart_PreservesThroughProgress_UnlocksAtFinish_InOrder()
    {
        using var queue = new TestQueue();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IProgress<ScanProgress>? capturedProgress = null;
        using var coordinator = new ScanCoordinator(Runner, marshalToUi: queue.Marshal);
        TreemapController controller = coordinator.Controller;
        controller.SetViewport(new RectF(0, 0, 800, 600));

        // Start from a deliberate deep detail with a temporary branch.
        Assert.True(controller.IncreaseDetail());
        Assert.True(controller.IncreaseDetail());
        Assert.Equal(TreemapController.MinDetailDepth + 2, controller.DetailDepth);
        coordinator.Publisher.Publish(NestedRoot(), "/queued");
        controller.Relayout(animate: false);
        Assert.True(controller.ExpandNodeTemporarily(2));
        controller.Relayout(animate: false);
        Assert.Equal(2, controller.TemporaryExpandedNodeId);

        coordinator.StartScan("/queued");
        Task? task = coordinator.ActiveScanTask;
        Assert.NotNull(task);

        // The start reset plus lock is queued: drain it, then wait for the runner
        // worker to enter and capture progress.
        queue.DrainAll();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.NotNull(capturedProgress);
        Assert.True(coordinator.IsScanning);
        Assert.True(controller.IsDetailLocked);
        Assert.Equal(TreemapController.MinDetailDepth, controller.DetailDepth);
        Assert.Equal(-1, controller.TemporaryExpandedNodeId);

        // Queued progress never touches detail: a live tick through the queue preserves
        // the default and stays locked.
        capturedProgress!.Report(new ScanProgress(ScanPhase.Enumerating, null, 10, 1000));
        queue.DrainAll();
        Assert.True(controller.IsDetailLocked);
        Assert.Equal(TreemapController.MinDetailDepth, controller.DetailDepth);
        Assert.False(controller.IncreaseDetail());
        Assert.False(controller.ExpandNodeTemporarily(2));

        release.TrySetResult();
        queue.DrainUntilComplete(task!);

        Assert.False(coordinator.IsScanning);
        Assert.False(controller.IsDetailLocked);
        Assert.Equal(TreemapController.MinDetailDepth, controller.DetailDepth);
        Assert.True(controller.IncreaseDetail());

        async Task<ScanResult> Runner(
            string root, SnapshotPublisher publisher, ScanOptions options,
            IProgress<ScanProgress> progress, CancellationToken ct)
        {
            capturedProgress = progress;
            entered.TrySetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return SuccessResult(root);
        }
    }

    [Fact]
    public async Task QueuedStaleTick_FromPreviousScan_DoesNotUnlockOrRaiseDetail()
    {
        using var queue = new TestQueue();
        IProgress<ScanProgress>? firstProgress = null;
        var releaseSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var coordinator = new ScanCoordinator(Runner, marshalToUi: queue.Marshal);
        TreemapController controller = coordinator.Controller;
        controller.SetViewport(new RectF(0, 0, 800, 600));

        coordinator.StartScan("/first");
        Task? first = coordinator.ActiveScanTask;
        Assert.NotNull(first);
        queue.DrainUntilComplete(first!);
        Assert.NotNull(firstProgress);
        Assert.False(controller.IsDetailLocked);

        coordinator.StartScan("/second");
        Task? second = coordinator.ActiveScanTask;
        Assert.NotNull(second);
        queue.DrainAll();
        await secondEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(controller.IsDetailLocked);
        Assert.Equal(TreemapController.MinDetailDepth, controller.DetailDepth);

        // A late tick from the finished first scan must neither unlock nor raise detail,
        // even though the second scan is running.
        firstProgress!.Report(new ScanProgress(ScanPhase.Enumerating, null, 999_999, 999_999));
        queue.DrainAll();
        Assert.True(controller.IsDetailLocked);
        Assert.Equal(TreemapController.MinDetailDepth, controller.DetailDepth);
        Assert.False(controller.IncreaseDetail());

        releaseSecond.TrySetResult();
        queue.DrainUntilComplete(second!);
        Assert.False(controller.IsDetailLocked);

        async Task<ScanResult> Runner(
            string root, SnapshotPublisher publisher, ScanOptions options,
            IProgress<ScanProgress> progress, CancellationToken ct)
        {
            if (root == "/first")
            {
                firstProgress = progress;
                return SuccessResult(root);
            }

            secondEntered.TrySetResult();
            await releaseSecond.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return SuccessResult(root);
        }
    }
}
