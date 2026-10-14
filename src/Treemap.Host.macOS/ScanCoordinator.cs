using System.Globalization;
using Treemap.Scanning;

namespace Treemap.Host.MacOS;

/// <summary>
/// One scan as the AppKit shell asks for it. Production uses
/// <see cref="FileSystemScanner.ScanAsync"/>; tests substitute a stand-in.
/// </summary>
public delegate Task<ScanResult> MacScanRunner(
    string rootPath,
    SnapshotPublisher publisher,
    ScanOptions options,
    IProgress<ScanProgress> progress,
    CancellationToken cancellationToken);

/// <summary>
/// Immutable UI state for one scan moment. Percent is 0..100 while the scan
/// reports a discovery estimate and null while progress is unknown, in which
/// case the host shows its indeterminate animation.
/// </summary>
public sealed record ScanUiState(
    string BackendText,
    string ProgressText,
    string StatusText,
    bool IsScanning,
    int? PercentComplete);

/// <summary>
/// Owns scan lifecycle for the Mac host without touching AppKit: the window
/// controller subscribes to <see cref="StateChanged"/> and marshals each state
/// to the main thread. Every callback is gated on its scan still being the
/// current one, so nothing reaches a window that has moved on or gone away.
/// Nothing is published here: the scanner publishes intermediate previews as
/// they arrive and a final snapshot at the end, restoring the prior snapshot
/// when a scan is cancelled or fails.
/// </summary>
/// <remarks>
/// Unlike WinForms, AppKit installs no <see cref="SynchronizationContext"/>,
/// so progress callbacks arrive on worker threads. The coordinator therefore
/// takes an explicit <c>marshalToUi</c> hop (production passes the main-queue
/// dispatch; tests pass an inline hop or a deterministic queue) and routes every
/// state change and every controller touch through it. No caller may assume which
/// thread raises <see cref="StateChanged"/>.
/// </remarks>
public sealed class ScanCoordinator : IDisposable
{
    /// <summary>The id the scanner gives its own root, and so the placeholder's.</summary>
    private const int RootId = 1;

    private static TreemapNode PlaceholderRoot()
        => TreemapNode.Create(RootId, "Nothing scanned yet", NodeKind.Folder, 0, 0, null, 0);

    private readonly object _gate = new();
    private readonly SnapshotPublisher _publisher = new(PlaceholderRoot());
    private readonly TreemapController _controller;
    private readonly FileSystemScanner _scanner = new();
    private readonly MacScanRunner _runner;
    private readonly ScanOptions _options;
    private readonly Action<Action> _marshal;

    private CancellationTokenSource? _scanCts;
    private Task? _activeScanTask;
    private int _generation;
    private bool _disposed;

    /// <summary>
    /// The fallback reason already folded into the status line of the running scan, so
    /// a reason carried on every later tick is shown once instead of appended per tick.
    /// Reset for each scan; only touched on the marshalled (UI) thread.
    /// </summary>
    private string? _liveFallbackReason;

    private ScanUiState _currentState = new(
        BackendText: string.Empty,
        ProgressText: string.Empty,
        StatusText: string.Empty,
        IsScanning: false,
        PercentComplete: 0);

    public ScanCoordinator(
        MacScanRunner? scanRunner = null,
        ScanOptions? scanOptions = null,
        Action<Action>? marshalToUi = null)
    {
        _runner = scanRunner ?? RunScanner;
        _marshal = marshalToUi ?? (action => action());
        _options = scanOptions ?? ScanOptions.Default with
        {
            // The scanner throttles against this itself; a quarter second is often enough
            // for a label and cheap enough for a volume walk.
            ProgressInterval = TimeSpan.FromMilliseconds(250),

            // macOS always uses portable enumeration: the NTFS MFT backend is a
            // Windows-only fast path, and asking for Auto here would only produce
            // fallback noise before the portable retry.
            Backend = ScanBackendPreference.Portable,

            // macOS firmlinks present one directory under two paths, and mounts stack
            // unrelated filesystems below any root: count each object once and stay on
            // the root's filesystem, or a whole-disk scan reports multiples of the
            // drive. Allocation is read from the inode, so the map weighs disk usage.
            DeduplicateFileSystemObjects = true,
            StayOnFileSystem = true,
            QueryAllocatedSize = true,

            // The desktop shows the scan as it arrives. Explicitly injected options
            // are left exactly as given so tests stay predictable.
            PublishIntermediateSnapshots = true,
        };

        _controller = new TreemapController(_publisher, new LayoutOptions
        {
            MinCellSize = 2f,
            InnerPadding = 1.5f,

            // Start with immediate children; each detail step adds one generation.
            // Synthetic space blocks shown until the user hides them.
            MaxDepth = TreemapController.MinDetailDepth,
            ShowHeaders = true,
            ShowFreeSpace = true,
            ShowUnknownSpace = true,
        });
    }

