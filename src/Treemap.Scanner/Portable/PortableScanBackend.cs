using System.Runtime.ExceptionServices;

namespace Treemap.Scanning;

/// <summary>
/// The universal scanner: streams <see cref="DirectoryInfo"/> enumerations across a fixed
/// pool of workers. The NTFS backend obeys the same rules, so a fallback does not change
/// what the user sees.
/// </summary>
/// <remarks>
/// Directories are streamed one at a time, links are recorded but never followed,
/// hidden and system entries are included unless a caller asks otherwise, and empty
/// directories and zero-byte files all survive into the tree. The scan root is the one
/// thing that must work: if it is missing, unreadable or a link, the scan throws,
/// because there is no such thing as a treemap of nothing.
/// </remarks>
internal sealed class PortableScanBackend : IScanBackend
{
    // The enumerator's own default skips hidden and system entries, which is exactly the
    // kind of silent omission this scanner refuses. There is no options-only overload of
    // EnumerateFileSystemInfos, so every call passes a "*" pattern beside it.
    private static readonly EnumerationOptions Enumeration = new()
    {
        RecurseSubdirectories = false,
        AttributesToSkip = FileAttributes.None,
        IgnoreInaccessible = false,
        ReturnSpecialDirectories = false,
        MatchType = MatchType.Simple,
        MatchCasing = MatchCasing.PlatformDefault,
    };

    /// <summary>
    /// Native metadata reader (macOS lstat) for identity policy, or null. Tests pass a
    /// scripted map; production passes the live binding on macOS and null elsewhere.
    /// </summary>
    private readonly IFileMetadataProvider? _metadata;

    public PortableScanBackend(IFileMetadataProvider? metadataProvider = null)
    {
        _metadata = metadataProvider;
    }

    public ScanBackend Id => ScanBackend.Portable;

