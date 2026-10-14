using System.Collections.Concurrent;
using Treemap.Scanning;
using Xunit;

namespace Treemap.Host.MacOS.Tests;

/// <summary>
/// Queued-dispatch lifecycle contracts: production posts every UI touch through
/// the main queue, so these tests marshal through a deterministic blocking queue
/// instead of inline. No sleeps; the queue blocks event-driven until the worker
/// enqueues, and the drain loop runs until the scan's completion task finishes.
/// </summary>
public sealed class ScanCoordinatorDispatchTests
{
    private sealed class TestQueue : IDisposable
    {
        private readonly BlockingCollection<Action> _items = [];

        public void Marshal(Action action) => _items.Add(action);

        public void DrainOne(CancellationToken cancellationToken = default)
        {
            Action next = _items.Take(cancellationToken);
            next();
        }

        /// <summary>
        /// Runs queued UI work until <paramref name="task"/> completes.
        /// The task itself is signalled from the queued finish, so draining drives it.
        /// </summary>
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

        public int Count => _items.Count;

        public void Dispose() => _items.Dispose();
    }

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

    [Fact]
    public void QueuedFinish_AppliesResultBeforeIdle_InOrder()
    {
        using var queue = new TestQueue();
        using var coordinator = new ScanCoordinator(
            (root, publisher, options, progress, ct) => Task.FromResult(SuccessResult(root)),
            marshalToUi: queue.Marshal);

        var states = new List<ScanUiState>();
        coordinator.StateChanged += states.Add;

        coordinator.StartScan("/queued");
        Task? task = coordinator.ActiveScanTask;
        Assert.NotNull(task);

        // The completion task is signalled from the queued finish itself.
        queue.DrainUntilComplete(task!);

        Assert.False(coordinator.IsScanning);
        Assert.Null(coordinator.ActiveScanTask);
        Assert.Equal("Backend: portable", coordinator.CurrentState.BackendText);
        Assert.Equal(100, coordinator.CurrentState.PercentComplete);
        Assert.Contains("3 files", coordinator.CurrentState.StatusText, StringComparison.Ordinal);

        // Ordering: scanning first, finished last, never idle in between.
        Assert.True(states.Count >= 2);
        Assert.True(states[0].IsScanning);
        Assert.False(states[^1].IsScanning);
        Assert.Equal(100, states[^1].PercentComplete);
    }

    [Fact]
    public async Task StaleTick_AcrossNewScan_IsDropped()
    {
        using var queue = new TestQueue();
        IProgress<ScanProgress>? firstProgress = null;
        var releaseSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var coordinator = new ScanCoordinator(Runner, marshalToUi: queue.Marshal);

        // First scan finishes fully through the queue.
        coordinator.StartScan("/first");
        Task? first = coordinator.ActiveScanTask;
        Assert.NotNull(first);
        queue.DrainUntilComplete(first!);
        Assert.NotNull(firstProgress);

        // Second scan starts and blocks in its runner.
        coordinator.StartScan("/second");
        Task? second = coordinator.ActiveScanTask;
        Assert.NotNull(second);
        Assert.True(coordinator.IsScanning);

        // Drain the synchronous temp-expansion post, then confirm the runner entered.
        queue.DrainAll();
        await secondEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        ScanUiState beforeStaleTick = coordinator.CurrentState;

        // A late tick from the finished first scan must not refill cleared state,
        // even though the second scan is running.
        firstProgress!.Report(new ScanProgress(ScanPhase.Enumerating, null, 999_999, 999_999));
        queue.DrainAll();

        Assert.Equal(beforeStaleTick, coordinator.CurrentState);

        releaseSecond.TrySetResult();
        queue.DrainUntilComplete(second!);
        Assert.False(coordinator.IsScanning);

        async Task<ScanResult> Runner(
            string root,
            SnapshotPublisher publisher,
            ScanOptions options,
            IProgress<ScanProgress> progress,
            CancellationToken ct)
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

    [Fact]
    public async Task CloseWhileScanning_CompletesWithoutUiWorkAfterClose()
    {
        using var queue = new TestQueue();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int statesAfterDispose = 0;
        int disposedFlag = 0;

        var coordinator = new ScanCoordinator(Runner, marshalToUi: queue.Marshal);
        coordinator.StateChanged += _ =>
        {
            if (Volatile.Read(ref disposedFlag) == 1)
            {
                Interlocked.Increment(ref statesAfterDispose);
            }
        };

        coordinator.StartScan("/closing");
        Task? task = coordinator.ActiveScanTask;
        Assert.NotNull(task);
        queue.DrainAll();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        coordinator.Dispose();
        Volatile.Write(ref disposedFlag, 1);
        queue.DrainUntilComplete(task!);

        Assert.False(coordinator.IsScanning);
        Assert.Null(coordinator.ActiveScanTask);
        Assert.Equal(0, Volatile.Read(ref statesAfterDispose));

        async Task<ScanResult> Runner(
            string root,
            SnapshotPublisher publisher,
            ScanOptions options,
            IProgress<ScanProgress> progress,
            CancellationToken ct)
        {
            entered.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
                return SuccessResult(root);
            }
            catch (OperationCanceledException)
            {
                TreemapSnapshot before = publisher.Current;
                publisher.Publish(before.Root, before.RootPath);
                throw;
            }
        }
    }
}
