using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Treemap.Scanning;

/// <summary>
/// One directory of a spilled scan. Directories stay in managed heap while file names
/// live in the store: directory counts are orders of magnitude below file counts, and
/// navigation needs the skeleton without touching the disk.
/// </summary>
internal sealed class ScanDirectoryNode
{
    public ScanDirectoryNode(string name, int ord, int id, int parentOrd)
    {
        Name = name;
        Ord = ord;
        Id = id;
        ParentOrd = parentOrd;
    }

    /// <summary>Single segment name, the only path text retained per directory.</summary>
    public string Name { get; }

    public int Ord { get; }

    /// <summary>Stable scan id from the identity map.</summary>
    public int Id { get; }

    public int ParentOrd { get; }

    /// <summary>Child directories by segment name. Null until the first child arrives.</summary>
    public Dictionary<string, ScanDirectoryNode>? ChildDirs { get; set; }

    /// <summary>File record rows owned by this directory, in append order.</summary>
    public List<int> FileRows { get; } = [];

    /// <summary>Child directory ordinals, in append order.</summary>
    public List<int> ChildDirOrds { get; } = [];

    /// <summary>Aggregated subtree sizes, maintained incrementally at insert.</summary>
    public long LogicalSize { get; set; }

    /// <summary>Aggregated subtree sizes, maintained incrementally at insert.</summary>
    public long PhysicalSize { get; set; }

    public DateTimeOffset? LastWriteTime { get; set; }
}

/// <summary>
/// Append-only disk storage for spilled scan entries. File names and file records live
/// in two temp files; managed heap keeps only the directory skeleton, per-directory
/// row lists and the identity slots. Writers append through buffered streams under the
/// collector's gate; every read is a position-independent <see cref="RandomAccess"/>
/// call on a dedicated read handle, so render, filter and scan threads read
/// concurrently without sharing a stream position.
/// </summary>
internal sealed class ScanDiskStore : IDisposable
{
    /// <summary>Fixed record size: id, parent ordinal, name offset, name length, logical, physical, ticks, reserved.</summary>
    public const int RecordSize = 48;

    private readonly string _directory;
    private readonly FileStream _recordsAppend;
    private readonly FileStream _namesAppend;
    private readonly Lock _gate = new();
    private long _rowCount;
    private long _namesLength;
    private bool _disposed;

    private ScanDiskStore(string directory, FileStream recordsAppend, FileStream namesAppend)
    {
        _directory = directory;
        _recordsAppend = recordsAppend;
        _namesAppend = namesAppend;
    }

    public string RecordsPath { get; private set; } = string.Empty;

    public string NamesPath { get; private set; } = string.Empty;

