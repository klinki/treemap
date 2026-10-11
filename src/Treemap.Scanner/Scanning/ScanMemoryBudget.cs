namespace Treemap.Scanning;

/// <summary>Workspace estimates, separate from the external process cap.</summary>
/// <remarks>
/// Two cost models, one per storage phase. Before the collector spills, entries are
/// retained as full relative-path strings plus mutable tree nodes, so the estimate
/// charges the string, the entry and the per-level nodes the entry's folders need.
/// After the spill, file names live in the store's temp files and only directories
/// stay in managed heap, so a file costs its row reference plus its amortised share
/// of the disk identity slot. Both models are deliberately plain upper bounds of the
/// actual retention, not predictions of total process memory.
/// </remarks>
internal static class ScanMemoryBudget
{
    public static long ResolveLimit(ScanOptions options)
    {
        long available = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        long remaining = Math.Max(0, available - GC.GetTotalMemory(false));

        // Leave half the remaining heap for construction, retained UI snapshots, and
        // allocations outside the scanner. Measure only once, before discovery.
        // This is the GC policy default memory guard the scan works under: an explicit
        // MemoryBudgetBytes only ever lowers it, never raises it.
        long automatic = remaining / 2;
        return options.MemoryBudgetBytes is { } configured ? Math.Min(configured, automatic) : automatic;
    }

    /// <summary>
    /// Managed-heap cost of retaining one entry before the disk spill: the entry, its
    /// relative-path string, and one mutable node plus one prefix string per folder
    /// level it passes through. Levels are charged individually because each folder
    /// really does retain its own prefix string until the spill frees them.
    /// </summary>
    public static long EstimateEntry(string path)
    {
        long estimate = 192L + (2L * path.Length);
        bool hasSegment = false;
        for (int i = 0; i < path.Length; i++)
        {
            if (path[i] == Path.DirectorySeparatorChar || path[i] == Path.AltDirectorySeparatorChar)
            {
                if (hasSegment)
                {
                    // A backend may omit parent entries. Each inferred folder retains
                    // a mutable node, a sibling-index entry and its own prefix string.
                    estimate += 128L + (2L * i);
                    hasSegment = false;
                }
            }
            else
            {
                hasSegment = true;
            }
        }

        return estimate;
    }

    /// <summary>
    /// Managed-heap cost of one file once entries spill to disk: a row reference in
    /// its directory plus the amortised open-addressing slot of the disk identity
    /// index. The name itself lives in the store's temp files, so length barely
    /// matters; the small length term covers the transient encode buffer.
    /// </summary>
    public static long EstimateSpilledEntry(int nameLength)
        => 48L + Math.Max(0, nameLength);

    /// <summary>
    /// Managed-heap cost of retaining one directory in the spill-phase skeleton: its
    /// segment name, the sibling-index entry and the child lists.
    /// </summary>
    public static long EstimateSpilledDirectory(int nameLength, int rootPathLength)
        => 128L + (2L * Math.Max(0, nameLength)) + (2L * Math.Max(0, rootPathLength));

    public static long EstimateDiagnostic(string path, string message)
        => 256L + (2L * path.Length) + (2L * message.Length);
}