    /// <summary>Raised for every state change, on the marshalled thread.</summary>
    public event Action<ScanUiState>? StateChanged;

    public SnapshotPublisher Publisher => _publisher;

    public TreemapController Controller => _controller;

    public ScanUiState CurrentState
    {
        get
        {
            lock (_gate)
            {
                return _currentState;
            }
        }
    }

    public bool IsScanning
    {
        get
        {
            lock (_gate)
            {
                return _scanCts is not null;
            }
        }
    }

    /// <summary>
    /// The in-flight scan, so tests can observe completion instead of polling.
    /// Non-null from <see cref="StartScan"/> until the marshalled finish runs;
    /// null when idle. The task completes only after the finish state has been
    /// applied on the marshalled thread, so with an inline hop awaiting it
    /// guarantees the final state. With a queued hop, drain the queue until the
    /// task completes rather than awaiting on the draining thread.
    /// </summary>
    public Task? ActiveScanTask
    {
        get
        {
            lock (_gate)
            {
                return _activeScanTask;
            }
        }
    }

    /// <summary>
    /// Cell label text, read out of the displayed snapshot, so no side table has to be
    /// kept in step with what was published.
    /// </summary>
    public string ResolveName(int id)
        => _controller.DisplaySnapshot.TryGetNode(id, out TreemapNode node)
            ? node.Name
            : id.ToString(CultureInfo.InvariantCulture);

    public void StartScan(string? rootPath)
    {
        TaskCompletionSource<object?> completion;
        Task worker;
        lock (_gate)
        {
            if (_disposed || _scanCts is not null)
            {
                return;
            }

            // macOS folder names may legitimately lead or trail with spaces, so the
            // text from the picker or argv is preserved exactly. Only a blank input
            // is rejected, without trimming a real path.
            string path = rootPath ?? string.Empty;
            if (string.IsNullOrWhiteSpace(path))
            {
                SetStateLocked(new ScanUiState(
                    _currentState.BackendText,
                    _currentState.ProgressText,
                    "Choose a folder or a volume to scan first.",
                    IsScanning: false,
                    PercentComplete: _currentState.PercentComplete));
                return;
            }

            int generation = ++_generation;
            CancellationTokenSource cts = new();
            _scanCts = cts;
            _liveFallbackReason = null;

            completion = new TaskCompletionSource<object?>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            _activeScanTask = completion.Task;

            SetStateLocked(new ScanUiState(
                "Backend: choosing...",
                string.Empty,
                $"Scanning {path}",
                IsScanning: true,
                PercentComplete: null));

            worker = RunScanAsync(path, generation, cts, completion);
        }

        _ = worker;
    }

