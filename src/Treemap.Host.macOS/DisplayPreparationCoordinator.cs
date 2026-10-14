namespace Treemap.Host.MacOS;

/// <summary>
/// One prepared display: the source it was projected from, the normalized pattern it
/// was projected for, and the immutable result to adopt on the UI thread.
/// </summary>
public sealed record PreparedDisplay(
    TreemapSnapshot Source,
    string NormalizedPattern,
    TreemapSnapshot Display,
    long FileCount);

/// <summary>
/// Centralizes all Mac display projection work in one AppKit-free owner with at most one
/// background worker and one latest pending request. The window controller routes every
/// filter Apply/Clear and every coalesced publisher update through
/// <see cref="Request"/>; the worker reads only the captured immutable snapshot and
/// pattern, never the live controller. Completions are marshalled to the UI thread, where
/// the owner adopts them via <see cref="TreemapController.TryAdoptPreparedDisplay"/>.
/// </summary>
/// <remarks>
/// <para>
/// Latest wins deterministically: a <see cref="Request"/> while a worker runs cancels
/// that worker and records the newest source and desired expression (even before it has
/// been applied). The cancelled worker drops its result and a single follow-up worker
/// starts for the newest request. Rapid input therefore causes at most one restart per
/// completion, never unbounded task creation and never an infinite retry loop: a worker
/// that finishes current raises <see cref="DisplayReady"/> once, and a worker that
/// finishes stale restarts exactly once for the newest pending request.
/// </para>
///
/// <para>
/// All public members except the background <c>prepare</c> function run on the UI thread
/// that constructs the coordinator (AppKit main queue in production, the test thread with
/// a queued hop in tests). The injected <c>prepare</c> runs on a worker and must touch
/// only its arguments plus the cancellation token. Failures for the current request are
/// reported truthfully via <see cref="PrepareFailed"/>; stale failures are dropped while
/// the newest request is retried. After <see cref="Dispose"/> no further events fire and
/// superseded work stops via cancellation.
/// </para>
/// </remarks>
public sealed class DisplayPreparationCoordinator : IDisposable
{
    private readonly object _gate = new();
    private readonly Func<TreemapSnapshot, string, CancellationToken, (TreemapSnapshot Display, long FileCount)> _prepare;
    private readonly Action<Action> _marshal;

    private TreemapSnapshot? _latestSource;
    private string _latestPattern = string.Empty;
    private long _requestVersion;
    private CancellationTokenSource? _runningCts;
    private long _runningVersion = -1;
    private bool _disposed;

    /// <param name="prepare">
    /// Pure projection: (source, normalized pattern, token) to (display, count). Defaults to
    /// <see cref="TreemapController.PrepareFilteredDisplay(TreemapSnapshot, string, CancellationToken)"/>.
    /// Runs on a worker; must not touch the live controller.
    /// </param>
    /// <param name="marshalToUi">Hops completions to the UI thread. Defaults to inline.</param>
    public DisplayPreparationCoordinator(
        Func<TreemapSnapshot, string, CancellationToken, (TreemapSnapshot Display, long FileCount)>? prepare = null,
        Action<Action>? marshalToUi = null)
    {
        _prepare = prepare ?? (static (source, pattern, token) =>
            TreemapController.PrepareFilteredDisplay(source, pattern, token));
        _marshal = marshalToUi ?? (action => action());
    }

    /// <summary>Raised on the marshalled thread when a current preparation finishes.</summary>
    public event Action<PreparedDisplay>? DisplayReady;

    /// <summary>
    /// Raised on the marshalled thread when the current preparation throws (message only).
    /// Cancellation and stale failures never raise this.
    /// </summary>
    public event Action<string>? PrepareFailed;

    /// <summary>
    /// Requests the display for <paramref name="source"/> and the caller's pattern text.
    /// The pattern is normalized exactly as the controller does, so Clear/Apply with
    /// equivalent text deterministically converges. UI thread only.
    /// </summary>
    public void Request(TreemapSnapshot source, string? pattern)
    {
        ArgumentNullException.ThrowIfNull(source);

        string normalized = TreemapController.NormalizeFileFilter(pattern);
        TreemapSnapshot startSource;
        string startPattern;
        long startVersion;
        CancellationToken startToken;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _latestSource = source;
            _latestPattern = normalized;
            _requestVersion++;

            if (_runningCts is not null)
            {
                // A worker owns the thread: cancel it and let its completion restart
                // exactly once for this newest request. No new task is started here,
                // which is what bounds rapid input to one worker plus one restart.
                CancelRunningLocked();
                return;
            }

            CancellationTokenSource cts = new();
            _runningCts = cts;
            _runningVersion = _requestVersion;
            startSource = source;
            startPattern = normalized;
            startVersion = _requestVersion;
            startToken = cts.Token;
        }

        StartWorker(startSource, startPattern, startVersion, startToken);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;

