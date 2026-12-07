using System.Buffers.Binary;
using System.Text;

namespace TagShelf.Core.Metadata;

/// <summary>
/// Reads and writes the XMP packet of HEIC / HEIF / AVIF files the way the HEIF standard (ISO/IEC 23008-12, annex A.3)
/// defines it: as an item of type <c>mime</c> with content type <c>application/rdf+xml</c>, listed in the <c>meta</c>
/// box's item information (<c>iinf</c>), located by <c>iloc</c> and tied to the picture by a <c>cdsc</c> reference in
/// <c>iref</c>. That is where Apple, Adobe, libheif and ExifTool look for it. (The MP4/MOV style <c>uuid</c> box is not
/// read by any of them for HEIF.)
///
/// Adding the item grows <c>meta</c>, and <c>iloc</c> stores absolute file offsets, so every offset behind the grown box
/// is shifted by the same amount. The new packet goes into a new <c>mdat</c> box at the end of the file; a packet written
/// by an earlier edit of ours (a trailing <c>mdat</c> holding only that packet) is replaced rather than piled up, and an
/// older packet inside someone else's data is zeroed out so a removed tag does not linger in the bytes.
///
/// Anything this code does not fully understand — fragments, image sequences with their own sample offsets, 64-bit box
/// sizes inside <c>meta</c>, trailing junk — is refused with <see cref="NotSupportedException"/> and the file is left
/// untouched, instead of being rewritten on a guess.
/// </summary>
internal static class HeifXmp
{
    internal const string XmpContentType = "application/rdf+xml";

    /// <summary>The Adobe XMP UUID of the MP4/MOV <c>uuid</c> box. Older versions of this app wrote HEIF files that way.</summary>
    internal static readonly byte[] XmpUuid =
    [
        0xBE, 0x7A, 0xCF, 0xCB, 0x97, 0xA9, 0x42, 0xE8,
        0x9C, 0x71, 0x99, 0x94, 0x91, 0xE3, 0xAF, 0xAC
    ];

    private const int MaxMetaBytes = 64 * 1024 * 1024;
    private const int MaxXmpBytes = 16 * 1024 * 1024;

    public static bool IsHeifFamily(string extension) =>
        extension.Equals(".heic", StringComparison.OrdinalIgnoreCase) ||
        extension.Equals(".heif", StringComparison.OrdinalIgnoreCase) ||
        extension.Equals(".avif", StringComparison.OrdinalIgnoreCase);

    // ───────────────────────────── model ─────────────────────────────

    private readonly record struct BoxInfo(string Type, long Start, long Size, int HeaderLength, bool ExtendsToEnd)
    {
        public long End => Start + Size;
        public long PayloadStart => Start + HeaderLength;
        public long PayloadLength => Size - HeaderLength;
    }

    private readonly record struct Extent(ulong Index, ulong Offset, ulong Length);

    private sealed class IlocEntry
    {
        public uint ItemId;
        public int Method;
        public int DataReference;
        public ulong BaseOffset;
        public List<Extent> Extents = [];
    }

    private sealed class IlocBox
    {
        public int Version;
        public int IndexSize;
        public List<IlocEntry> Entries = [];
    }

    private sealed record InfeInfo(uint ItemId, string ItemType, string? ContentType);

    private sealed class MetaBox
    {
        public required BoxInfo Box;
        public required byte[] FullBoxHeader;                   // version + flags, kept verbatim
        public required List<(string Type, byte[] Bytes)> Children;
    }

    // ───────────────────────────── reading ─────────────────────────────

    /// <summary>The XMP packet stored as a HEIF item, or null when the file has none (or is not laid out as expected).</summary>
    public static byte[]? Read(string filePath)
    {
        try
        {
            using var stream = File.OpenRead(filePath);
            var top = ReadTopLevel(stream);
            var metaInfo = top.FirstOrDefault(box => box.Type == "meta");
            if (metaInfo.Type != "meta") return null;

            var meta = ParseMeta(stream, metaInfo);
            return ReadXmpItem(stream, meta, out _, out _);
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidDataException or EndOfStreamException or IOException)
        {
            return null;
        }
    }