    /// <summary>
    /// Runs one scan to its end. Every callback is gated on that scan still being the
    /// current one, so nothing reaches a window that has moved on or gone away.
    /// The <paramref name="completion"/> is signalled only from the marshalled finish,
    /// so <see cref="ActiveScanTask"/> completes after the UI state, never before.
    /// Detail policy: the start hop resets once to the default detail (level 1, no
    /// temporary branch/selection) and locks detail-raising input for the whole scan;
    /// progress ticks never touch the controller, so live previews stay at level 1 until
    /// the marshalled finish unlocks. All controller touches run on the marshalled
    /// (AppKit main queue in production) thread; workers only publish snapshots.
    /// </summary>
    private async Task RunScanAsync(
        string rootPath, int generation, CancellationTokenSource cts,
        TaskCompletionSource<object?> completion)
    {
        try
        {
            // Lock detail-raising input before the single scan-boundary reset to default
            // detail with no temporary branch or selection. One relayout
            // at most here; progress ticks never relayout (see OnScanProgress), so a scan
            // publishing every few hundred milliseconds does not rebuild the tree per tick.
            // This touches the controller, so it runs on the marshalled thread and is
            // gated on this generation still being current.
            Post(() =>
            {
                if (!IsCurrent(generation))
                {
                    return;
                }

                _controller.SetDetailLocked(true);
                bool needsRelayout = _controller.ResetDetailToDefault();
                if (needsRelayout)
                {
                    _controller.Relayout(animate: false);
                }
            });

            // Plain progress sink: unlike WinForms there is no UI sync context to
            // capture, so each tick hops to the marshalled thread explicitly and
            // re-checks its generation there.
            IProgress<ScanProgress> progress = new DirectProgress(
                tick => Post(() => OnScanProgress(generation, tick)));

            // A probe or cancel that landed first must win over the fallback body.
            cts.Token.ThrowIfCancellationRequested();
            if (!IsCurrent(generation))
            {
                throw new OperationCanceledException(cts.Token);
            }

            // No scheduling token: a scan cancelled before it starts still runs and
            // throws from its own cancellation checks.
            ScanResult result = await Task.Run(
                () => _runner(rootPath, _publisher, _options, progress, cts.Token),
                CancellationToken.None).ConfigureAwait(false);

            Post(() =>
            {
                if (IsCurrent(generation))
                {
                    ShowResult(result);
                }
            });
        }
        catch (OperationCanceledException)
        {
            Post(() =>
            {
                if (IsCurrent(generation))
                {
                    SetState(new ScanUiState(
                        "Backend: cancelled",
                        string.Empty,
                        "Scan cancelled. The treemap still shows the previous scan.",
                        IsScanning: true,
                        PercentComplete: 0));
                }
            });
        }
        catch (OutOfMemoryException)
        {
            Post(() =>
            {
                if (IsCurrent(generation))
                {
                    SetState(new ScanUiState(
                        "Backend: none",
                        string.Empty,
                        "Scan failed: out of memory. Try a smaller folder.",
                        IsScanning: true,
                        PercentComplete: 0));
                }
            });
        }
        catch (Exception exception)
        {
            Post(() =>
            {
                if (IsCurrent(generation))
                {
                    SetState(new ScanUiState(
                        "Backend: none",
                        string.Empty,
                        $"Scan failed: {exception.Message}",
                        IsScanning: true,
                        PercentComplete: 0));
                }
            });
        }
        finally
        {
            // Released only now, where the work has stopped: disposing a source whose
            // token a worker may still read turns a cancel into a crash. The state is
            // deliberately untouched here except for the idle flip below: the outcome
            // paths above already set it, and a stale completion must not overwrite a
            // newer scan's display.
            // The hop runs even for a disposed coordinator so the source is never leaked,
            // and the completion is signalled only from that hop, keeping
            // ActiveScanTask/IsScanning consistent: both clear together, then signal.
            // The detail lock belongs to this generation: it is released here on the
            // marshalled thread before the idle state is published, so a stale queued
            // finish never unlocks a newer scan and the host observes unlocked detail
            // together with IsScanning=false. No worker touches the controller.
            void Finish()
            {
                // Capture current-ness before clearing: after the clear IsCurrent is
                // false by definition, which would make every finish look stale.
                bool shouldUnlock = IsCurrent(generation);
                if (shouldUnlock)
                {
                    _controller.SetDetailLocked(false);
                }

                TaskCompletionSource<object?> done;
                lock (_gate)
                {
                    bool ownsScan = ReferenceEquals(_scanCts, cts);
                    if (ownsScan)
                    {
                        _scanCts = null;
                        _activeScanTask = null;
                    }

                    done = completion;
                    if (ownsScan && !_disposed)
                    {
                        SetStateLocked(new ScanUiState(
                            _currentState.BackendText,
                            _currentState.ProgressText,
                            _currentState.StatusText,
                            IsScanning: false,
                            _currentState.PercentComplete));
                    }
                }

                cts.Dispose();
                done.TrySetResult(null);
            }

            try
            {
                _marshal(Finish);
            }
            catch (Exception)
            {
                // A dead UI queue must not leak the source nor hang observers:
                // clear inline and signal, even though no UI update could run.
                lock (_gate)
                {
                    if (ReferenceEquals(_scanCts, cts))
                    {
                        _scanCts = null;
                        _activeScanTask = null;
                    }
                }

                cts.Dispose();
                completion.TrySetResult(null);
            }
        }
    }

