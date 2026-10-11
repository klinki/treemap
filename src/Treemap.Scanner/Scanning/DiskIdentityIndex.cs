using System.Buffers;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Treemap.Scanning;

/// <summary>
/// Disk-backed path-to-id map that replaces <see cref="ScanIdMap"/>'s dictionaries once
/// they grow past its spill threshold. Keys live as bytes in append-only log files and
/// managed heap holds only an open-addressing hash-to-offset table (16 bytes per slot),
/// so millions of stable ids fit under the scan caps while the exact case and
/// separator contracts are preserved by byte verification, not by hash equality.
/// </summary>
/// <remarks>
/// All methods assume external serialisation: <see cref="ScanIdMap"/> holds its gate
/// across every call. Log files are append-only while a build is open; reads use
/// position-independent <see cref="RandomAccess"/> calls on dedicated read handles,
/// never a shared writable stream.
/// </remarks>
internal sealed class DiskIdentityIndex : IDisposable
{
    private const long InvalidOffset = -1;
    private const double MaxLoad = 0.7;

    private readonly string _directory;
    private readonly string _committedPath;
    private readonly string _pendingPath;

    private SafeFileHandle? _committedHandle;
    private SafeFileHandle? _pendingHandle;
    private long _pendingLength;

    private ulong[] _committedHashes = [];
    private long[] _committedOffsets = [];
    private int _committedCount;

    private ulong[] _pendingHashes = [];
    private long[] _pendingOffsets = [];
    private int _pendingCount;

    private bool _disposed;

    private DiskIdentityIndex(string directory)
    {
        _directory = directory;
        _committedPath = Path.Combine(directory, "committed.log");
        _pendingPath = Path.Combine(directory, "pending.log");
    }