    private static byte[]? ReadXmpItem(Stream stream, MetaBox meta, out uint xmpItemId, out IlocEntry? entry)
    {
        xmpItemId = 0;
        entry = null;

        var iinf = FindChild(meta, "iinf");
        var iloc = FindChild(meta, "iloc");
        if (iinf is null || iloc is null) return null;

        var items = ParseIinf(iinf);
        var xmp = items.FirstOrDefault(item => item.ItemType == "mime" &&
            string.Equals(item.ContentType, XmpContentType, StringComparison.OrdinalIgnoreCase));
        if (xmp is null) return null;

        xmpItemId = xmp.ItemId;
        var ilocBox = ParseIloc(iloc);
        entry = ilocBox.Entries.FirstOrDefault(candidate => candidate.ItemId == xmp.ItemId);
        if (entry is null) return null;

        using var data = new MemoryStream();
        foreach (var extent in entry.Extents)
        {
            ulong offset = entry.BaseOffset + extent.Offset;
            if (extent.Length == 0 || extent.Length > MaxXmpBytes || data.Length + (long)extent.Length > MaxXmpBytes)
            {
                throw new NotSupportedException("Unsupported XMP extent.");
            }

            if (entry.Method == 0 && entry.DataReference == 0)
            {
                if (offset + extent.Length > (ulong)stream.Length) throw new InvalidDataException("XMP extent beyond end of file.");
                stream.Position = (long)offset;
                var chunk = new byte[extent.Length];
                stream.ReadExactly(chunk);
                data.Write(chunk);
            }
            else if (entry.Method == 1 && entry.DataReference == 0)
            {
                var idat = FindChild(meta, "idat") ?? throw new InvalidDataException("idat missing.");
                if (offset + extent.Length > (ulong)(idat.Length - 8)) throw new InvalidDataException("XMP extent beyond idat.");
                data.Write(idat, 8 + (int)offset, (int)extent.Length);
            }
            else
            {
                throw new NotSupportedException("XMP stored in an unsupported way.");
            }
        }

        return data.ToArray();
    }

    // ───────────────────────────── writing ─────────────────────────────