    private void OnScanProgress(int generation, ScanProgress tick)
    {
        // Runs on the marshalled thread; the worker hop already happened.
        // Never touches the controller: detail stays at the scan-boundary default (level 1,
        // locked) for the whole scan, so progress ticks only update labels, never relayout.
        if (!IsCurrent(generation))
        {
            return;
        }

        // The scanner announces its backend on its ticks, so the label moves off
        // "choosing" as soon as the attempt begins, and a mid-scan fallback shows
        // here at the transition rather than only in the finished status line.
        string backend = _currentState.BackendText;
        if (tick.ActiveBackend.HasValue)
        {
            string active = DescribeBackend(tick.ActiveBackend.Value);
            backend = tick.FallbackFrom.HasValue
                ? $"Backend: {active} (fell back from {DescribeBackend(tick.FallbackFrom.Value)})"
                : $"Backend: {active}";
        }

        string status = _currentState.StatusText;
        if (!string.IsNullOrEmpty(tick.FallbackReason)
            && !string.Equals(_liveFallbackReason, tick.FallbackReason, StringComparison.Ordinal))
        {
            _liveFallbackReason = tick.FallbackReason;
            status += $" Fell back: {tick.FallbackReason}";
        }

        // Determinate only while the scan reports a discovery estimate;
        // otherwise the host animates indeterminately for the whole active scan.
        // ScanProgress.PercentComplete is a nullable 0..99 estimate until
        // Finished reports 100; a non-finished tick claiming 100 is clamped
        // back to 99 so the display never shows full before the accepted finish.
        int? percent;
        if (tick.PercentComplete.HasValue)
        {
            int clamped = Math.Clamp(tick.PercentComplete.Value, 0, 100);
            if (tick.Phase != ScanPhase.Finished && clamped >= 100)
            {
                clamped = 99;
            }

            percent = clamped;
        }
        else
        {
            percent = null;
        }

        string progress = tick.RepresentedBytesScanned.HasValue
            ? $"{DescribePhase(tick.Phase)} - {tick.EntriesScanned:N0} entries, " +
              $"{SizeFormat.FormatBytes(tick.RepresentedBytesScanned.Value)} allocated " +
              $"({SizeFormat.FormatBytes(tick.BytesScanned)} apparent)"
            : $"{DescribePhase(tick.Phase)} - {tick.EntriesScanned:N0} entries, {SizeFormat.FormatBytes(tick.BytesScanned)} apparent";

        SetState(new ScanUiState(
            backend,
            progress,
            status,
            IsScanning: true,
            percent));
    }

    /// <summary>
    /// Reports what the scan produced: which backend answered, why a faster one was
    /// abandoned, and how much is missing. Counts, not paths. Sizes share
    /// <see cref="SizeFormat"/> with tooltips and labels so every surface agrees. The
    /// two sizes are labelled because they answer different questions: the apparent
    /// total is what the files' lengths add up to, while the allocated total is what
    /// the map weighed (known allocations, including known-zero sparse files, counted
    /// once per object). The allocated sum counts shared extents per file, so it is
    /// not exclusive container usage and is never presented as one.
    /// </summary>
    private void ShowResult(ScanResult result)
    {
        string backend = result.FallbackFrom is { } abandoned
            ? $"Backend: {DescribeBackend(result.Backend)} (fell back from {DescribeBackend(abandoned)})"
            : $"Backend: {DescribeBackend(result.Backend)}";

        int errors = 0;
        int warnings = 0;
        string? firstWarning = null;
        foreach (ScanDiagnostic diagnostic in result.Diagnostics)
        {
            if (diagnostic.Severity == ScanDiagnosticSeverity.Error)
            {
                errors++;
            }
            else if (diagnostic.Severity == ScanDiagnosticSeverity.Warning)
            {
                warnings++;
                firstWarning ??= diagnostic.Message;
            }
        }

        // An accepted finish owns the display at full, consistently with
        // ScanProgress.Finished: complete or incomplete, the scan ran to its
        // end. The incomplete warning and the residual unaccounted block stay
        // in the status line and the map. Only cancellation and failure reset
        // to zero, in their own handlers.
        string status =
            $"Finished in {result.Duration.TotalSeconds:F1}s - {result.FileCount:N0} files, " +
            $"{result.DirectoryCount:N0} folders. " +
            $"Allocated size {SizeFormat.FormatBytes(result.TotalPhysicalSize)}; " +
            $"Apparent size {SizeFormat.FormatBytes(result.TotalLogicalSize)} (allocated sum counts shared extents per file).";

        if (!string.IsNullOrEmpty(result.FallbackReason))
        {
            status += $" Fell back: {result.FallbackReason}";
        }

        if (errors > 0)
        {
            status += $" {errors} {(errors == 1 ? "entry" : "entries")} could not be read.";
        }

        if (warnings > 0)
        {
            status += $" {warnings} scanner {(warnings == 1 ? "warning" : "warnings")}: {firstWarning}";
        }

        if (result.SuppressedDiagnostics > 0)
        {
            status += $" {result.SuppressedDiagnostics} further problems not listed.";
        }

        if (!result.IsComplete)
        {
            status += $" Incomplete: {result.IncompleteReason ?? "part of the tree is missing"}.";
        }

        SetState(new ScanUiState(backend, string.Empty, status, IsScanning: true, PercentComplete: 100));
    }