    /// <summary>Creates an empty index in a fresh temp directory.</summary>
    public static DiskIdentityIndex Create()
    {
        string directory = Path.Combine(
            Path.GetTempPath(), "treemap-ids-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        DiskIdentityIndex index = new(directory);
        index.OpenHandles();
        index.SizeTable(ref index._committedHashes, ref index._committedOffsets, 64);
        index.SizeTable(ref index._pendingHashes, ref index._pendingOffsets, 64);
        return index;
    }

    public int CommittedCount => _committedCount;

    public int PendingCount => _pendingCount;

    /// <summary>
    /// Storage spelling of a map key: the alternate separator folded to the primary
    /// one. Case is NOT folded here; verification compares with
    /// <see cref="ScanPath.NameComparer"/>, which owns the platform's case rules.
    /// Idempotent, so importing already-canonical dictionary keys is harmless.
    /// </summary>
    public static string FoldKey(string path)
    {
        if (path.Length == 0)
        {
            return path;
        }

        char primary = Path.DirectorySeparatorChar;
        char alt = Path.AltDirectorySeparatorChar;
        if (alt == primary)
        {
            return path;
        }

        bool folded = false;
        foreach (char c in path)
        {
            if (c == alt)
            {
                folded = true;
                break;
            }
        }

        return folded ? path.Replace(alt, primary) : path;
    }

    /// <summary>
    /// 64-bit hash of a folded key. Case-insensitive where the platform's name
    /// comparison is, so case aliases probe the same chain and verify equal.
    /// </summary>
    public static ulong ComputeHash(ReadOnlySpan<char> foldedKey)
    {
        const ulong Offset = 1469598103934665603UL;
        const ulong Prime = 1099511628211UL;

        ulong hash = Offset;
        bool ignoreCase = OperatingSystem.IsWindows();
        foreach (char c in foldedKey)
        {
            char folded = ignoreCase ? char.ToUpperInvariant(c) : c;
            hash ^= (ulong)folded;
            hash *= Prime;
        }

        return hash;
    }

    /// <summary>
    /// Returns the id bound to <paramref name="foldedKey"/>, minting one through
    /// <paramref name="mint"/> when unseen. The pending build is checked first, then
    /// the committed map, matching the dictionary order used before the spill.
    /// </summary>
    public int Reserve(string foldedKey, Func<int> mint)
        => Reserve(foldedKey, mint, reuseCommitted: true);

    /// <summary>
    /// Tracked reservation for the spill path. Like <see cref="Reserve(string, Func{int}, bool)"/>,
    /// but a pending hit also reports the record row the collector stored alongside the
    /// id, so a duplicate path within the scan can be overwritten in place with no
    /// per-file heap. A committed reuse or a fresh mint reports row -1: the caller
    /// appends its row and records it with <see cref="UpdatePendingRow"/>.
    /// </summary>
    public (int Id, bool IsDuplicate, int Row) ReserveTracked(string foldedKey, Func<int> mint, bool reuseCommitted)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ulong hash = ComputeHash(foldedKey.AsSpan());

        byte[] rented = ArrayPool<byte>.Shared.Rent(Encoding.UTF8.GetMaxByteCount(foldedKey.Length));
        try
        {
            int byteCount = Encoding.UTF8.GetBytes(foldedKey, rented);
            if (TryFind(_pendingHashes, _pendingOffsets, _pendingHandle!, hash, rented, byteCount, out int found, out int row))
            {
                return (found, true, row);
            }

            if (reuseCommitted
                && TryFind(_committedHashes, _committedOffsets, _committedHandle!, hash, rented, byteCount, out found, out _))
            {
                long offset = _pendingLength;
                WriteRecord(_pendingHandle!, ref _pendingLength, found, -1, rented, byteCount);
                Insert(ref _pendingHashes, ref _pendingOffsets, ref _pendingCount, hash, offset);
                return (found, false, -1);
            }

            int id = mint();
            {
                long offset = _pendingLength;
                WriteRecord(_pendingHandle!, ref _pendingLength, id, -1, rented, byteCount);
                Insert(ref _pendingHashes, ref _pendingOffsets, ref _pendingCount, hash, offset);
            }

            return (id, false, -1);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>
    /// Records the store row alongside a pending reservation made by
    /// <see cref="ReserveTracked"/>. Rewrites the row field in place; the log stays
    /// append-only for readers because the record keeps its size and offset.
    /// </summary>
    public void UpdatePendingRow(string foldedKey, int row)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ulong hash = ComputeHash(foldedKey.AsSpan());

        byte[] rented = ArrayPool<byte>.Shared.Rent(Encoding.UTF8.GetMaxByteCount(foldedKey.Length));
        try
        {
            int byteCount = Encoding.UTF8.GetBytes(foldedKey, rented);
            int mask = _pendingHashes.Length - 1;
            int slot = (int)(hash & (ulong)mask);
            while (_pendingOffsets[slot] != InvalidOffset)
            {
                if (_pendingHashes[slot] == hash
                    && RecordMatches(_pendingHandle!, _pendingOffsets[slot], rented, byteCount, out _, out _))
                {
                    Span<byte> buffer = stackalloc byte[4];
                    BitConverter.TryWriteBytes(buffer, row);
                    RandomAccess.Write(_pendingHandle!, buffer, _pendingOffsets[slot] + 4);
                    return;
                }

                slot = (slot + 1) & mask;
            }

            throw new InvalidOperationException("No pending reservation matches the key.");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>
    /// As <see cref="Reserve(string, Func{int})"/>, skipping the committed side when
    /// the pending build belongs to a different root. A different root never reuses a
    /// wrong path's id, exactly as the dictionary map refuses the reuse.
    /// </summary>
    public int Reserve(string foldedKey, Func<int> mint, bool reuseCommitted)
        => ReserveTracked(foldedKey, mint, reuseCommitted).Id;

    /// <summary>Drops the pending build without promoting it.</summary>
    public void ClearPending()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        CloseHandle(ref _pendingHandle);
        File.WriteAllBytes(_pendingPath, []);
        _pendingHandle = OpenReadWrite(_pendingPath);
        _pendingLength = 0;
        _pendingCount = 0;
        Array.Fill(_pendingHashes, 0UL);
        Array.Fill(_pendingOffsets, InvalidOffset);
    }

    /// <summary>
    /// Promotes the pending build: the new committed log holds exactly the pending
    /// records, so paths the new tree never re-reserved are forgotten, matching the
    /// dictionary swap. Sequential I/O with a bounded buffer; no keys in heap.
    /// </summary>
    public void Commit()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        string next = Path.Combine(_directory, "committed.next");
        ulong[] hashes = [];
        long[] offsets = [];
        SizeTable(ref hashes, ref offsets, Math.Max(64, (int)Math.Min(int.MaxValue, (long)(_pendingCount / MaxLoad) + 1)));

        using (FileStream writer = new(next, FileMode.Create, FileAccess.Write, FileShare.None, 65536, FileOptions.SequentialScan))
        {
            long offset = 0;
            long committedOffset = 0;
            while (offset < _pendingLength)
            {
                int id = ReadInt32(_pendingHandle!, offset);
                int keyLength = ReadInt32(_pendingHandle!, offset + 8);
                byte[] rented = ArrayPool<byte>.Shared.Rent(Math.Max(1, keyLength));
                try
                {
                    ReadExact(_pendingHandle!, offset + 12, rented, keyLength);
                    writer.Write(BitConverter.GetBytes(id));
                    writer.Write(BitConverter.GetBytes(-1));
                    writer.Write(BitConverter.GetBytes(keyLength));
                    writer.Write(rented, 0, keyLength);

                    string key = Encoding.UTF8.GetString(rented, 0, keyLength);
                    Insert(ref hashes, ref offsets, ref _committedCount, ComputeHash(key.AsSpan()), committedOffset);
                    committedOffset += 12L + keyLength;
                    offset += 12L + keyLength;
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
            }

            // Rebuild, not increment: Insert counted up from the stale total.
            _committedCount = _pendingCount;
        }

        CloseHandle(ref _committedHandle);
        File.Move(next, _committedPath, overwrite: true);
        _committedHandle = OpenRead(_committedPath);
        _committedHashes = hashes;
        _committedOffsets = offsets;

        ClearPending();
    }

    /// <summary>
    /// Spill conversion: writes both dictionaries out and frees the caller to drop its
    /// strings. Keys are folded idempotently on the way in.
    /// </summary>
    public void Import(IReadOnlyDictionary<string, int> committed, IReadOnlyDictionary<string, int> pending)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        CloseHandle(ref _committedHandle);
        File.WriteAllBytes(_committedPath, []);
        _committedHandle = OpenReadWrite(_committedPath);
        long committedLength = 0;
        SizeTable(ref _committedHashes, ref _committedOffsets, Math.Max(64, (int)Math.Min(int.MaxValue, (long)(committed.Count / MaxLoad) + 1)));
        _committedCount = 0;
        foreach (var pair in committed)
        {
            AppendImported(_committedHandle, ref committedLength, ref _committedHashes, ref _committedOffsets, ref _committedCount, pair.Key, pair.Value);
        }

        CloseHandle(ref _pendingHandle);
        File.WriteAllBytes(_pendingPath, []);
        _pendingHandle = OpenReadWrite(_pendingPath);
        _pendingLength = 0;
        _pendingCount = 0;
        SizeTable(ref _pendingHashes, ref _pendingOffsets, Math.Max(64, (int)Math.Min(int.MaxValue, (long)(pending.Count / MaxLoad) + 1)));
        foreach (var pair in pending)
        {
            AppendImported(_pendingHandle, ref _pendingLength, ref _pendingHashes, ref _pendingOffsets, ref _pendingCount, pair.Key, pair.Value);
        }

        // The committed side is now append-stable: reopen read-only so a later
        // handle leak cannot write it. Pending stays read-write for the open build.
        CloseHandle(ref _committedHandle);
        _committedHandle = OpenRead(_committedPath);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CloseHandle(ref _committedHandle);
        CloseHandle(ref _pendingHandle);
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

        GC.SuppressFinalize(this);
    }

    ~DiskIdentityIndex()
    {
        CloseHandle(ref _committedHandle);
        CloseHandle(ref _pendingHandle);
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

    private void OpenHandles()
    {
        File.WriteAllBytes(_committedPath, []);
        File.WriteAllBytes(_pendingPath, []);
        _committedHandle = OpenRead(_committedPath);
        _pendingHandle = OpenReadWrite(_pendingPath);
        _pendingLength = 0;
    }

    private static SafeFileHandle OpenRead(string path)
        => File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, FileOptions.RandomAccess);

    private static SafeFileHandle OpenReadWrite(string path)
        => File.OpenHandle(
            path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite,
            FileOptions.RandomAccess);

    private static void CloseHandle(ref SafeFileHandle? handle)
    {
        SafeFileHandle? owned = Interlocked.Exchange(ref handle, null);
        try
        {
            owned?.Dispose();
        }
        catch
        {
        }
    }

    private void SizeTable(ref ulong[] hashes, ref long[] offsets, int capacity)
    {
        int size = 1;
        while (size < capacity)
        {
            size <<= 1;
        }

        hashes = new ulong[size];
        offsets = new long[size];
        Array.Fill(offsets, InvalidOffset);
    }

    private void Insert(ref ulong[] hashes, ref long[] offsets, ref int count, ulong hash, long offset)
    {
        if ((count + 1) > (int)(hashes.Length * MaxLoad))
        {
            Grow(ref hashes, ref offsets);
        }

        int mask = hashes.Length - 1;
        int slot = (int)(hash & (ulong)mask);
        while (offsets[slot] != InvalidOffset)
        {
            slot = (slot + 1) & mask;
        }

        hashes[slot] = hash;
        offsets[slot] = offset;
        count++;
    }

    private void Grow(ref ulong[] hashes, ref long[] offsets)
    {
        ulong[] grown = new ulong[hashes.Length * 2];
        long[] grownOffsets = new long[offsets.Length * 2];
        Array.Fill(grownOffsets, InvalidOffset);

        int mask = grown.Length - 1;
        for (int i = 0; i < offsets.Length; i++)
        {
            if (offsets[i] == InvalidOffset)
            {
                continue;
            }

            int slot = (int)(hashes[i] & (ulong)mask);
            while (grownOffsets[slot] != InvalidOffset)
            {
                slot = (slot + 1) & mask;
            }

            grown[slot] = hashes[i];
            grownOffsets[slot] = offsets[i];
        }

        hashes = grown;
        offsets = grownOffsets;
    }

    private bool TryFind(
        ulong[] hashes, long[] offsets, SafeFileHandle handle,
        ulong hash, byte[] keyBytes, int keyLength, out int id, out int row)
    {
        int mask = hashes.Length - 1;
        int slot = (int)(hash & (ulong)mask);
        while (offsets[slot] != InvalidOffset)
        {
            if (hashes[slot] == hash && RecordMatches(handle, offsets[slot], keyBytes, keyLength, out id, out row))
            {
                return true;
            }

            slot = (slot + 1) & mask;
        }

        id = 0;
        row = -1;
        return false;
    }

    /// <summary>Record layout: id, store row (-1 when none), key length, key bytes.</summary>
    private bool RecordMatches(
        SafeFileHandle handle, long offset, byte[] keyBytes, int keyLength, out int id, out int row)
    {
        id = ReadInt32(handle, offset);
        row = ReadInt32(handle, offset + 4);
        int storedLength = ReadInt32(handle, offset + 8);
        if (storedLength != keyLength)
        {
            return false;
        }

        if (keyLength == 0)
        {
            return true;
        }

        byte[] rented = ArrayPool<byte>.Shared.Rent(keyLength);
        try
        {
            ReadExact(handle, offset + 12, rented, keyLength);
            if (!rented.AsSpan(0, keyLength).SequenceEqual(keyBytes.AsSpan(0, keyLength)))
            {
                // Same hash, different bytes: not equal yet. The platform comparer is
                // the exact arbiter, so decode and ask it before giving up the chain.
                string stored = Encoding.UTF8.GetString(rented, 0, keyLength);
                string probe = Encoding.UTF8.GetString(keyBytes, 0, keyLength);
                return ScanPath.NameComparer.Equals(stored, probe);
            }

            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private void AppendImported(
        SafeFileHandle handle, ref long length,
        ref ulong[] hashes, ref long[] offsets, ref int count,
        string key, int id)
    {
        string folded = FoldKey(key);
        byte[] bytes = Encoding.UTF8.GetBytes(folded);
        long offset = length;
        WriteRecord(handle, ref length, id, -1, bytes, bytes.Length);
        Insert(ref hashes, ref offsets, ref count, ComputeHash(folded.AsSpan()), offset);
    }

    private static void WriteRecord(
        SafeFileHandle handle, ref long length, int id, int row, byte[] keyBytes, int keyLength)
    {
        byte[] header = ArrayPool<byte>.Shared.Rent(12);
        try
        {
            BitConverter.TryWriteBytes(header.AsSpan(0, 4), id);
            BitConverter.TryWriteBytes(header.AsSpan(4, 4), row);
            BitConverter.TryWriteBytes(header.AsSpan(8, 4), keyLength);
            RandomAccess.Write(handle, header.AsSpan(0, 12), length);
            if (keyLength > 0)
            {
                RandomAccess.Write(handle, keyBytes.AsSpan(0, keyLength), length + 12);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(header);
        }

        length += 12L + keyLength;
    }

    private static int ReadInt32(SafeFileHandle handle, long offset)
    {
        Span<byte> buffer = stackalloc byte[4];
        ReadExact(handle, offset, buffer);
        return BitConverter.ToInt32(buffer);
    }

    private static void ReadExact(SafeFileHandle handle, long offset, byte[] buffer, int count)
        => ReadExact(handle, offset, buffer.AsSpan(0, count));

    private static void ReadExact(SafeFileHandle handle, long offset, Span<byte> buffer)
    {
        int read = 0;
        while (read < buffer.Length)
        {
            int got = RandomAccess.Read(handle, buffer[read..], offset + read);
            if (got == 0)
            {
                throw new EndOfStreamException("The identity log ended mid-record.");
            }

            read += got;
        }
    }
}
