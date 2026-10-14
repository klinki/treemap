using System.Collections.Concurrent;
using Xunit;

namespace Treemap.Host.MacOS.Tests;

/// <summary>
/// Single-owner preparation contracts for <see cref="DisplayPreparationCoordinator"/>:
/// at most one background worker, latest request wins across source changes, newer
/// filters and Clear, close drops everything, and failures are reported truthfully.
/// Deterministic: a blocking queue marshals UI work and task gates stall the worker
/// without sleeps.
/// </summary>
public sealed class DisplayPreparationCoordinatorTests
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

        public void DrainUntil(Func<bool> done, TimeSpan? timeout = null)
        {
            using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(10));
            while (!done())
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

    private static TreemapSnapshot Snapshot(string rootPath, params (int Id, string Name)[] files)
    {
        List<TreemapNode> children = [];
        foreach ((int Id, string Name) in files)
        {
            children.Add(TreemapNode.Create(Id, Name, NodeKind.File, 100, 100));
        }

        TreemapNode root = TreemapNode.Create(1, "root", NodeKind.Folder, 0, 0, null, 0, children);
        return new TreemapSnapshot(root, 1, DateTimeOffset.UtcNow, rootPath);
    }

    private static (TreemapSnapshot Display, long FileCount) RealPrepare(
        TreemapSnapshot source, string pattern, CancellationToken token)
        => TreemapController.PrepareFilteredDisplay(source, pattern, token);

    [Fact]
    public async Task NewerFilter_Supersedes_RunningWork_AndLatestWins()
    {
        using var queue = new TestQueue();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;

        using var coordinator = new DisplayPreparationCoordinator(Prepare, queue.Marshal);
        List<PreparedDisplay> ready = [];
        List<string> failed = [];
        coordinator.DisplayReady += ready.Add;
        coordinator.PrepareFailed += failed.Add;

        TreemapSnapshot source = Snapshot("/src", (2, "a.txt"), (3, "b.bin"));
        coordinator.Request(source, "*.txt");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, Volatile.Read(ref calls));

        // A newer filter while the worker runs cancels it; no second task starts yet.
        coordinator.Request(source, "*.bin");
        Assert.Equal(1, Volatile.Read(ref calls));

        release.TrySetResult();
        queue.DrainUntil(() => ready.Count > 0);

        Assert.Empty(failed);
        Assert.Single(ready);
        Assert.Equal("*.bin", ready[0].NormalizedPattern);
        Assert.Same(source, ready[0].Source);
        Assert.Equal(2, Volatile.Read(ref calls));

        (TreemapSnapshot Display, long FileCount) Prepare(
            TreemapSnapshot s, string pattern, CancellationToken token)
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                entered.TrySetResult();
                release.Task.Wait(token);
                token.ThrowIfCancellationRequested();
            }

            return RealPrepare(s, pattern, token);
        }
    }

    [Fact]
    public async Task SourceChange_DuringWork_Coalesces_ToNewest()
    {
        using var queue = new TestQueue();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;

        using var coordinator = new DisplayPreparationCoordinator(Prepare, queue.Marshal);
        List<PreparedDisplay> ready = [];
        coordinator.DisplayReady += ready.Add;

        TreemapSnapshot first = Snapshot("/src", (2, "a.txt"));
        TreemapSnapshot second = Snapshot("/new", (3, "b.txt"));
        coordinator.Request(first, "*.txt");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        coordinator.Request(second, "*.txt");
        Assert.Equal(1, Volatile.Read(ref calls));

        release.TrySetResult();
        queue.DrainUntil(() => ready.Count > 0);

        Assert.Single(ready);
        Assert.Same(second, ready[0].Source);
        Assert.Equal("*.txt", ready[0].NormalizedPattern);
        Assert.Equal(2, Volatile.Read(ref calls));

        (TreemapSnapshot Display, long FileCount) Prepare(
            TreemapSnapshot s, string pattern, CancellationToken token)
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                entered.TrySetResult();
                release.Task.Wait(token);
                token.ThrowIfCancellationRequested();
            }

            return RealPrepare(s, pattern, token);
        }
    }

    [Fact]
    public async Task Clear_Wins_Over_PendingFilter()
    {
        using var queue = new TestQueue();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;

        using var coordinator = new DisplayPreparationCoordinator(Prepare, queue.Marshal);
        List<PreparedDisplay> ready = [];
        coordinator.DisplayReady += ready.Add;

        TreemapSnapshot source = Snapshot("/src", (2, "a.txt"), (3, "b.bin"));
        coordinator.Request(source, "*.txt");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        coordinator.Request(source, string.Empty);
        release.TrySetResult();
        queue.DrainUntil(() => ready.Count > 0);

        Assert.Single(ready);
        Assert.Equal(string.Empty, ready[0].NormalizedPattern);
        Assert.Same(source, ready[0].Source);
        Assert.Same(source, ready[0].Display);
        Assert.Equal(2L, ready[0].FileCount);

        (TreemapSnapshot Display, long FileCount) Prepare(
            TreemapSnapshot s, string pattern, CancellationToken token)
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                entered.TrySetResult();
                release.Task.Wait(token);
                token.ThrowIfCancellationRequested();
            }

            return RealPrepare(s, pattern, token);
        }
    }

    [Fact]
    public async Task RapidRequests_Start_AtMost_TwoWorkers()
    {
        using var queue = new TestQueue();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;

        using var coordinator = new DisplayPreparationCoordinator(Prepare, queue.Marshal);
        List<PreparedDisplay> ready = [];
        coordinator.DisplayReady += ready.Add;

        TreemapSnapshot source = Snapshot("/src", (2, "a.txt"));
        coordinator.Request(source, "*.a");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        for (int i = 0; i < 10; i++)
        {
            coordinator.Request(source, $"*.{i}");
        }

        // Still only the first worker: rapid input never launches unbounded clones.
        Assert.Equal(1, Volatile.Read(ref calls));

        release.TrySetResult();
        queue.DrainUntil(() => ready.Count > 0);

        Assert.Single(ready);
        Assert.Equal("*.9", ready[0].NormalizedPattern);
        Assert.Equal(2, Volatile.Read(ref calls));

        (TreemapSnapshot Display, long FileCount) Prepare(
            TreemapSnapshot s, string pattern, CancellationToken token)
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                entered.TrySetResult();
                release.Task.Wait(token);
                token.ThrowIfCancellationRequested();
            }

            return RealPrepare(s, pattern, token);
        }
    }

    [Fact]
    public async Task CurrentFailure_IsReported_Truthfully()
    {
        using var queue = new TestQueue();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var coordinator = new DisplayPreparationCoordinator(Prepare, queue.Marshal);
        List<PreparedDisplay> ready = [];
        List<string> failed = [];
        coordinator.DisplayReady += ready.Add;
        coordinator.PrepareFailed += failed.Add;

        TreemapSnapshot source = Snapshot("/src", (2, "a.txt"));
        coordinator.Request(source, "*.txt");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        release.TrySetResult();
        queue.DrainUntil(() => failed.Count > 0);

        Assert.Empty(ready);
        Assert.Single(failed);
        Assert.Contains("boom", failed[0], StringComparison.Ordinal);

        (TreemapSnapshot Display, long FileCount) Prepare(
            TreemapSnapshot s, string pattern, CancellationToken token)
        {
            entered.TrySetResult();
            release.Task.Wait(token);
            throw new InvalidOperationException("boom");
        }
    }

    [Fact]
    public void StaleFailure_IsDropped_AndNewest_Retries()
    {
        using var queue = new TestQueue();
        using var coordinator = new DisplayPreparationCoordinator(Prepare, queue.Marshal);
        List<PreparedDisplay> ready = [];
        List<string> failed = [];
        coordinator.DisplayReady += ready.Add;
        coordinator.PrepareFailed += failed.Add;

        TreemapSnapshot source = Snapshot("/src", (2, "a.txt"), (3, "b.bin"));
        coordinator.Request(source, "*.bad");

        // A newer filter arrives before the failing completion is drained: the stale
        // failure must never surface, and the newest request runs instead.
        coordinator.Request(source, "*.bin");
        queue.DrainUntil(() => ready.Count > 0);

        Assert.Empty(failed);
        Assert.Single(ready);
        Assert.Equal("*.bin", ready[0].NormalizedPattern);

        (TreemapSnapshot Display, long FileCount) Prepare(
            TreemapSnapshot s, string pattern, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (pattern == "*.bad")
            {
                throw new InvalidOperationException("stale boom");
            }

            return RealPrepare(s, pattern, token);
        }
    }

    [Fact]
    public async Task Close_Drops_Completions_And_StopsWorkers()
    {
        using var queue = new TestQueue();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        int readyCount = 0;
        int failedCount = 0;

        var coordinator = new DisplayPreparationCoordinator(Prepare, queue.Marshal);
        coordinator.DisplayReady += _ => Interlocked.Increment(ref readyCount);
        coordinator.PrepareFailed += _ => Interlocked.Increment(ref failedCount);

        TreemapSnapshot source = Snapshot("/src", (2, "a.txt"));
        coordinator.Request(source, "*.txt");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        coordinator.Dispose();
        release.TrySetResult();
        queue.DrainAll();

        // A late request after close is ignored and no callback fires.
        coordinator.Request(source, "*.bin");
        queue.DrainAll();

        Assert.Equal(0, Volatile.Read(ref readyCount));
        Assert.Equal(0, Volatile.Read(ref failedCount));
        Assert.Equal(1, Volatile.Read(ref calls));

        coordinator.Dispose();

        (TreemapSnapshot Display, long FileCount) Prepare(
            TreemapSnapshot s, string pattern, CancellationToken token)
        {
            Interlocked.Increment(ref calls);
            entered.TrySetResult();
            release.Task.Wait(token);
            token.ThrowIfCancellationRequested();
            return RealPrepare(s, pattern, token);
        }
    }
}