    public static ScanDiskStore Create()
    {
        string directory = Path.Combine(
            Path.GetTempPath(), "treemap-scan-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string recordsPath = Path.Combine(directory, "records.bin");
        string namesPath = Path.Combine(directory, "names.bin");
        FileStream records = null!;
        FileStream names = null!;
        try
        {
            records = new FileStream(
                recordsPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite, 65536,
                FileOptions.SequentialScan);
            names = new FileStream(
                namesPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite, 65536,
                FileOptions.SequentialScan);
        }
        catch
        {
            records?.Dispose();
            names?.Dispose();
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch
            {
            }

            throw;
        }

        ScanDiskStore store = new(directory, records, names)
        {
            RecordsPath = recordsPath,
            NamesPath = namesPath,
        };
        return store;
    }

    public long RowCount
    {
        get
        {
            lock (_gate)
            {
                return _rowCount;
            }
        }
    }

    /// <summary>
    /// Appends one file record. The name bytes are copied to the names file and only
    /// the offset survives in heap, inside the returned record. Caller holds the
    /// collector gate; this lock only serialises against <see cref="Flush"/>.
    /// </summary>
    public int AppendFile(
        int parentOrd, ReadOnlySpan<byte> nameUtf8, int id,
        long logicalSize, long physicalSize, long ticks)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            long row = _rowCount;
            if (row >= int.MaxValue)
            {
                throw new InvalidOperationException("Scan entry space exhausted.");
            }

            long nameOffset = _namesLength;
            _namesAppend.Write(nameUtf8);
            _namesLength += nameUtf8.Length;

            Span<byte> record = stackalloc byte[RecordSize];
            BitConverter.TryWriteBytes(record[0..4], id);
            BitConverter.TryWriteBytes(record[4..8], parentOrd);
            BitConverter.TryWriteBytes(record[8..16], nameOffset);
            BitConverter.TryWriteBytes(record[16..20], nameUtf8.Length);
            BitConverter.TryWriteBytes(record[20..28], logicalSize);
            BitConverter.TryWriteBytes(record[28..36], physicalSize);
            BitConverter.TryWriteBytes(record[36..44], ticks);
            BitConverter.TryWriteBytes(record[44..48], 0);
            _recordsAppend.Write(record);

            _rowCount = row + 1;
            return (int)row;
        }
    }

    /// <summary>
    /// Overwrites one record in place. Only ever used when the same relative path is
    /// added twice within a scan, which real backends never produce (a directory
    /// enumerates each name once); the last write wins, matching the eager builder's
    /// collapse rule.
    /// </summary>
    public void UpdateFile(
        int row, int parentOrd, ReadOnlySpan<byte> nameUtf8, int id,
        long logicalSize, long physicalSize, long ticks)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            long nameOffset = _namesLength;
            _namesAppend.Write(nameUtf8);
            _namesLength += nameUtf8.Length;

            Span<byte> record = stackalloc byte[RecordSize];
            BitConverter.TryWriteBytes(record[0..4], id);
            BitConverter.TryWriteBytes(record[4..8], parentOrd);
            BitConverter.TryWriteBytes(record[8..16], nameOffset);
            BitConverter.TryWriteBytes(record[16..20], nameUtf8.Length);
            BitConverter.TryWriteBytes(record[20..28], logicalSize);
            BitConverter.TryWriteBytes(record[28..36], physicalSize);
            BitConverter.TryWriteBytes(record[36..44], ticks);
            BitConverter.TryWriteBytes(record[44..48], 0);
            _recordsAppend.Seek((long)row * RecordSize, SeekOrigin.Begin);
            _recordsAppend.Write(record);
            _recordsAppend.Seek(0, SeekOrigin.End);
        }
    }

    public void Flush()
    {
        lock (_gate)
        {
            if (!_disposed)
            {
                _recordsAppend.Flush();
                _namesAppend.Flush();
            }
        }
    }

    /// <summary>Opens an independent reader with its own handles. See <see cref="ScanStoreReader"/>.</summary>
    public ScanStoreReader CreateReader()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            FlushLocked();
            SafeFileHandle records = File.OpenHandle(
                RecordsPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, FileOptions.RandomAccess);
            try
            {
                SafeFileHandle names = File.OpenHandle(
                    NamesPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, FileOptions.RandomAccess);
                return new ScanStoreReader(records, names);
            }
            catch
            {
                records.Dispose();
                throw;
            }
        }
    }

    private void FlushLocked()
    {
        _recordsAppend.Flush();
        _namesAppend.Flush();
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

        try
        {
            _recordsAppend.Dispose();
        }
        catch
        {
        }

        try
        {
            _namesAppend.Dispose();
        }
        catch
        {
        }

        DeleteDirectory();
        GC.SuppressFinalize(this);
    }

    ~ScanDiskStore()
    {
        DeleteDirectory();
    }

    private void DeleteDirectory()
    {
        try
        {
            if (Directory.Exists(_directory))
            {
                Directory.Delete(_directory, recursive: true);
            }
        }
        catch
        {
        }
    }
}

/// <summary>
/// Independent read side of a <see cref="ScanDiskStore"/> with its own handles.
/// Position-independent <see cref="RandomAccess"/> reads make concurrent use from any
/// thread safe without locking; the instance itself holds no mutable state.
/// </summary>
internal sealed class ScanStoreReader : IDisposable
{
    private SafeFileHandle? _records;
    private SafeFileHandle? _names;
    private bool _disposed;

    public ScanStoreReader(SafeFileHandle records, SafeFileHandle names)
    {
        _records = records;
        _names = names;
    }

