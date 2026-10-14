namespace Treemap.Scanning;

/// <summary>
/// Native identity of one filesystem object: the device holding it plus its inode.
/// Two paths with the same identity are the same object reached twice - a hard-linked
/// file under two names, or a firmlinked directory visited through both spellings -
/// and a deduplicating scan accounts for it once.
/// </summary>
internal readonly record struct FileSystemIdentity(long Device, ulong Inode);

/// <summary>
/// One lstat-style metadata reading: identity, kind, sizes and timestamp, taken
/// without following a final symlink and without opening the file. No contents are
/// ever read; the sizes come from the inode alone.
/// </summary>
internal readonly record struct FileMetadata(
    long Device,
    ulong Inode,
    uint Mode,
    ushort LinkCount,
    long Size,
    long Blocks,
    int BlockSize,
    DateTimeOffset ModificationTime)
{
    public bool IsDirectory => UnixFileMode.IsDirectory(Mode);

    public bool IsRegularFile => UnixFileMode.IsRegularFile(Mode);

    public bool IsSymbolicLink => UnixFileMode.IsSymbolicLink(Mode);

    /// <summary>Anything that is not a directory, regular file or link: socket, fifo, device node, whiteout.</summary>
    public bool IsSpecial => !IsDirectory && !IsRegularFile && !IsSymbolicLink;

    /// <summary>
    /// Allocated bytes from the block count, which counts 512-byte units on both
    /// macOS and Linux. Saturated and never negative: a corrupt reading must not
    /// become a negative contribution. Shared extents (APFS clones) are counted per
    /// file, so a sum of these is not exclusive container usage - it only stops the
    /// map weighing one file twice.
    /// </summary>
    public long AllocatedBytes
    {
        get
        {
            if (Blocks <= 0)
            {
                return 0;
            }

            const long Unit = 512;
            return Blocks > long.MaxValue / Unit ? long.MaxValue : Blocks * Unit;
        }
    }
}

/// <summary>
/// File-type tests over a raw mode word. Values are the BSD/POSIX constants from
/// <c>sys/stat.h</c> (<c>S_IFMT</c> mask with <c>S_IFDIR</c>, <c>S_IFREG</c>,
/// <c>S_IFLNK</c> and the special types), shared so the native reader and the test
/// seam classify identically.
/// </summary>
internal static class UnixFileMode
{
    public const uint S_IFMT = 0xF000;
    public const uint S_IFIFO = 0x1000;
    public const uint S_IFCHR = 0x2000;
    public const uint S_IFDIR = 0x4000;
    public const uint S_IFBLK = 0x6000;
    public const uint S_IFREG = 0x8000;
    public const uint S_IFLNK = 0xA000;
    public const uint S_IFSOCK = 0xC000;
    public const uint S_IFWHT = 0xE000;

    public static bool IsDirectory(uint mode) => (mode & S_IFMT) == S_IFDIR;

    public static bool IsRegularFile(uint mode) => (mode & S_IFMT) == S_IFREG;

    public static bool IsSymbolicLink(uint mode) => (mode & S_IFMT) == S_IFLNK;
}

/// <summary>
/// Reads <see cref="FileMetadata"/> for a path without following symlinks. Production
/// uses the macOS lstat binding; tests substitute a scripted map. Null means the
/// platform has no reader, in which case the portable backend keeps its legacy
/// managed behaviour.
/// </summary>
internal interface IFileMetadataProvider
{
    bool TryGetMetadata(string path, out FileMetadata metadata);
}
