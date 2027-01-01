using System.Runtime.InteropServices;

namespace Treemap.Scanning.Windows;

/// <summary>Tells a reparse point that is a link from one that is ordinary content.</summary>
/// <remarks>
/// Windows hangs a reparse point on files it compressed and on everything a cloud provider
/// syncs, and hides it from programs, because the entry is still itself. Every other kind is
/// treated as a link: most name another path, and a container layer's placeholder stands for
/// a file stored in another layer, which would otherwise be counted once per layer.
/// </remarks>
internal static class ReparseTags
{
    /// <summary>A file Windows compressed: CompactOS, or <c>compact /exe</c>.</summary>
    public const uint Wof = 0x8000_0017;

    /// <summary>A cloud provider's entry. The four masked bits carry the provider's own flags.</summary>
    private const uint Cloud = 0x9000_001A;

    private const uint CloudFlags = 0x0000_F000;

    /// <summary>True when the entry holds its own content, so it is not a link.</summary>
    public static bool HoldsContent(uint tag) => tag == Wof || (tag & ~CloudFlags) == Cloud;

    /// <summary>
    /// Asks a directory listing for one entry's tag. Nothing is opened, so nothing is followed
    /// and a cloud file is not downloaded. Null when there is no tag or no answer.
    /// </summary>
    public static uint? Read(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        nint find = NativeMethods.FindFirstFile(AllocatedSize.Extended(path), out NativeMethods.FindData data);
        if (find == NativeMethods.InvalidFind)
        {
            return null;
        }

        NativeMethods.FindClose(find);
        return ((FileAttributes)data.Attributes & FileAttributes.ReparsePoint) != 0 ? data.ReparseTag : null;
    }
}