    /// <summary>Reads one fixed record. Fields follow <see cref="ScanDiskStore.RecordSize"/> layout.</summary>
    public void ReadRecord(
        long row, out int id, out int parentOrd, out long nameOffset, out int nameLength,
        out long logicalSize, out long physicalSize, out long ticks)
    {
        SafeFileHandle records = _records ?? throw new ObjectDisposedException(nameof(ScanStoreReader));
        Span<byte> buffer = stackalloc byte[ScanDiskStore.RecordSize];
        ReadExact(records, (long)row * ScanDiskStore.RecordSize, buffer);
        id = BitConverter.ToInt32(buffer[0..4]);
        parentOrd = BitConverter.ToInt32(buffer[4..8]);
        nameOffset = BitConverter.ToInt64(buffer[8..16]);
        nameLength = BitConverter.ToInt32(buffer[16..20]);
        logicalSize = BitConverter.ToInt64(buffer[20..28]);
        physicalSize = BitConverter.ToInt64(buffer[28..36]);
        ticks = BitConverter.ToInt64(buffer[36..44]);
    }

    /// <summary>Decodes one name. The byte buffer is rented and returned; only the string escapes.</summary>
    public string ReadName(long offset, int length)
    {
        SafeFileHandle names = _names ?? throw new ObjectDisposedException(nameof(ScanStoreReader));
        if (length == 0)
        {
            return string.Empty;
        }

        byte[] rented = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            ReadExact(names, offset, rented.AsSpan(0, length));
            return Encoding.UTF8.GetString(rented, 0, length);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static void ReadExact(SafeFileHandle handle, long offset, Span<byte> buffer)
    {
        int read = 0;
        while (read < buffer.Length)
        {
            int got = RandomAccess.Read(handle, buffer[read..], offset + read);
            if (got == 0)
            {
                throw new EndOfStreamException("The scan store ended mid-record.");
            }

            read += got;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            Interlocked.Exchange(ref _records, null)?.Dispose();
        }
        catch
        {
        }

        try
        {
            Interlocked.Exchange(ref _names, null)?.Dispose();
        }
        catch
        {
        }
    }
}

/// <summary>
/// Reference-counted lifetime for one scan's store. Each published snapshot retains a
/// lease; the temp files die when the last lease - and the collector's own reference -
/// is released. Explicit ownership: the scanner releases its reference in a finally,
/// previews and finals hold leases through their snapshots, and cancellation, fallback
/// and disposal all funnel through <see cref="Release"/>.
/// </summary>
internal sealed class ScanStoreHandle
{
    private readonly ScanDiskStore _store;
    private readonly ScanStoreReader _reader;
    private readonly ScanNodeCache _cache = new();
    private int _references = 1;

    // Append-ordered id slots, frozen into sorted immutable chunks of ChunkSize so
    // TryGetNode stays O(chunks * log ChunkSize) with no per-view index build.
    private readonly Lock _slotGate = new();
    private long[] _openKeys = new long[IdChunkSize];
    private int[] _openValues = new int[IdChunkSize];
    private int _openCount;
    private List<IdChunk> _chunksBacking = [];

    private const int IdChunkSize = 65536;

    public ScanStoreHandle(ScanDiskStore store)
    {
        _store = store;
        _reader = store.CreateReader();
    }

    public ScanDiskStore Store => _store;

    public ScanStoreReader Reader => _reader;

    public ScanNodeCache Cache => _cache;

    /// <summary>Takes one lifetime reference. The caller owns it until <see cref="Release"/>.</summary>
    public ScanStoreLease Retain()
    {
        lock (_slotGate)
        {
            checked
            {
                _references++;
            }

            return new ScanStoreLease(this);
        }
    }

    /// <summary>
    /// Records an id-to-slot binding. Values are file rows (zero or positive) or
    /// bitwise-complemented directory ordinals (negative). Caller holds the collector
    /// gate; bindings never change, so readers need no lock.
    /// </summary>
    public void LogSlot(int id, int value)
    {
        lock (_slotGate)
        {
            if (_openCount == _openKeys.Length)
            {
                FreezeOpenLocked();
            }

            _openKeys[_openCount] = ((long)id << 32) | (uint)value;
            _openValues[_openCount] = value;
            _openCount++;
        }
    }