    /// <summary>
    /// Writes <paramref name="destPath"/> as a copy of <paramref name="sourcePath"/> whose XMP item holds the packet
    /// <paramref name="transform"/> produces from the current one.
    /// </summary>
    public static void Write(string sourcePath, string destPath, Func<byte[]?, byte[]> transform)
    {
        using var input = File.OpenRead(sourcePath);
        long fileLength = input.Length;
        var top = ReadTopLevel(input);

        foreach (var box in top)
        {
            if (box.Type is "moov" or "moof" or "mfra" or "sidx" or "ssix")
            {
                throw new NotSupportedException(
                    "This HEIF/AVIF file holds an image sequence or fragments, which the built-in writer does not edit. Install exiftool.exe on PATH for this file.");
            }
        }

        var metaBoxes = top.Where(box => box.Type == "meta").ToList();
        if (metaBoxes.Count != 1) throw new NotSupportedException("HEIF file without exactly one meta box.");
        var metaInfo = metaBoxes[0];
        var meta = ParseMeta(input, metaInfo);

        var iinfBytes = FindChild(meta, "iinf") ?? throw new NotSupportedException("HEIF file without an item list.");
        var ilocBytes = FindChild(meta, "iloc") ?? throw new NotSupportedException("HEIF file without an item location box.");
        var irefBytes = FindChild(meta, "iref");
        var pitmBytes = FindChild(meta, "pitm");

        var items = ParseIinf(iinfBytes);
        var iloc = ParseIloc(ilocBytes);

        // The packet as it is now: the proper item first, else one an older version of this app left in a uuid box.
        byte[]? currentXmp = ReadXmpItem(input, meta, out uint xmpItemId, out var xmpEntry);
        BoxInfo? legacyLast = null;
        foreach (var box in top)
        {
            if (!IsLegacyXmpUuid(input, box, out var payload)) continue;
            currentXmp ??= payload;
            if (box.End == fileLength) legacyLast = box;
        }

        byte[] newXmp = transform(currentXmp);
        if (newXmp.Length == 0 || newXmp.Length > MaxXmpBytes) throw new NotSupportedException("Unsupported XMP size.");

        // Old packet bytes that must not stay behind: dropped with their box if it is ours, otherwise zeroed.
        var zeroRanges = new List<(long Start, long Length)>();
        BoxInfo? replacedTrailingMdat = null;
        if (xmpEntry is not null && xmpEntry.Method == 0 && xmpEntry.DataReference == 0)
        {
            var last = top[^1];
            bool ours = last.Type == "mdat" && !last.ExtendsToEnd && xmpEntry.Extents.Count == 1 &&
                        (long)(xmpEntry.BaseOffset + xmpEntry.Extents[0].Offset) == last.PayloadStart &&
                        (long)xmpEntry.Extents[0].Length == last.PayloadLength;
            if (ours)
            {
                replacedTrailingMdat = last;
            }
            else
            {
                foreach (var extent in xmpEntry.Extents)
                {
                    zeroRanges.Add(((long)(xmpEntry.BaseOffset + extent.Offset), (long)extent.Length));
                }
            }
        }

        // Which top-level boxes are emitted, and how.
        var plan = new List<(BoxInfo Box, Emit How)>();
        foreach (var box in top)
        {
            if (box.Start == replacedTrailingMdat?.Start) continue;
            if (legacyLast is { } lastLegacy && box.Start == lastLegacy.Start) continue;   // our old uuid packet at the end: gone
            if (IsLegacyXmpUuid(input, box, out _))
            {
                plan.Add((box, Emit.FreeBox));   // same size, so nothing behind it moves
                continue;
            }
            plan.Add((box, box.Type == "meta" ? Emit.Meta : Emit.Copy));
        }

        // ---- new item pieces ----
        uint newId = xmpItemId != 0 ? xmpItemId : NextItemId(items, iloc);
        uint? primaryId = pitmBytes is null ? null : ParsePitm(pitmBytes);

        bool wide = fileLength + newXmp.Length + (1L << 20) > uint.MaxValue;   // 4 byte offsets stop at 4 GB
        int offsetSize = wide ? 8 : 4;

        byte[] newIinf = xmpItemId != 0 ? iinfBytes : AppendInfe(iinfBytes, newId);
        byte[]? newIref = BuildIref(irefBytes, newId, primaryId);

        long oldMetaEnd = metaInfo.End;
        long newMetaSize = MeasureMeta(meta, metaInfo, newIinf, newIref, iloc, offsetSize, newId);
        long delta = newMetaSize - metaInfo.Size;

        long newFileLengthBeforeXmp = 0;
        foreach (var (box, how) in plan)
        {
            newFileLengthBeforeXmp += how == Emit.Meta ? newMetaSize : box.Size;
        }

        bool bigMdat = 8 + (long)newXmp.Length > uint.MaxValue;
        int mdatHeader = bigMdat ? 16 : 8;
        long xmpOffset = newFileLengthBeforeXmp + mdatHeader;

        byte[] newIloc = BuildIloc(iloc, newId, xmpOffset, newXmp.Length, offsetSize, oldMetaEnd, delta);
        byte[] newMeta = AssembleMeta(meta, metaInfo, newIinf, newIloc, newIref);
        if (newMeta.Length != newMetaSize) throw new InvalidOperationException("Meta size changed while writing.");

        // ---- emit ----
        using var output = File.Create(destPath);
        foreach (var (box, how) in plan)
        {
            switch (how)
            {
                case Emit.Meta:
                    output.Write(newMeta);
                    break;

                case Emit.FreeBox:
                {
                    // An old packet in a uuid box: same size so nothing behind it moves, but it becomes a 'free' box
                    // and its contents are blanked, so a tag removed since then is not left readable in the file.
                    var header = new byte[box.HeaderLength];
                    input.Position = box.Start;
                    input.ReadExactly(header);
                    "free"u8.CopyTo(header.AsSpan(4, 4));
                    output.Write(header);
                    output.Write(new byte[box.PayloadLength]);
                    break;
                }

                default:
                    if (box.ExtendsToEnd)
                    {
                        // "Runs to the end of the file" would swallow the packet box that follows: give it its real size.
                        if (box.Size > uint.MaxValue) throw new NotSupportedException("Last box too large to resize.");
                        var header = new byte[box.HeaderLength];
                        input.Position = box.Start;
                        input.ReadExactly(header);
                        BinaryPrimitives.WriteUInt32BigEndian(header, (uint)box.Size);
                        output.Write(header);
                        CopyRange(input, output, box.PayloadStart, box.PayloadLength, zeroRanges);
                    }
                    else
                    {
                        CopyRange(input, output, box.Start, box.Size, zeroRanges);
                    }
                    break;
            }
        }

        if (bigMdat)
        {
            Span<byte> header = stackalloc byte[16];
            BinaryPrimitives.WriteUInt32BigEndian(header, 1);
            "mdat"u8.CopyTo(header[4..8]);
            BinaryPrimitives.WriteUInt64BigEndian(header[8..16], (ulong)(16 + newXmp.Length));
            output.Write(header);
        }
        else
        {
            Span<byte> header = stackalloc byte[8];
            BinaryPrimitives.WriteUInt32BigEndian(header, (uint)(8 + newXmp.Length));
            "mdat"u8.CopyTo(header[4..8]);
            output.Write(header);
        }
        output.Write(newXmp);
    }

