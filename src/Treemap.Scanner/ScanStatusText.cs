namespace Treemap.Scanning;

/// <summary>
/// Scan status wording shared by the desktop hosts, so both describe the same outcome
/// the same way. Each host keeps only what genuinely differs: its size headline and
/// platform-specific notes.
/// </summary>
public static class ScanStatusText
{
    public const string ChooseRoot = "Choose a folder or a volume to scan first.";
    public const string ChoosingBackend = "Backend: choosing...";
    public const string CancelledBackend = "Backend: cancelled";
    public const string NoBackend = "Backend: none";
    public const string Cancelling = "Cancelling...";
    public const string Cancelled = "Scan cancelled. The treemap still shows the previous scan.";
    public const string OutOfMemory = "Scan failed: out of memory. Try a smaller folder.";

    public static string Scanning(string rootPath) => $"Scanning {rootPath}";

    public static string Failed(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return $"Scan failed: {exception.Message}";
    }

    public static string FellBack(string reason) => $" Fell back: {reason}";

    /// <summary>The backend line, naming the abandoned backend after a fallback.</summary>
    public static string Backend(ScanBackend active, ScanBackend? fallbackFrom)
        => fallbackFrom is { } abandoned
            ? $"Backend: {DescribeBackend(active)} (fell back from {DescribeBackend(abandoned)})"
            : $"Backend: {DescribeBackend(active)}";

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
    /// The percentage to display, or null while progress is unknown. An unfinished tick
    /// is held at 99 so no host shows full before the accepted finish.
    /// </summary>
    public static int? DisplayPercent(ScanProgress tick)
        => tick.PercentComplete is { } percent
            ? Math.Clamp(percent, 0, tick.Phase == ScanPhase.Finished ? 100 : 99)
            : null;

    /// <summary>
    /// The finished status line. <paramref name="sizes"/> is the host's own size wording,
    /// inserted after the folder count. Counts, not paths.
    /// </summary>
    public static string Finished(ScanResult result, string sizes, bool includeWarnings = false)
    {
        ArgumentNullException.ThrowIfNull(result);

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

        string status =
            $"Finished in {result.Duration.TotalSeconds:F1}s - {result.FileCount:N0} files, " +
            $"{result.DirectoryCount:N0} folders{sizes}";

        if (!string.IsNullOrEmpty(result.FallbackReason))
        {
            status += FellBack(result.FallbackReason);
        }

        if (errors > 0)
        {
            status += $" {errors} {(errors == 1 ? "entry" : "entries")} could not be read.";
        }

        if (includeWarnings && warnings > 0)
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

        return status;
    }
}