    /// <summary>Freezes the open chunk so a view capture sees an immutable slot log.</summary>
    public void FreezeSlots()
    {
        lock (_slotGate)
        {
            if (_openCount > 0)
            {
                FreezeOpenLocked();
            }
        }
    }

    /// <summary>Finds the slot bound to <paramref name="id"/>, or false when unknown.</summary>
    public bool TryFindSlot(int id, out int value)
    {
        // Chunks are immutable once published; the volatile reads below make this
        // safe without holding the gate. The delta search covers the freeze race: a
        // freeze may move open entries into a new chunk between the first read and
        // the open scan, and those entries must not be missed.
        List<IdChunk> chunks = Volatile.Read(ref _chunksBacking);
        if (SearchChunks(chunks, 0, id, out value))
        {
            return true;
        }

        lock (_slotGate)
        {
            if (SearchChunks(_chunksBacking, chunks.Count, id, out value))
            {
                return true;
            }

            for (int i = 0; i < _openCount; i++)
            {
                if ((int)(_openKeys[i] >> 32) == id)
                {
                    value = _openValues[i];
                    return true;
                }
            }
        }

        value = 0;
        return false;
    }

    private static bool SearchChunks(List<IdChunk> chunks, int start, int id, out int value)
    {
        for (int c = chunks.Count - 1; c >= start; c--)
        {
            if (chunks[c].TryFind(id, out value))
            {
                return true;
            }
        }

        value = 0;
        return false;
    }

    private void FreezeOpenLocked()
    {
        long[] keys = new long[_openCount];
        int[] values = new int[_openCount];
        Array.Copy(_openKeys, keys, _openCount);
        Array.Copy(_openValues, values, _openCount);
        Array.Sort(keys, values);
        List<IdChunk> next = new(_chunksBacking) { new IdChunk(keys, values) };
        Volatile.Write(ref _chunksBacking, next);
        _openCount = 0;
    }

    /// <summary>Releases one reference; the last one closes the reader and the store.</summary>
    public void Release()
    {
        bool last;
        lock (_slotGate)
        {
            _references--;
            last = _references <= 0;
        }

        if (last)
        {
            try
            {
                _reader.Dispose();
            }
            catch
            {
            }

            try
            {
                _store.Dispose();
            }
            catch
            {
            }
        }
    }

    /// <summary>One frozen, id-sorted chunk of the slot log.</summary>
    private sealed class IdChunk(long[] keys, int[] values)
    {
        public bool TryFind(int id, out int value)
        {
            int lo = 0;
            int hi = keys.Length - 1;
            while (lo <= hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                int midId = (int)(keys[mid] >> 32);
                if (midId == id)
                {
                    value = values[mid];
                    return true;
                }

                if (midId < id)
                {
                    lo = mid + 1;
                }
                else
                {
                    hi = mid - 1;
                }
            }

            value = 0;
            return false;
        }
    }
}

/// <summary>
/// One reference on a <see cref="ScanStoreHandle"/>, held by a snapshot. Releasing is
/// idempotent and finalizer-safe: an undisposed snapshot still lets go through
/// <see cref="TreemapSnapshot"/>'s finalizer.
/// </summary>
internal sealed class ScanStoreLease : ISnapshotLease
{
    private ScanStoreHandle? _handle;

    public ScanStoreLease(ScanStoreHandle handle)
    {
        _handle = handle;
    }

    public ScanStoreHandle Handle => _handle ?? throw new ObjectDisposedException(nameof(ScanStoreLease));

    public ISnapshotLease Retain()
    {
        ScanStoreHandle? handle = _handle;
        if (handle is null)
        {
            throw new ObjectDisposedException(nameof(ScanStoreLease));
        }

        return handle.Retain();
    }

    public void Dispose()
    {
        ScanStoreHandle? handle = Interlocked.Exchange(ref _handle, null);
        if (handle is null)
        {
            return;
        }

        try
        {
            handle.Release();
        }
        catch
        {
        }

        GC.SuppressFinalize(this);
    }