    /// <summary>Asks the running scan to stop. It does not wait for it.</summary>
    public void CancelScan()
    {
        CancellationTokenSource? cts;
        lock (_gate)
        {
            cts = _scanCts;
            if (_disposed || cts is null)
            {
                return;
            }

            SetStateLocked(new ScanUiState(
                _currentState.BackendText,
                _currentState.ProgressText,
                "Cancelling...",
                IsScanning: true,
                _currentState.PercentComplete));
        }

        RequestCancel(cts);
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
        }

        // Closing asks and carries on: a window that waits for a volume walk looks hung.
        CancellationTokenSource? cts;
        lock (_gate)
        {
            cts = _scanCts;
        }

        RequestCancel(cts);
    }

    /// <summary>
    /// True while <paramref name="generation"/> is still the running operation. A tick from
    /// a finished scan is dropped rather than re-filling a state that was cleared.
    /// </summary>
    private bool IsCurrent(int generation)
    {
        lock (_gate)
        {
            return !_disposed && _scanCts is not null && generation == _generation;
        }
    }

    /// <summary>Hops to the marshalled thread unless teardown has started.</summary>
    private void Post(Action action)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
        }

        _marshal(action);
    }

    private void SetState(ScanUiState state)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            SetStateLocked(state);
        }
    }

    private void SetStateLocked(ScanUiState state)
    {
        _currentState = state;
        StateChanged?.Invoke(state);
    }

    private Task<ScanResult> RunScanner(
        string rootPath,
        SnapshotPublisher publisher,
        ScanOptions options,
        IProgress<ScanProgress> progress,
        CancellationToken cancellationToken)
        => _scanner.ScanAsync(rootPath, publisher, options, progress, cancellationToken);

    /// <summary>
    /// Cancellation only requests; the scan's own continuation disposes the source.
    /// </summary>
    private static void RequestCancel(CancellationTokenSource? source)
    {
        if (source is null)
        {
            return;
        }

        try
        {
            source.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The scan ended between the check and the call.
        }
    }

    public static string DescribeBackend(ScanBackend backend)
        => backend == ScanBackend.NtfsMft ? "NTFS MFT" : "portable";

    public static string DescribePhase(ScanPhase phase) => phase switch
    {
        ScanPhase.Starting => "Starting",
        ScanPhase.IndexingFolders => "Indexing folders",
        ScanPhase.Enumerating => "Reading files",
        ScanPhase.Building => "Building the tree",
        ScanPhase.Publishing => "Publishing",
        ScanPhase.Finished => "Finished",
        _ => phase.ToString(),
    };

    /// <summary>
    /// Progress sink without a captured context: AppKit installs none, so the
    /// coordinator hops explicitly instead of relying on <see cref="Progress{T}"/>.
    /// </summary>
    private sealed class DirectProgress(Action<ScanProgress> onReport) : IProgress<ScanProgress>
    {
        public void Report(ScanProgress value) => onReport(value);
    }
}