            // Ask only: the running worker's completion disposes its own source, so a
            // close during a volume-sized projection never turns a cancel into a crash.
            // The completion sees the disposed flag and raises nothing further.
            CancelRunningLocked();
            _latestSource = null;
        }
    }

    private void CancelRunningLocked()
    {
        CancellationTokenSource? cts = _runningCts;
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The worker finished between the check and the call.
        }
    }

    private void DisposeRunningLocked()
    {
        CancellationTokenSource? cts = _runningCts;
        _runningCts = null;
        _runningVersion = -1;
        cts?.Dispose();
    }

    private void StartWorker(
        TreemapSnapshot source, string pattern, long version, CancellationToken token)
    {
        Task.Run(() => RunWorker(source, pattern, version, token), CancellationToken.None);
    }

    private void StartNextWorkerLocked(TreemapSnapshot source, string pattern, long version)
    {
        CancellationTokenSource cts = new();
        _runningCts = cts;
        _runningVersion = version;
        StartWorker(source, pattern, version, cts.Token);
    }

    private void RunWorker(
        TreemapSnapshot source, string pattern, long version, CancellationToken token)
    {
        (TreemapSnapshot Display, long FileCount) result;
        try
        {
            result = _prepare(source, pattern, token);
        }
        catch (OperationCanceledException)
        {
            MarshalOrCleanup(version, () => OnWorkerCancelled(version));
            return;
        }
        catch (Exception exception)
        {
            string message = exception.Message;
            MarshalOrCleanup(version, () => OnWorkerFailed(version, message));
            return;
        }

        if (token.IsCancellationRequested)
        {
            MarshalOrCleanup(version, () => OnWorkerCancelled(version));
            return;
        }

        MarshalOrCleanup(
            version,
            () => OnWorkerSucceeded(version, source, pattern, result.Display, result.FileCount));
    }

    /// <summary>
    /// Hops a completion to the UI thread. A dead queue clears the running slot inline
    /// so future requests can start and no observer hangs; no UI event fires.
    /// </summary>
    private void MarshalOrCleanup(long version, Action uiAction)
    {
        try
        {
            _marshal(uiAction);
        }
        catch (Exception)
        {
            lock (_gate)
            {
                if (_runningVersion == version)
                {
                    DisposeRunningLocked();
                }
            }
        }
    }

    private void OnWorkerSucceeded(
        long version,
        TreemapSnapshot source,
        string pattern,
        TreemapSnapshot display,
        long fileCount)
    {
        PreparedDisplay? ready = null;
        lock (_gate)
        {
            if (_disposed)
            {
                if (_runningVersion == version)
                {
                    DisposeRunningLocked();
                }

                return;
            }

            if (version != _requestVersion)
            {
                // Stale success: drop it and run once for the newest pending request.
                if (_runningVersion == version)
                {
                    DisposeRunningLocked();
                }

                if (_latestSource is not null && _runningCts is null)
                {
                    StartNextWorkerLocked(_latestSource, _latestPattern, _requestVersion);
                }
            }
            else
            {
                if (_runningVersion == version)
                {
                    DisposeRunningLocked();
                }

                ready = new PreparedDisplay(source, pattern, display, fileCount);
            }
        }

        // Restart already queued above under the gate; only the current result is raised.
        if (ready is not null)
        {
            DisplayReady?.Invoke(ready);
        }
    }

    private void OnWorkerCancelled(long version)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                if (_runningVersion == version)
                {
                    DisposeRunningLocked();
                }

                return;
            }

            if (version != _requestVersion)
            {
                if (_runningVersion == version)
                {
                    DisposeRunningLocked();
                }

                if (_latestSource is not null && _runningCts is null)
                {
                    StartNextWorkerLocked(_latestSource, _latestPattern, _requestVersion);
                }
            }
            else
            {
                // Cancelled but still the newest request (should not normally happen:
                // every cancel comes from a newer Request which bumps the version).
                // Drop without restarting; the owner re-requests if it still wants it.
                if (_runningVersion == version)
                {
                    DisposeRunningLocked();
                }
            }
        }
    }

    private void OnWorkerFailed(long version, string message)
    {
        string? report = null;
        lock (_gate)
        {
            if (_disposed)
            {
                if (_runningVersion == version)
                {
                    DisposeRunningLocked();
                }

                return;
            }

            if (version != _requestVersion)
            {
                // Stale failure: never report it; run once for the newest instead.
                if (_runningVersion == version)
                {
                    DisposeRunningLocked();
                }

                if (_latestSource is not null && _runningCts is null)
                {
                    TreemapSnapshot nextSource = _latestSource;
                    string nextPattern = _latestPattern;
                    long nextVersion = _requestVersion;
                    StartNextWorkerLocked(nextSource, nextPattern, nextVersion);
                }

                return;
            }

            if (_runningVersion == version)
            {
                DisposeRunningLocked();
            }

            // Current failure: report truthfully once. No auto-retry, so a permanently
            // failing projection cannot livelock the queue; the next publish or filter
            // edit requests again.
            report = message;
        }

        if (report is not null)
        {
            PrepareFailed?.Invoke(report);
        }
    }
}