    ~ScanStoreLease()
    {
        ScanStoreHandle? handle = Interlocked.Exchange(ref _handle, null);
        try
        {
            handle?.Release();
        }
        catch
        {
        }
    }
}

/// <summary>
/// Bounded memo for materialised nodes: child lists and single nodes, evicted
/// least-recently-used. Caps entries and rough bytes alike, so repeat visits to hot
/// branches stay cheap while a full-tree walk cannot pin the tree.
/// </summary>
internal sealed class ScanNodeCache
{
    private const int MaxChildLists = 1024;
    private const long MaxChildListBytes = 32L * 1024 * 1024;
    private const int MaxNodes = 4096;
    private const long MaxNodeBytes = 16L * 1024 * 1024;

    private readonly Lock _gate = new();
    private readonly Dictionary<ChildKey, LinkedListNode<ChildEntry>> _lists = [];
    private readonly LinkedList<ChildEntry> _listsOrder = new();
    private long _listBytes;
    private readonly Dictionary<int, LinkedListNode<NodeEntry>> _nodes = [];
    private readonly LinkedList<NodeEntry> _nodesOrder = new();
    private long _nodeBytes;

    public readonly record struct ChildKey(int DirOrd, int FileFence, int ChildFence);

    public bool TryGetChildList(ChildKey key, [NotNullWhen(true)] out TreemapNode[]? nodes)
    {
        lock (_gate)
        {
            if (_lists.TryGetValue(key, out LinkedListNode<ChildEntry>? found))
            {
                _listsOrder.Remove(found);
                _listsOrder.AddFirst(found);
                nodes = found.Value.Nodes;
                return true;
            }

            nodes = null;
            return false;
        }
    }

    public void AddChildList(ChildKey key, TreemapNode[] nodes, long bytes)
    {
        lock (_gate)
        {
            if (_lists.ContainsKey(key))
            {
                return;
            }

            LinkedListNode<ChildEntry> entry = new(new ChildEntry(key, nodes, bytes));
            _lists[key] = entry;
            _listsOrder.AddFirst(entry);
            _listBytes += bytes;
            EvictListsLocked();
        }
    }

    public bool TryGetNode(int id, [NotNullWhen(true)] out TreemapNode? node)
    {
        lock (_gate)
        {
            if (_nodes.TryGetValue(id, out LinkedListNode<NodeEntry>? found))
            {
                _nodesOrder.Remove(found);
                _nodesOrder.AddFirst(found);
                node = found.Value.Node;
                return true;
            }

            node = null!;
            return false;
        }
    }

    public void AddNode(int id, TreemapNode node, long bytes)
    {
        lock (_gate)
        {
            if (_nodes.ContainsKey(id))
            {
                return;
            }

            LinkedListNode<NodeEntry> entry = new(new NodeEntry(id, node, bytes));
            _nodes[id] = entry;
            _nodesOrder.AddFirst(entry);
            _nodeBytes += bytes;
            EvictNodesLocked();
        }
    }

    private void EvictListsLocked()
    {
        while ((_lists.Count > MaxChildLists || _listBytes > MaxChildListBytes) && _listsOrder.Last is not null)
        {
            LinkedListNode<ChildEntry> last = _listsOrder.Last;
            _listsOrder.RemoveLast();
            _lists.Remove(last.Value.Key);
            _listBytes -= last.Value.Bytes;
        }
    }

    private void EvictNodesLocked()
    {
        while ((_nodes.Count > MaxNodes || _nodeBytes > MaxNodeBytes) && _nodesOrder.Last is not null)
        {
            LinkedListNode<NodeEntry> last = _nodesOrder.Last;
            _nodesOrder.RemoveLast();
            _nodes.Remove(last.Value.Id);
            _nodeBytes -= last.Value.Bytes;
        }
    }

    private readonly record struct ChildEntry(ChildKey Key, TreemapNode[] Nodes, long Bytes);

    private readonly record struct NodeEntry(int Id, TreemapNode Node, long Bytes);
}
