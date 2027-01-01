using System.Buffers.Binary;

namespace Treemap.Scanning.Windows;

/// <summary>Where a <c>REPARSE_POINT</c> value too large for its record lives.</summary>
/// <param name="MappingPairs">The runs holding the value.</param>
/// <param name="Length">Length of the value in bytes, its header included.</param>
internal readonly record struct MftReparseLocation(byte[] MappingPairs, ulong Length);

/// <summary>
/// The volume's own index of reparse points, which answers for every entry at once. Reading
/// each value from its cluster instead costs one uncached read per entry.
/// </summary>
internal interface IMftReparseIndex
{
    /// <summary>The tag indexed for exactly this generation of the record, if there is one.</summary>
    bool TryGetReparseTag(ulong ordinal, ushort sequence, out uint tag);
}

/// <summary>
/// Reads the tag of a reparse point NTFS moved out of the record. Cloud providers store a few
/// hundred bytes per entry, which often does not fit beside the entry's other attributes.
/// </summary>
internal static class MftReparseTag
{
    /// <summary>Tag, data length and a reserved word.</summary>
    private const int HeaderLength = 8;

    /// <summary>A tag not assigned by Microsoft is followed by a GUID.</summary>
    private const int ThirdPartyHeaderLength = 24;

    private const uint MicrosoftTag = 0x8000_0000;

    /// <summary>
    /// Fills in <see cref="MftRecordInfo.ReparseTag"/> if the record left it on the volume.
    /// A value that cannot be read, or that does not describe itself, leaves the tag unknown.
    /// </summary>
    public static void Resolve(MftRecordInfo record, IMftRecordSource source)
    {
        if (record.ReparseTag is not null ||
            record.ReparseLocation is not { } location)
        {
            return;
        }

        // One attempt per record, however many names it is emitted under.
        record.ReparseLocation = null;

        if (source is IMftReparseIndex index &&
            index.TryGetReparseTag(record.Ordinal, record.SequenceNumber, out uint indexed))
        {
            record.ReparseTag = indexed;
            return;
        }

        // Created since the index was read, or the index would not open.
        if (source is not IMftVolumeReader reader || location.Length < HeaderLength)
        {
            return;
        }

        List<MftDataRuns.Run> runs = [];
        if (!MftDataRuns.TryDecode(location.MappingPairs, record.Ordinal, runs, out _) ||
            runs.Count == 0 ||
            runs[0].Lcn < 0 ||
            runs[0].Lcn > long.MaxValue / source.Geometry.BytesPerCluster)
        {
            return;
        }

        // The header is at the start of the value, so its first sector is all that is needed.
        // The reader checks the offset against the end of the volume.
        byte[] sector = new byte[source.Geometry.BytesPerSector];
        long offset = runs[0].Lcn * source.Geometry.BytesPerCluster;
        if (sector.Length < HeaderLength || !reader.TryReadVolume(offset, sector, 0, sector.Length, out _))
        {
            return;
        }

        uint tag = BinaryPrimitives.ReadUInt32LittleEndian(sector);
        ulong dataLength = BinaryPrimitives.ReadUInt16LittleEndian(sector.AsSpan(4));
        ulong header = (tag & MicrosoftTag) != 0 ? HeaderLength : (ulong)ThirdPartyHeaderLength;

        // The volume is in use, and a cluster freed since the record was read holds
        // something else. The value states its own length, so the two have to agree.
        if (tag != 0 && header + dataLength == location.Length)
        {
            record.ReparseTag = tag;
        }
    }
}
