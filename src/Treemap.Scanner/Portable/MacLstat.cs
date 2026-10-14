using System.Runtime.InteropServices;

namespace Treemap.Scanning;

/// <summary>
/// macOS file metadata through the native <c>lstat</c> call: identity (device plus
/// inode), kind, apparent size, 512-byte block count and modification time, read
/// without following a final symlink and without opening the file.
/// </summary>
/// <remarks>
/// <para>
/// Layout of <c>struct stat</c> below is taken from the installed Xcode SDK
/// (<c>usr/include/sys/stat.h</c>, <c>__DARWIN_STRUCT_STAT64</c> with 64-bit inode,
/// used for both arm64 and x64): <c>dev int32@0, mode u16@4, nlink u16@6,
/// ino u64@8, uid u32@16, gid u32@20, rdev i32@24</c>, four 16-byte timespecs
/// (sec i64, nsec i64) at 32/48/64/80, <c>size i64@96, blocks i64@104,
/// blksize i32@112, flags u32@116, gen u32@120, lspare i32@124,
/// qspare i64[2]@128</c>, 144 bytes total. Only the fields the scanner reads are
/// declared; the explicit size keeps the native buffer whole.
/// </para>
///
/// <para>
/// The entry point is the plain <c>lstat</c> export, which the OS resolves to the
/// 64-bit-inode variant on current macOS. The binding is Mac-gated and every native
/// failure returns <c>false</c>. Requested identity policies fail if the root cannot
/// be read; unreadable entries are reported and omitted during enumeration.
/// </para>
/// </remarks>
internal sealed class MacLstatMetadataProvider : IFileMetadataProvider
{
    public static MacLstatMetadataProvider Instance { get; } = new();

    /// <summary>The default reader: the live binding on macOS, null everywhere else.</summary>
    public static IFileMetadataProvider? TryCreateDefault()
        => OperatingSystem.IsMacOS() ? Instance : null;

    private MacLstatMetadataProvider()
    {
    }

    public bool TryGetMetadata(string path, out FileMetadata metadata)
    {
        metadata = default;

        if (!OperatingSystem.IsMacOS() || string.IsNullOrEmpty(path))
        {
            return false;
        }

        MacStat raw;
        try
        {
            if (LStat(path, out raw) != 0)
            {
                return false;
            }
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }

        metadata = new FileMetadata(
            raw.Device,
            raw.Inode,
            raw.Mode,
            raw.LinkCount,
            raw.Size,
            raw.Blocks,
            raw.BlockSize,
            ToDateTimeOffset(raw.ModifySeconds, raw.ModifyNanoseconds));
        return true;
    }

    /// <summary>Native <c>struct stat</c> buffer size in bytes, pinned by tests.</summary>
    internal static int NativeStructSize => Marshal.SizeOf<MacStat>();

    /// <summary>Allocated bytes for one path, for the shared <see cref="AllocatedSize"/> reader.</summary>
    internal static bool TryGetAllocation(string path, out long allocated)
    {
        allocated = 0;

        if (!Instance.TryGetMetadata(path, out FileMetadata metadata))
        {
            return false;
        }

        allocated = metadata.AllocatedBytes;
        return true;
    }

    private static DateTimeOffset ToDateTimeOffset(long seconds, long nanoseconds)
    {
        try
        {
            long ticks = checked((seconds * TimeSpan.TicksPerSecond) + (nanoseconds / 100));
            return new DateTimeOffset(DateTime.UnixEpoch.AddTicks(ticks), TimeSpan.Zero);
        }
        catch (Exception exception) when (exception is OverflowException or ArgumentOutOfRangeException)
        {
            return DateTimeOffset.UnixEpoch;
        }
    }

    [StructLayout(LayoutKind.Explicit, Size = 144)]
    private struct MacStat
    {
        [FieldOffset(0)] public int Device;
        [FieldOffset(4)] public ushort Mode;
        [FieldOffset(6)] public ushort LinkCount;
        [FieldOffset(8)] public ulong Inode;
        [FieldOffset(48)] public long ModifySeconds;
        [FieldOffset(56)] public long ModifyNanoseconds;
        [FieldOffset(96)] public long Size;
        [FieldOffset(104)] public long Blocks;
        [FieldOffset(112)] public int BlockSize;
    }

    [DllImport("libc", EntryPoint = "lstat", SetLastError = true)]
    private static extern int LStat(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        out MacStat buf);
}