    public bool TryRun(ScanRequest request, ScanCollector collector, out string? failureReason)
    {
        // Nothing can fall back from here, so this backend never declines.
        failureReason = null;

        VerifyRoot(request.RootPath);
        NativePolicy? policy = CreatePolicy(request, collector);

        DirectoryWorkQueue queue = new();
        if (policy is not null)
        {
            // The root identity was claimed in CreatePolicy; the queued work carries
            // it so the worker revalidates the path before opening it (a symlink
            // swapped in between queue and dequeue must not be followed).
            queue.Enqueue(
                new DirectoryInfo(ScanPath.Normalize(request.RootPath)), 0,
                policy.RootIdentity);
        }
        else
        {
            queue.Enqueue(new DirectoryInfo(ScanPath.Normalize(request.RootPath)), 0);
        }

        Task[] workers = new Task[request.Options.MaxParallelism];
        for (int i = 0; i < workers.Length; i++)
        {
            workers[i] = Task.Factory.StartNew(
                () => RunWorker(queue, request, collector, policy),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
        }

        // Every worker is joined before anything is rethrown, so a failure in one cannot
        // leave the others walking a tree nobody will read. The first failure is the one
        // the caller sees, and stopping the queue ends the rest of the walk.
        ExceptionDispatchInfo? failure = null;
        foreach (Task worker in workers)
        {
            try
            {
                worker.GetAwaiter().GetResult();
            }
            catch (Exception exception)
            {
                failure ??= ExceptionDispatchInfo.Capture(exception);
                queue.Stop();
            }
        }

        failure?.Throw();

        // One bounded warning per exclusion kind, after every worker joined so the
        // counts are final. Nothing per alias: a firmlinked volume would flood the
        // budget with hundreds of thousands of identical notes.
        policy?.Summarize(collector);
        return true;
    }

    /// <summary>
    /// Native identity policy for one scan, or null for the exact legacy walk. Needs the
    /// root's own device as the stay-on-filesystem basis and claims the root identity so
    /// an alias looping back to it is recognised.
    /// </summary>
    /// <remarks>
    /// Strict when requested: if the caller asked for deduplication or stay-on-filesystem
    /// and no metadata reader exists, the scan fails with <see cref="NotSupportedException"/>
    /// rather than silently counting twice; if the root's own metadata will not read, the
    /// scan fails with <see cref="IOException"/> before any enumeration starts, so no
    /// policy is falsely claimed and no overcount is produced. Callers that never asked
    /// for identity policy (both flags off) keep the exact legacy walk. Per-entry
    /// metadata failures during the walk stay diagnostic/incomplete (the entry is left
    /// out, never re-read through a possibly-raced managed handle), but the root is the
    /// one thing that must work.
    /// </remarks>
    private NativePolicy? CreatePolicy(ScanRequest request, ScanCollector collector)
    {
        bool dedupe = request.Options.DeduplicateFileSystemObjects;
        bool stay = request.Options.StayOnFileSystem;

        if (!dedupe && !stay)
        {
            return null;
        }

        if (_metadata is null)
        {
            throw new NotSupportedException(
                "Native file identity is unavailable on this platform, so the requested " +
                "deduplication/stay-on-filesystem policy cannot be honoured. Scan without " +
                "DeduplicateFileSystemObjects and StayOnFileSystem for the legacy per-name walk.");
        }

        if (!_metadata.TryGetMetadata(ScanPath.Normalize(request.RootPath), out FileMetadata root))
        {
            throw new IOException(
                $"Native file identity for the scan root '{request.RootPath}' could not be read, so the requested deduplication/stay-on-filesystem policy cannot be honoured. No enumeration was started.");
        }

        if (root.IsSymbolicLink)
        {
            throw new IOException($"The scan root '{request.RootPath}' is a link. Scan the directory it points to instead.");
        }

        if (!root.IsDirectory)
        {
            throw new IOException($"The scan root '{request.RootPath}' is not a directory.");
        }

        FileSystemIdentity rootIdentity = new(root.Device, root.Inode);
        if (dedupe)
        {
            // Fresh collector per scan, so this always succeeds unless an explicit
            // memory budget refused the identity reservation; the walk stops immediately
            // on ShouldStop either way, so the return is not branched here.
            collector.TryClaimDirectory(rootIdentity);
        }

        return new NativePolicy(_metadata, dedupe, stay, root.Device, rootIdentity);
    }

    /// <summary>Per-scan native policy: the reader, which checks run, and the root device.</summary>
    private sealed class NativePolicy(
        IFileMetadataProvider provider, bool deduplicate, bool stayOnFileSystem, long rootDevice,
        FileSystemIdentity rootIdentity)
    {
        public IFileMetadataProvider Provider { get; } = provider;

        public bool Deduplicate { get; } = deduplicate;

        public bool StayOnFileSystem { get; } = stayOnFileSystem;

        public long RootDevice { get; } = rootDevice;

        public FileSystemIdentity RootIdentity { get; } = rootIdentity;

        public void Summarize(ScanCollector collector) => collector.ReportDedupeSummary();
    }

    private static void RunWorker(DirectoryWorkQueue queue, ScanRequest request, ScanCollector collector, NativePolicy? policy)
    {
        while (queue.TryTake(collector, request.CancellationToken, out DirectoryWorkQueue.Work work))
        {
            try
            {
                ScanDirectory(queue, work, request, collector, policy);
            }
            catch
            {
                // End the walk here rather than letting it run on until the parent has
                // joined every worker: work whose result nobody will read is wasted, and
                // cancellation should reach the other workers immediately.
                queue.Stop();
                throw;
            }
            finally
            {
                queue.Complete();
            }
        }
    }

    private static void ScanDirectory(
        DirectoryWorkQueue queue,
        DirectoryWorkQueue.Work work,
        ScanRequest request,
        ScanCollector collector,
        NativePolicy? policy)
    {
        CancellationToken cancellationToken = request.CancellationToken;
        ScanOptions options = request.Options;
        string prefix = RelativePrefix(work.Directory.FullName, request.RootPath);

        // Opening an enumeration is the expensive part, and the budget may have been spent
        // by another worker since this directory was queued.
        if (ShouldStop(queue, collector))
        {
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (policy is not null && !RevalidateQueuedDirectory(work, policy, collector))
        {
            // The path changed between queue and dequeue (symlink swapped in, kind
            // changed, identity moved, device moved, or unreadable): refused without
            // following anything. The folder placeholder added at the parent stays as
            // an empty folder; the diagnostic or bounded summary says why.
            return;
        }

        using IEnumerator<FileSystemInfo> entries = Enumerate(work.Directory, collector, out bool failed);
        if (failed)
        {
            return;
        }

        while (true)
        {
            // Checked per entry, not only per directory: entries that are skipped or fail
            // an attribute read cost no budget of their own, so a directory full of them
            // would otherwise keep walking long after the budget was gone.
            if (ShouldStop(queue, collector))
            {
                return;
            }

            bool moved;
            try
            {
                moved = entries.MoveNext();
            }
            catch (Exception exception) when (ScanFailure.IsRecoverable(exception))
            {
                // The subtree is simply absent. One locked directory must not end a scan
                // of the whole tree, so this is a diagnostic and the result is partial.
                collector.AddDiagnostic(work.Directory.FullName, ScanFailure.Describe(exception));
                return;
            }

            if (!moved)
            {
                return;
            }

            FileSystemInfo entry = entries.Current;
            cancellationToken.ThrowIfCancellationRequested();
            collector.Report(ScanPhase.Enumerating, entry.FullName);

            // A progress callback is caller code: it may cancel, and an exception thrown
            // by one must not be mistaken for an unreadable directory.
            cancellationToken.ThrowIfCancellationRequested();

            if (policy is not null)
            {
                // Native identity walk: one lstat answers kind, identity and both
                // sizes, so nothing here follows a link or opens a file.
                if (!ScanEntryNative(queue, work, request, collector, policy, entry, prefix))
                {
                    return;
                }

                continue;
            }

            FileAttributes attributes;
            try
            {
                attributes = entry.Attributes;
            }
            catch (Exception exception) when (ScanFailure.IsRecoverable(exception))
            {
                collector.AddDiagnostic(entry.FullName, ScanFailure.Describe(exception));
                continue;
            }

            // Windows normally hides a cloud folder's reparse point, but shows it on the
            // folder the provider syncs into. Taking that for a link would leave out
            // everything in it.
            if ((attributes & FileAttributes.ReparsePoint) != 0 &&
                Windows.ReparseTags.Read(entry.FullName) is { } tag &&
                Windows.ReparseTags.HoldsContent(tag))
            {
                attributes &= ~FileAttributes.ReparsePoint;
            }

            if ((attributes & options.SkipAttributes) != 0)
            {
                continue;
            }

            bool isDirectory = (attributes & FileAttributes.Directory) != 0;
            bool isLink = (attributes & FileAttributes.ReparsePoint) != 0;

            long logical = 0;
            long physical = 0;

            if (isLink)
            {
                // Following a link means reading - and allocating - for something that is
                // not part of this tree. The entry keeps its name and reports zero, which
                // is what a link is.
                collector.AddDiagnostic(
                    entry.FullName,
                    "Link recorded but not followed; the entry contributes no bytes.",
                    ScanDiagnosticSeverity.Warning);
            }
            else if (!isDirectory &&
                     !TryReadFile((FileInfo)entry, options, collector, out logical, out physical))
            {
                continue;
            }

            if (!collector.TryAdd(ScanPath.Join(prefix, entry.Name),
                    isDirectory ? NodeKind.Folder : NodeKind.File,
                    logical,
                    physical))
            {
                // The budget is spent. Stop the walk rather than draining the remaining
                // directories to find out nothing fits.
                queue.Stop();
                return;
            }

            if (!isDirectory || isLink)
            {
                continue;
            }

            if (work.Depth + 1 > options.MaxDepth)
            {
                collector.MarkIncomplete($"Stopped descending at depth {work.Depth}, the configured maximum.");
                continue;
            }

            queue.Enqueue((DirectoryInfo)entry, work.Depth + 1);
        }
    }

    /// <summary>
    /// Re-reads no-follow native metadata for a queued directory before opening it.
    /// Directory enumeration is an observation, not an atomic snapshot, but the obvious
    /// queued symlink replacement must not be followed: a path that has become a link
    /// or non-directory, changed identity or device, or will not read is refused. The
    /// caller keeps the already-recorded empty folder placeholder and reports the
    /// reason; the replacement target is never enumerated.
    /// </summary>
    /// <returns>True when the directory may be enumerated; false when it was refused.</returns>
    private static bool RevalidateQueuedDirectory(
        DirectoryWorkQueue.Work work,
        NativePolicy policy,
        ScanCollector collector)
    {
        if (!policy.Provider.TryGetMetadata(work.Directory.FullName, out FileMetadata current))
        {
            collector.AddDiagnostic(
                work.Directory.FullName,
                "This directory could not be re-read before enumeration, so its contents were left out.");
            return false;
        }

        if (current.IsSymbolicLink)
        {
            collector.NoteSkippedLink(work.Directory.FullName);
            return false;
        }

        if (!current.IsDirectory)
        {
            collector.AddDiagnostic(
                work.Directory.FullName,
                "This entry changed kind while it was being scanned, so its contents were left out.");
            return false;
        }

        if (policy.StayOnFileSystem && current.Device != policy.RootDevice)
        {
            collector.NoteCrossDeviceSkip();
            return false;
        }

        if (policy.Deduplicate && work.ExpectedIdentity.HasValue)
        {
            FileSystemIdentity expected = work.ExpectedIdentity.Value;
            if (current.Device != expected.Device || current.Inode != expected.Inode)
            {
                collector.AddDiagnostic(
                    work.Directory.FullName,
                    "This directory changed while it was being scanned, so its contents were left out.");
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// One entry through native metadata. False means the shared budget is spent and the
    /// walk must stop; true means the loop continues with the next entry. Never follows a
    /// link and never opens a file: kind, identity and both sizes come from one lstat,
    /// and an entry whose metadata will not read is reported and left out rather than
    /// re-read through a possibly-raced managed handle.
    /// </summary>
    private static bool ScanEntryNative(
        DirectoryWorkQueue queue,
        DirectoryWorkQueue.Work work,
        ScanRequest request,
        ScanCollector collector,
        NativePolicy policy,
        FileSystemInfo entry,
        string prefix)
    {
        ScanOptions options = request.Options;

        if (options.SkipAttributes != FileAttributes.None)
        {
            FileAttributes attributes;
            try
            {
                attributes = entry.Attributes;
            }
            catch (Exception exception) when (ScanFailure.IsRecoverable(exception))
            {
                collector.AddDiagnostic(entry.FullName, ScanFailure.Describe(exception));
                return true;
            }

            if ((attributes & options.SkipAttributes) != 0)
            {
                return true;
            }
        }

        if (!policy.Provider.TryGetMetadata(entry.FullName, out FileMetadata meta))
        {
            collector.AddDiagnostic(entry.FullName, "Metadata for this entry could not be read, so it was left out.");
            return true;
        }

        string relative = ScanPath.Join(prefix, entry.Name);

        if (meta.IsSymbolicLink)
        {
            // Following a link means reading - and allocating - for something that is
            // not part of this tree. The entry keeps its name and reports zero, which
            // is what a link is. The kind comes from managed attributes, which never
            // follow to a target here; when even that will not read, the zero entry
            // is recorded as a file.
            bool linkIsDirectory = false;
            try
            {
                linkIsDirectory = (entry.Attributes & FileAttributes.Directory) != 0;
            }
            catch (Exception exception) when (ScanFailure.IsRecoverable(exception))
            {
            }

            collector.NoteSkippedLink(entry.FullName);
            if (!collector.TryAdd(
                    relative,
                    linkIsDirectory ? NodeKind.Folder : NodeKind.File,
                    0, 0))
            {
                queue.Stop();
                return false;
            }

            return true;
        }

        if (meta.IsDirectory)
        {
            FileSystemIdentity identity = new(meta.Device, meta.Inode);

            if (!collector.TryAdd(relative, NodeKind.Folder, 0, 0))
            {
                queue.Stop();
                return false;
            }

            if (policy.StayOnFileSystem && meta.Device != policy.RootDevice)
            {
                collector.NoteCrossDeviceSkip();
                return true;
            }

            if (policy.Deduplicate && !collector.TryClaimDirectory(identity))
            {
                // False is either a firmlinked alias or an explicit-budget refusal to
                // retain another identity. Duplicates stay silent apart from the bounded
                // summary; a spent budget stops the walk at the next ShouldStop, and an
                // already-stopped walk stops now rather than queueing more work.
                if (collector.ShouldStop())
                {
                    queue.Stop();
                    return false;
                }

                collector.NoteDuplicateDirectory();
                return true;
            }

            if (work.Depth + 1 > options.MaxDepth)
            {
                collector.MarkIncomplete($"Stopped descending at depth {work.Depth}, the configured maximum.");
                return true;
            }

            if (entry is DirectoryInfo subdirectory)
            {
                queue.Enqueue(subdirectory, work.Depth + 1, policy.Deduplicate ? identity : null);
            }
            else
            {
                // The object changed kind between the listing and the metadata read.
                // It was recorded as a folder; its contents are not walked on a guess.
                collector.AddDiagnostic(entry.FullName, "This entry changed kind while it was being scanned, so its contents were left out.");
            }

            return true;
        }

        if (meta.IsRegularFile)
        {
            // Stay-on-filesystem applies to files as well as directories: a regular file
            // reporting another device must not charge the root volume's ledger.
            // Links and specials already contribute zero, so
            // only regular files need this gate before their bytes are accepted.
            if (policy.StayOnFileSystem && meta.Device != policy.RootDevice)
            {
                collector.NoteCrossDeviceSkip();
                if (!collector.TryAdd(relative, NodeKind.File, 0, 0))
                {
                    queue.Stop();
                    return false;
                }

                return true;
            }

            long logical = meta.Size < 0 ? 0 : meta.Size;

            // A known allocation - including a known zero for a fully sparse file, which
            // must weigh zero rather than fall back to the apparent size. With
            // QueryAllocatedSize off the scan is intentionally logical, so no weight is
            // recorded and the legacy fallback applies.
            long physical;
            long? weight;
            if (options.QueryAllocatedSize)
            {
                physical = meta.AllocatedBytes;
                weight = physical;
            }
            else
            {
                physical = 0;
                weight = null;
            }

            FileSystemIdentity? identity = policy.Deduplicate
                ? new FileSystemIdentity(meta.Device, meta.Inode)
                : null;

            if (!collector.TryAdd(
                    relative, NodeKind.File, logical, physical,
                    layoutWeight: weight, fileIdentity: identity))
            {
                queue.Stop();
                return false;
            }

            return true;
        }

        // Sockets, fifos, device nodes and anything else that is neither file, folder
        // nor link: no contents exist to read, and none are. The name stays visible as
        // a zero entry; the count rides the bounded summary, not a per-entry note.
        collector.NoteSpecialFile();
        if (!collector.TryAdd(relative, NodeKind.File, 0, 0))
        {
            queue.Stop();
            return false;
        }

        return true;
    }

    /// <summary>
    /// Ends the walk when the shared budget is gone, so every worker stops for the same
    /// reason at the same places instead of only where an entry happens to cost something.
    /// </summary>
    private static bool ShouldStop(DirectoryWorkQueue queue, ScanCollector collector)
    {
        if (!collector.ShouldStop())
        {
            return false;
        }

        queue.Stop();
        return true;
    }

    /// <summary>
    /// Opens the enumeration, reporting an unreadable directory instead of throwing. The
    /// enumerator is returned rather than enumerated here, so a failure to open stays
    /// distinguishable from a failure part way through a working stream.
    /// </summary>
    private static IEnumerator<FileSystemInfo> Enumerate(
        DirectoryInfo directory,
        ScanCollector collector,
        out bool failed)
    {
        try
        {
            IEnumerator<FileSystemInfo> enumerator =
                directory.EnumerateFileSystemInfos("*", Enumeration).GetEnumerator();

            failed = false;
            return enumerator;
        }
        catch (Exception exception) when (ScanFailure.IsRecoverable(exception))
        {
            collector.AddDiagnostic(directory.FullName, ScanFailure.Describe(exception));
            failed = true;
            return EmptyEnumerator();
        }
    }

    private static IEnumerator<FileSystemInfo> EmptyEnumerator()
    {
        yield break;
    }

    private static bool TryReadFile(
        FileInfo file,
        ScanOptions options,
        ScanCollector collector,
        out long logical,
        out long physical)
    {
        logical = 0;
        physical = 0;

        try
        {
            logical = file.Length < 0 ? 0 : file.Length;

            if (options.QueryAllocatedSize)
            {
                physical = AllocatedSize.Read(file.FullName, out bool available);
                if (!available)
                {
                    collector.NoteAllocationUnavailable(
                        "Allocated size is unavailable on this platform, so physical sizes report 0 and the layout falls back to the logical size.");
                }
            }

            return true;
        }
        catch (Exception exception) when (ScanFailure.IsRecoverable(exception))
        {
            collector.AddDiagnostic(file.FullName, ScanFailure.Describe(exception));
            return false;
        }
    }

    /// <summary>
    /// Fails loudly when the root itself is unusable. Everything below the root is a
    /// diagnostic instead, because a scan that cannot read one branch can still say a
    /// great deal about the rest.
    /// </summary>
    private static void VerifyRoot(string rootPath)
    {
        string full = ScanPath.Normalize(rootPath);
        FileAttributes attributes;

        try
        {
            // DirectoryInfo.Attributes returns -1 for a missing path instead of
            // throwing, which then misreads as a link. File.GetAttributes throws
            // the missing/access error instead.
            attributes = File.GetAttributes(full);
        }
        catch (Exception exception) when (exception is DirectoryNotFoundException or FileNotFoundException)
        {
            throw new DirectoryNotFoundException($"The scan root '{rootPath}' does not exist.", exception);
        }

        if ((attributes & FileAttributes.Directory) == 0)
        {
            throw new IOException($"The scan root '{rootPath}' is not a directory.");
        }

        if ((attributes & FileAttributes.ReparsePoint) != 0)
        {
            // Descending through a link at the root is the one place the walk could leave
            // the tree the caller chose, or revisit itself. Refuse rather than guess.
            throw new IOException($"The scan root '{rootPath}' is a link. Scan the directory it points to instead.");
        }

        // Opening the enumeration is the real readability test; Attributes only stats.
        // Whatever this throws - UnauthorizedAccessException above all - is the caller's
        // problem, not something to hide in a diagnostics list.
        using IEnumerator<FileSystemInfo> probe = new DirectoryInfo(full).EnumerateFileSystemInfos("*", Enumeration).GetEnumerator();
        probe.MoveNext();
    }

    /// <summary>
    /// The path of a directory below the root, or an empty string for the root itself.
    /// <see cref="ScanPath.Join"/> owns the separator.
    /// </summary>
    private static string RelativePrefix(string directoryPath, string rootPath)
    {
        string relative = Path.GetRelativePath(ScanPath.Normalize(rootPath), ScanPath.Normalize(directoryPath));
        return relative.Length == 0 || relative == "." ? string.Empty : relative;
    }
}