    private enum Emit { Copy, Meta, FreeBox }

    // ───────────────────────────── meta pieces ─────────────────────────────

    private static uint NextItemId(List<InfeInfo> items, IlocBox iloc)
    {
        uint max = 0;
        foreach (var item in items) max = Math.Max(max, item.ItemId);
        foreach (var entry in iloc.Entries) max = Math.Max(max, entry.ItemId);
        if (max == uint.MaxValue) throw new NotSupportedException("No free item id.");
        uint next = max + 1;
        if (iloc.Version < 2 && next > ushort.MaxValue) throw new NotSupportedException("Item ids too large for this iloc version.");
        return next;
    }

    private static byte[] AppendInfe(byte[] iinf, uint itemId)
    {
        int version = iinf[8];
        uint count = version == 0 ? BinaryPrimitives.ReadUInt16BigEndian(iinf.AsSpan(12)) : BinaryPrimitives.ReadUInt32BigEndian(iinf.AsSpan(12));

        bool wideId = itemId > ushort.MaxValue;
        using var infe = new MemoryStream();
        var contentType = Encoding.ASCII.GetBytes(XmpContentType);
        int idLength = wideId ? 4 : 2;
        int infeSize = 8 + 4 + idLength + 2 + 4 + 1 + contentType.Length + 1;

        WriteUInt32(infe, (uint)infeSize);
        infe.Write("infe"u8);
        infe.WriteByte((byte)(wideId ? 3 : 2));
        infe.Write(new byte[3]);                       // flags: not hidden
        if (wideId) WriteUInt32(infe, itemId); else WriteUInt16(infe, (ushort)itemId);
        WriteUInt16(infe, 0);                          // protection index
        infe.Write("mime"u8);
        infe.WriteByte(0);                             // item name: empty
        infe.Write(contentType);
        infe.WriteByte(0);

        var result = new byte[iinf.Length + infeSize];
        iinf.CopyTo(result, 0);
        infe.ToArray().CopyTo(result, iinf.Length);

        BinaryPrimitives.WriteUInt32BigEndian(result, (uint)result.Length);
        if (version == 0)
        {
            if (count + 1 > ushort.MaxValue) throw new NotSupportedException("Too many items.");
            BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(12), (ushort)(count + 1));
        }
        else
        {
            BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(12), count + 1);
        }
        return result;
    }

    private static uint ParsePitm(byte[] pitm)
    {
        if (pitm.Length < 14) throw new InvalidDataException("pitm too short.");
        return pitm[8] == 0
            ? BinaryPrimitives.ReadUInt16BigEndian(pitm.AsSpan(12))
            : BinaryPrimitives.ReadUInt32BigEndian(pitm.AsSpan(12));
    }

    /// <summary>The iref box with a <c>cdsc</c> ("describes") reference from the XMP item to the primary picture; null when
    /// there is nothing to change (no primary item known, or the link is already there).</summary>
    private static byte[]? BuildIref(byte[]? existing, uint xmpId, uint? primaryId)
    {
        if (primaryId is null) return existing;

        int version = existing is null ? ((xmpId > ushort.MaxValue || primaryId > ushort.MaxValue) ? 1 : 0) : existing[8];
        int idLength = version == 0 ? 2 : 4;
        if (version == 0 && (xmpId > ushort.MaxValue || primaryId > ushort.MaxValue))
        {
            throw new NotSupportedException("Item ids too large for this iref version.");
        }

        if (existing is not null)
        {
            int pos = 12;
            while (pos + 8 <= existing.Length)
            {
                uint size = BinaryPrimitives.ReadUInt32BigEndian(existing.AsSpan(pos));
                if (size < 8 || pos + size > existing.Length) throw new InvalidDataException("Bad iref child.");
                string type = Encoding.ASCII.GetString(existing, pos + 4, 4);
                if (type == "cdsc" && size >= 8 + idLength + 2)
                {
                    uint from = version == 0
                        ? BinaryPrimitives.ReadUInt16BigEndian(existing.AsSpan(pos + 8))
                        : BinaryPrimitives.ReadUInt32BigEndian(existing.AsSpan(pos + 8));
                    if (from == xmpId) return existing;   // already described
                }
                pos += (int)size;
            }
        }

        using var child = new MemoryStream();
        WriteUInt32(child, (uint)(8 + idLength + 2 + idLength));
        child.Write("cdsc"u8);
        WriteId(child, xmpId, idLength);
        WriteUInt16(child, 1);
        WriteId(child, primaryId.Value, idLength);
        var childBytes = child.ToArray();

        byte[] result;
        if (existing is null)
        {
            result = new byte[12 + childBytes.Length];
            "iref"u8.CopyTo(result.AsSpan(4));
            result[8] = (byte)version;
            childBytes.CopyTo(result, 12);
        }
        else
        {
            result = new byte[existing.Length + childBytes.Length];
            existing.CopyTo(result, 0);
            childBytes.CopyTo(result, existing.Length);
        }
        BinaryPrimitives.WriteUInt32BigEndian(result, (uint)result.Length);
        return result;
    }

    private static long MeasureMeta(MetaBox meta, BoxInfo metaInfo, byte[] iinf, byte[]? iref, IlocBox iloc, int offsetSize, uint newId)
    {
        // iloc's size depends on the entry layout only, never on the offset values, so a trial build with zeros measures it.
        var trial = BuildIloc(iloc, newId, 0, 1, offsetSize, long.MaxValue, 0);
        return AssembleMeta(meta, metaInfo, iinf, trial, iref).Length;
    }

    private static byte[] AssembleMeta(MetaBox meta, BoxInfo metaInfo, byte[] iinf, byte[] iloc, byte[]? iref)
    {
        using var body = new MemoryStream();
        body.Write(meta.FullBoxHeader);

        bool irefWritten = false;
        foreach (var (type, bytes) in meta.Children)
        {
            switch (type)
            {
                case "iinf": body.Write(iinf); break;
                case "iloc": body.Write(iloc); break;
                case "iref":
                    body.Write(iref ?? bytes);
                    irefWritten = true;
                    break;
                default: body.Write(bytes); break;
            }
        }
        if (!irefWritten && iref is not null)
        {
            body.Write(iref);
        }

        long total = metaInfo.HeaderLength + body.Length;
        var result = new byte[total];
        if (metaInfo.HeaderLength == 16)
        {
            BinaryPrimitives.WriteUInt32BigEndian(result, 1);
            "meta"u8.CopyTo(result.AsSpan(4));
            BinaryPrimitives.WriteUInt64BigEndian(result.AsSpan(8), (ulong)total);
        }
        else
        {
            if (total > uint.MaxValue) throw new NotSupportedException("meta box too large.");
            BinaryPrimitives.WriteUInt32BigEndian(result, (uint)total);
            "meta"u8.CopyTo(result.AsSpan(4));
        }
        body.ToArray().CopyTo(result, metaInfo.HeaderLength);
        return result;
    }

    /// <summary>
    /// Re-encodes iloc: every offset becomes absolute (base offsets are folded in) and, for file-offset data that lies
    /// behind the grown meta box, is shifted by <paramref name="delta"/>. The XMP item points at its new box.
    /// </summary>
    private static byte[] BuildIloc(IlocBox iloc, uint xmpId, long xmpOffset, int xmpLength, int offsetSize, long oldMetaEnd, long delta)
    {
        bool v1Plus = iloc.Version >= 1;
        int indexSize = v1Plus ? iloc.IndexSize : 0;

        var entries = new List<IlocEntry>();
        foreach (var entry in iloc.Entries)
        {
            if (entry.ItemId == xmpId) continue;   // replaced below

            var copy = new IlocEntry { ItemId = entry.ItemId, Method = entry.Method, DataReference = entry.DataReference };
            foreach (var extent in entry.Extents)
            {
                ulong absolute = entry.BaseOffset + extent.Offset;
                if (entry.Method == 0 && entry.DataReference == 0 && absolute >= (ulong)oldMetaEnd)
                {
                    absolute = (ulong)((long)absolute + delta);
                }
                copy.Extents.Add(new Extent(extent.Index, absolute, extent.Length));
            }
            entries.Add(copy);
        }

        var xmpEntry = new IlocEntry { ItemId = xmpId, Method = 0, DataReference = 0 };
        xmpEntry.Extents.Add(new Extent(0, (ulong)xmpOffset, (ulong)xmpLength));
        entries.Add(xmpEntry);

        using var body = new MemoryStream();
        body.WriteByte((byte)iloc.Version);
        body.Write(new byte[3]);                                       // flags
        body.WriteByte((byte)((offsetSize << 4) | offsetSize));        // offset size | length size
        body.WriteByte((byte)(0 << 4 | indexSize));                    // base offset size (folded away) | index size
        if (iloc.Version < 2) WriteUInt16(body, (ushort)entries.Count); else WriteUInt32(body, (uint)entries.Count);

        foreach (var entry in entries)
        {
            if (iloc.Version < 2) WriteUInt16(body, (ushort)entry.ItemId); else WriteUInt32(body, entry.ItemId);
            if (v1Plus) WriteUInt16(body, (ushort)entry.Method);
            WriteUInt16(body, (ushort)entry.DataReference);
            WriteUInt16(body, (ushort)entry.Extents.Count);
            foreach (var extent in entry.Extents)
            {
                if (indexSize > 0) WriteUnsigned(body, extent.Index, indexSize);
                WriteUnsigned(body, extent.Offset, offsetSize);
                WriteUnsigned(body, extent.Length, offsetSize);
            }
        }

        var result = new byte[8 + body.Length];
        BinaryPrimitives.WriteUInt32BigEndian(result, (uint)result.Length);
        "iloc"u8.CopyTo(result.AsSpan(4));
        body.ToArray().CopyTo(result, 8);
        return result;
    }

    // ───────────────────────────── parsing ─────────────────────────────

    private static List<BoxInfo> ReadTopLevel(Stream stream)
    {
        long length = stream.Length;
        var boxes = new List<BoxInfo>();
        Span<byte> header = stackalloc byte[16];
        long position = 0;

        while (position < length)
        {
            if (length - position < 8) throw new NotSupportedException("Unexpected bytes after the last box.");

            stream.Position = position;
            stream.ReadExactly(header[..8]);
            uint size32 = BinaryPrimitives.ReadUInt32BigEndian(header);
            string type = Encoding.ASCII.GetString(header[4..8]);

            long size = size32;
            int headerLength = 8;
            bool toEnd = false;
            if (size32 == 1)
            {
                if (length - position < 16) throw new NotSupportedException("Truncated box header.");
                stream.ReadExactly(header[8..16]);
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(header[8..16]);
                headerLength = 16;
            }
            else if (size32 == 0)
            {
                size = length - position;
                toEnd = true;
            }

            if (size < headerLength || position + size > length) throw new NotSupportedException("Box runs past the end of the file.");

            boxes.Add(new BoxInfo(type, position, size, headerLength, toEnd));
            position += size;
        }

        if (boxes.Count == 0) throw new NotSupportedException("Empty file.");
        return boxes;
    }

    private static MetaBox ParseMeta(Stream stream, BoxInfo metaInfo)
    {
        if (metaInfo.Size > MaxMetaBytes || metaInfo.ExtendsToEnd) throw new NotSupportedException("Unsupported meta box.");

        var bytes = new byte[metaInfo.Size];
        stream.Position = metaInfo.Start;
        stream.ReadExactly(bytes);

        int pos = metaInfo.HeaderLength;
        if (bytes.Length < pos + 4) throw new InvalidDataException("meta too short.");
        var fullBoxHeader = bytes.AsSpan(pos, 4).ToArray();
        pos += 4;

        var children = new List<(string, byte[])>();
        while (pos < bytes.Length)
        {
            if (bytes.Length - pos < 8) throw new NotSupportedException("Bytes after the last meta child.");
            uint size = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(pos));
            if (size < 8 || pos + (long)size > bytes.Length) throw new NotSupportedException("Unsupported meta child size.");   // also 0 and 1
            string type = Encoding.ASCII.GetString(bytes, pos + 4, 4);
            children.Add((type, bytes.AsSpan(pos, (int)size).ToArray()));
            pos += (int)size;
        }

        return new MetaBox { Box = metaInfo, FullBoxHeader = fullBoxHeader, Children = children };
    }

    private static byte[]? FindChild(MetaBox meta, string type)
    {
        foreach (var (childType, bytes) in meta.Children)
        {
            if (childType == type) return bytes;
        }
        return null;
    }

    private static List<InfeInfo> ParseIinf(byte[] iinf)
    {
        if (iinf.Length < 14) throw new InvalidDataException("iinf too short.");
        int version = iinf[8];
        int pos = version == 0 ? 14 : 16;
        if (iinf.Length < pos) throw new InvalidDataException("iinf too short.");

        var items = new List<InfeInfo>();
        while (pos + 8 <= iinf.Length)
        {
            uint size = BinaryPrimitives.ReadUInt32BigEndian(iinf.AsSpan(pos));
            if (size < 8 || pos + (long)size > iinf.Length) throw new InvalidDataException("Bad infe size.");
            if (Encoding.ASCII.GetString(iinf, pos + 4, 4) == "infe")
            {
                items.Add(ParseInfe(iinf.AsSpan(pos, (int)size)));
            }
            pos += (int)size;
        }
        return items;
    }

    private static InfeInfo ParseInfe(ReadOnlySpan<byte> infe)
    {
        if (infe.Length < 16) throw new InvalidDataException("infe too short.");
        int version = infe[8];
        if (version < 2)
        {
            // Pre-HEIF entries carry no item type; they are never the XMP item.
            return new InfeInfo(BinaryPrimitives.ReadUInt16BigEndian(infe[12..]), string.Empty, null);
        }

        int pos = 12;
        uint id;
        if (version == 2) { id = BinaryPrimitives.ReadUInt16BigEndian(infe[pos..]); pos += 2; }
        else { id = BinaryPrimitives.ReadUInt32BigEndian(infe[pos..]); pos += 4; }
        pos += 2;                                                       // protection index
        if (infe.Length < pos + 4) throw new InvalidDataException("infe too short.");
        string itemType = Encoding.ASCII.GetString(infe.Slice(pos, 4));
        pos += 4;

        ReadCString(infe, ref pos);                                     // item name
        string? contentType = itemType == "mime" ? ReadCString(infe, ref pos) : null;
        return new InfeInfo(id, itemType, contentType);
    }

    private static string ReadCString(ReadOnlySpan<byte> span, ref int pos)
    {
        int start = pos;
        while (pos < span.Length && span[pos] != 0) pos++;
        var text = Encoding.UTF8.GetString(span[start..pos]);
        if (pos < span.Length) pos++;   // the terminator
        return text;
    }

    private static IlocBox ParseIloc(byte[] bytes)
    {
        if (bytes.Length < 16) throw new InvalidDataException("iloc too short.");
        var iloc = new IlocBox { Version = bytes[8] };
        if (iloc.Version > 2) throw new NotSupportedException("Unknown iloc version.");

        int pos = 12;
        int offsetSize = bytes[pos] >> 4;
        int lengthSize = bytes[pos] & 0xF;
        pos++;
        int baseOffsetSize = bytes[pos] >> 4;
        iloc.IndexSize = iloc.Version >= 1 ? bytes[pos] & 0xF : 0;
        pos++;

        foreach (int size in new[] { offsetSize, lengthSize, baseOffsetSize, iloc.IndexSize })
        {
            if (size is not (0 or 4 or 8)) throw new NotSupportedException("Unusual iloc field size.");
        }

        uint count;
        if (iloc.Version < 2) { count = ReadUInt16(bytes, ref pos); }
        else { count = ReadUInt32(bytes, ref pos); }

        for (uint index = 0; index < count; index++)
        {
            var entry = new IlocEntry
            {
                ItemId = iloc.Version < 2 ? ReadUInt16(bytes, ref pos) : ReadUInt32(bytes, ref pos)
            };
            if (iloc.Version >= 1) entry.Method = (int)(ReadUInt16(bytes, ref pos) & 0xF);
            entry.DataReference = (int)ReadUInt16(bytes, ref pos);
            entry.BaseOffset = ReadUnsigned(bytes, ref pos, baseOffsetSize);

            uint extentCount = ReadUInt16(bytes, ref pos);
            for (uint extent = 0; extent < extentCount; extent++)
            {
                ulong extentIndex = iloc.IndexSize > 0 ? ReadUnsigned(bytes, ref pos, iloc.IndexSize) : 0;
                ulong offset = ReadUnsigned(bytes, ref pos, offsetSize);
                ulong length = ReadUnsigned(bytes, ref pos, lengthSize);
                entry.Extents.Add(new Extent(extentIndex, offset, length));
            }
            iloc.Entries.Add(entry);
        }

        return iloc;
    }

    private static bool IsLegacyXmpUuid(Stream stream, BoxInfo box, out byte[] payload)
    {
        payload = [];
        if (box.Type != "uuid" || box.ExtendsToEnd || box.PayloadLength < 16 || box.PayloadLength > MaxXmpBytes + 16) return false;

        Span<byte> uuid = stackalloc byte[16];
        stream.Position = box.PayloadStart;
        stream.ReadExactly(uuid);
        if (!uuid.SequenceEqual(XmpUuid)) return false;

        payload = new byte[box.PayloadLength - 16];
        stream.ReadExactly(payload);
        return true;
    }

    // ───────────────────────────── byte helpers ─────────────────────────────

    private static uint ReadUInt16(byte[] bytes, ref int pos)
    {
        if (pos + 2 > bytes.Length) throw new InvalidDataException("Truncated box.");
        var value = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(pos));
        pos += 2;
        return value;
    }

    private static uint ReadUInt32(byte[] bytes, ref int pos)
    {
        if (pos + 4 > bytes.Length) throw new InvalidDataException("Truncated box.");
        var value = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(pos));
        pos += 4;
        return value;
    }

    private static ulong ReadUnsigned(byte[] bytes, ref int pos, int size)
    {
        switch (size)
        {
            case 0:
                return 0;
            case 4:
                return ReadUInt32(bytes, ref pos);
            default:
                if (pos + 8 > bytes.Length) throw new InvalidDataException("Truncated box.");
                var value = BinaryPrimitives.ReadUInt64BigEndian(bytes.AsSpan(pos));
                pos += 8;
                return value;
        }
    }

    private static void WriteUInt16(Stream stream, ushort value)
    {
        Span<byte> buffer = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(buffer, value);
        stream.Write(buffer);
    }

    private static void WriteUInt32(Stream stream, uint value)
    {
        Span<byte> buffer = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(buffer, value);
        stream.Write(buffer);
    }

    private static void WriteId(Stream stream, uint value, int size)
    {
        if (size == 2) WriteUInt16(stream, (ushort)value); else WriteUInt32(stream, value);
    }

    private static void WriteUnsigned(Stream stream, ulong value, int size)
    {
        if (size == 4)
        {
            if (value > uint.MaxValue) throw new NotSupportedException("Offset does not fit in 4 bytes.");
            WriteUInt32(stream, (uint)value);
            return;
        }

        Span<byte> buffer = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(buffer, value);
        stream.Write(buffer);
    }

    /// <summary>Copies <paramref name="count"/> bytes from <paramref name="start"/>, writing zeros over any part that lies in a zero range.</summary>
    private static void CopyRange(Stream input, Stream output, long start, long count, List<(long Start, long Length)> zeroRanges)
    {
        var buffer = new byte[(int)Math.Min(count, 81920)];
        long position = start;
        long end = start + count;

        input.Position = start;
        while (position < end)
        {
            int want = (int)Math.Min(buffer.Length, end - position);
            int read = input.Read(buffer, 0, want);
            if (read == 0) throw new EndOfStreamException();

            foreach (var (zeroStart, zeroLength) in zeroRanges)
            {
                long from = Math.Max(position, zeroStart);
                long to = Math.Min(position + read, zeroStart + zeroLength);
                if (from < to) Array.Clear(buffer, (int)(from - position), (int)(to - from));
            }

            output.Write(buffer, 0, read);
            position += read;
        }
    }
}
