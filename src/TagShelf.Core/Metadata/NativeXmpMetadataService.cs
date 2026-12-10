using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using System.Xml.Linq;

namespace TagShelf.Core.Metadata;

/// <summary>
/// Pure-.NET zero-dependency XMP metadata reader/writer for formats where the Windows Property System
/// has no native writer (.png, .webp, .heic, .avif, .mov, .mp4, .m4v).
/// Losslessly embeds standard Adobe XMP packets (dc:subject + xmp:Rating + MicrosoftPhoto tags/rating)
/// without re-encoding media.
/// <list type="bullet">
/// <item>PNG / WebP: a chunk, written to a temporary copy that replaces the file.</item>
/// <item>HEIC / HEIF / AVIF: the standard XMP item (see <see cref="HeifXmp"/>); the item tables are rewritten and the
/// offsets behind them shifted, so this is a full copy as well.</item>
/// <item>MP4 / MOV / M4V: an Adobe XMP <c>uuid</c> box at the very end of the file, edited in place — only the tail is
/// touched, so rating a multi-gigabyte video no longer copies all of it.</item>
/// </list>
/// </summary>
public sealed class NativeXmpMetadataService
{
    private static readonly XNamespace XNs = "adobe:ns:meta/";
    private static readonly XNamespace RdfNs = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";
    private static readonly XNamespace DcNs = "http://purl.org/dc/elements/1.1/";
    private static readonly XNamespace XmpNs = "http://ns.adobe.com/xap/1.0/";
    private static readonly XNamespace MicrosoftPhotoNs = "http://ns.microsoft.com/photo/1.0/";

    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly byte[] PngXmpKeyword = Encoding.ASCII.GetBytes("XML:com.adobe.xmp\0");
    private static readonly byte[] JpegXmpHeader = Encoding.ASCII.GetBytes("http://ns.adobe.com/xap/1.0/\0");
    private const int MaxJpegXmpPayloadBytes = 65533 - 29;

    // Adobe XMP Specification Part 3 UUID for MP4 / MOV (HEIC / AVIF use the HEIF XMP item instead; older versions of
    // this app wrote this box into them, so it is still read there)
    private static readonly byte[] IsoBmffXmpUuid = HeifXmp.XmpUuid;

    private static readonly uint[] Crc32Table = BuildCrc32Table();

    public static bool SupportsExtension(string extension) => extension.ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" or ".png" or ".webp" or ".heic" or ".heif" or ".avif" or ".mov" or ".mp4" or ".m4v" => true,
        _ => false
    };

    public bool TryReadXmpMetadata(string filePath, out string[] tags, out int rating)
    {
        tags = [];
        rating = 0;

        try
        {
            var ext = Path.GetExtension(filePath).ToLowerInvariant();
            if (!SupportsExtension(ext) || !File.Exists(filePath)) return false;

            var xmpBytes = ext switch
            {
                ".jpg" or ".jpeg" => ReadJpegXmp(filePath),
                ".png" => ReadPngXmp(filePath),
                ".webp" => ReadWebpXmp(filePath),
                ".heic" or ".heif" or ".avif" => HeifXmp.Read(filePath) ?? ReadIsoBmffXmp(filePath),
                ".mov" or ".mp4" or ".m4v" => ReadIsoBmffXmp(filePath),
                _ => null
            };

            if (xmpBytes is null || xmpBytes.Length == 0) return false;

            ParseXmpPacket(xmpBytes, out tags, out rating);
            return tags.Length > 0 || rating > 0;
        }
        catch
        {
            return false;
        }
    }

    public void WriteTags(string filePath, IReadOnlyList<string> tags, bool preserveDateModified)
    {
        var normalized = WindowsPropertyMetadataService.NormalizeTags(tags);
        UpdateFileXmp(filePath, preserveDateModified, existingXmp =>
            BuildUpdatedXmpPacket(existingXmp, updateTags: true, tags: normalized, updateRating: false, rating: 0));
    }

    public void WriteRating(string filePath, int rating, bool preserveDateModified)
    {
        int clamped = Math.Clamp(rating, 0, 5);
        UpdateFileXmp(filePath, preserveDateModified, existingXmp =>
            BuildUpdatedXmpPacket(existingXmp, updateTags: false, tags: [], updateRating: true, rating: clamped));
    }

    private static void UpdateFileXmp(string filePath, bool preserveDateModified, Func<byte[]?, byte[]> transformXmp)
    {
        var ext = Path.GetExtension(filePath).ToLowerInvariant();
        if (!SupportsExtension(ext))
        {
            throw new NotSupportedException(
                $"Built-in metadata writer does not support '{ext}' files. Install exiftool.exe on PATH for this format.");
        }

        DateTime originalCreationUtc = File.GetCreationTimeUtc(filePath);
        DateTime originalLastWriteUtc = File.GetLastWriteTimeUtc(filePath);

        string tempPath = filePath + ".tagshelf.tmp";
        try
        {
            switch (ext)
            {
                case ".jpg":
                case ".jpeg":
                    WriteJpegXmp(filePath, tempPath, transformXmp);
                    File.Move(tempPath, filePath, overwrite: true);
                    break;
                case ".png":
                    WritePngXmp(filePath, tempPath, transformXmp);
                    File.Move(tempPath, filePath, overwrite: true);
                    break;
                case ".webp":
                    WriteWebpXmp(filePath, tempPath, transformXmp);
                    File.Move(tempPath, filePath, overwrite: true);
                    break;
                case ".heic":
                case ".heif":
                case ".avif":
                    HeifXmp.Write(filePath, tempPath, transformXmp);
                    File.Move(tempPath, filePath, overwrite: true);
                    break;
                case ".mov":
                case ".mp4":
                case ".m4v":
                    // Edited where it lies: nothing but the last few kilobytes is touched, however large the video is.
                    WriteIsoBmffXmpInPlace(filePath, transformXmp);
                    break;
            }

            if (preserveDateModified)
            {
                File.SetCreationTimeUtc(filePath, originalCreationUtc);
                File.SetLastWriteTimeUtc(filePath, originalLastWriteUtc);
            }

            SHChangeNotify(0x00002000 /* SHCNE_UPDATEITEM */, 0x0005 /* SHCNF_PATHW */, filePath, IntPtr.Zero);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { /* ignore cleanup error */ }
            }
        }
    }

    // ───────────────────────────── XMP XML Packet ─────────────────────────────

    private static void ParseXmpPacket(byte[] xmpBytes, out string[] tags, out int rating)
    {
        tags = [];
        rating = 0;

        var doc = TryParseXmpDocument(xmpBytes);
        if (doc is null) return;

        var descriptions = doc.Descendants(RdfNs + "Description").ToList();
        var tagList = new List<string>();

        foreach (var desc in descriptions)
        {
            // dc:subject -> rdf:Bag -> rdf:li
            foreach (var li in desc.Elements(DcNs + "subject").Descendants(RdfNs + "li"))
            {
                if (!string.IsNullOrWhiteSpace(li.Value))
                {
                    tagList.Add(li.Value.Trim());
                }
            }

            // MicrosoftPhoto:LastKeywordXMP fallback
            if (tagList.Count == 0)
            {
                foreach (var li in desc.Elements(MicrosoftPhotoNs + "LastKeywordXMP").Descendants(RdfNs + "li"))
                {
                    if (!string.IsNullOrWhiteSpace(li.Value))
                    {
                        tagList.Add(li.Value.Trim());
                    }
                }
            }

            if (rating == 0)
            {
                string? ratingText = desc.Attribute(XmpNs + "Rating")?.Value
                    ?? desc.Element(XmpNs + "Rating")?.Value;
                if (int.TryParse(ratingText, out int parsedStars) && parsedStars > 0)
                {
                    rating = Math.Clamp(parsedStars, 0, 5);
                }
                else
                {
                    string? msRatingText = desc.Attribute(MicrosoftPhotoNs + "Rating")?.Value
                        ?? desc.Element(MicrosoftPhotoNs + "Rating")?.Value;
                    if (int.TryParse(msRatingText, out int msRating) && msRating > 0)
                    {
                        rating = msRating switch
                        {
                            >= 88 => 5,
                            >= 63 => 4,
                            >= 38 => 3,
                            >= 13 => 2,
                            _ => 1
                        };
                    }
                }
            }
        }

        tags = WindowsPropertyMetadataService.NormalizeTags(tagList);
    }

    private static byte[] BuildUpdatedXmpPacket(
        byte[]? existingXmpBytes,
        bool updateTags,
        string[] tags,
        bool updateRating,
        int rating)
    {
        XDocument doc = (existingXmpBytes is not null ? TryParseXmpDocument(existingXmpBytes) : null)
            ?? CreateEmptyXmpDocument();

        var root = doc.Root ?? CreateEmptyXmpDocument().Root!;
        var rdf = root.Element(RdfNs + "RDF");
        if (rdf is null)
        {
            rdf = new XElement(RdfNs + "RDF", new XAttribute(XNamespace.Xmlns + "rdf", RdfNs.NamespaceName));
            root.Add(rdf);
        }

        var description = rdf.Element(RdfNs + "Description");
        if (description is null)
        {
            description = new XElement(
                RdfNs + "Description",
                new XAttribute(RdfNs + "about", string.Empty));
            rdf.Add(description);
        }

        EnsureNamespacePrefix(description, "dc", DcNs);
        EnsureNamespacePrefix(description, "xmp", XmpNs);
        EnsureNamespacePrefix(description, "MicrosoftPhoto", MicrosoftPhotoNs);

        if (updateTags)
        {
            // Remove existing subject/keyword elements across all Description nodes so no stale duplicates remain
            foreach (var desc in rdf.Elements(RdfNs + "Description"))
            {
                desc.Elements(DcNs + "subject").Remove();
                desc.Elements(MicrosoftPhotoNs + "LastKeywordXMP").Remove();
            }

            if (tags.Length > 0)
            {
                var subjectBag = new XElement(RdfNs + "Bag", tags.Select(tag => new XElement(RdfNs + "li", tag)));
                description.Add(new XElement(DcNs + "subject", subjectBag));

                var msBag = new XElement(RdfNs + "Bag", tags.Select(tag => new XElement(RdfNs + "li", tag)));
                description.Add(new XElement(MicrosoftPhotoNs + "LastKeywordXMP", msBag));
            }
        }

        if (updateRating)
        {
            foreach (var desc in rdf.Elements(RdfNs + "Description"))
            {
                desc.Attribute(XmpNs + "Rating")?.Remove();
                desc.Elements(XmpNs + "Rating").Remove();
                desc.Attribute(MicrosoftPhotoNs + "Rating")?.Remove();
                desc.Elements(MicrosoftPhotoNs + "Rating").Remove();
            }

            if (rating > 0)
            {
                int msPercent = rating switch
                {
                    1 => 1,
                    2 => 25,
                    3 => 50,
                    4 => 75,
                    _ => 99
                };
                description.SetAttributeValue(XmpNs + "Rating", rating);
                description.SetAttributeValue(MicrosoftPhotoNs + "Rating", msPercent);
            }
        }

        var xmlBody = doc.ToString(SaveOptions.DisableFormatting);
        var packet = $"<?xpacket begin=\"\uFEFF\" id=\"W5M0MpCehiHzreSzNTczkc9d\"?>\n{xmlBody}\n<?xpacket end=\"w\"?>";
        return Encoding.UTF8.GetBytes(packet);
    }

    private static XDocument CreateEmptyXmpDocument() =>
        new(
            new XElement(
                XNs + "xmpmeta",
                new XAttribute(XNamespace.Xmlns + "x", XNs.NamespaceName),
                new XElement(
                    RdfNs + "RDF",
                    new XAttribute(XNamespace.Xmlns + "rdf", RdfNs.NamespaceName),
                    new XElement(
                        RdfNs + "Description",
                        new XAttribute(RdfNs + "about", string.Empty),
                        new XAttribute(XNamespace.Xmlns + "dc", DcNs.NamespaceName),
                        new XAttribute(XNamespace.Xmlns + "xmp", XmpNs.NamespaceName),
                        new XAttribute(XNamespace.Xmlns + "MicrosoftPhoto", MicrosoftPhotoNs.NamespaceName)))));

    private static void EnsureNamespacePrefix(XElement element, string prefix, XNamespace ns)
    {
        if (element.GetPrefixOfNamespace(ns) is null)
        {
            element.SetAttributeValue(XNamespace.Xmlns + prefix, ns.NamespaceName);
        }
    }

    private static XDocument? TryParseXmpDocument(byte[] xmpBytes)
    {
        try
        {
            var text = Encoding.UTF8.GetString(xmpBytes).Trim('\0', ' ', '\t', '\r', '\n', '\uFEFF');

            // Some JPEGs (e.g. older Getty / Photoshop CS3 workflows) have multiple concatenated
            // <x:xmpmeta>...</x:xmpmeta> packets in a single APP1 segment. Extract each block
            // individually and merge them into a single valid XDocument.
            var packets = ExtractXmpMetaPackets(text);
            if (packets.Count > 1)
            {
                return MergeXmpPackets(packets);
            }

            if (packets.Count == 1)
            {
                return XDocument.Parse(packets[0]);
            }

            int rdfStart = text.IndexOf("<rdf:RDF", StringComparison.OrdinalIgnoreCase);
            if (rdfStart < 0) return null;
            int rdfEnd = text.LastIndexOf("</rdf:RDF>", StringComparison.OrdinalIgnoreCase);
            if (rdfEnd >= rdfStart)
            {
                text = text[rdfStart..(rdfEnd + "</rdf:RDF>".Length)];
            }

            return XDocument.Parse(text);
        }
        catch
        {
            return null;
        }
    }

    private static List<string> ExtractXmpMetaPackets(string text)
    {
        var packets = new List<string>();
        const string openTag = "<x:xmpmeta";
        const string closeTag = "</x:xmpmeta>";
        int searchFrom = 0;

        while (searchFrom < text.Length)
        {
            int startIdx = text.IndexOf(openTag, searchFrom, StringComparison.OrdinalIgnoreCase);
            if (startIdx < 0) break;

            int endIdx = text.IndexOf(closeTag, startIdx, StringComparison.OrdinalIgnoreCase);
            if (endIdx < 0) break;

            int packetEnd = endIdx + closeTag.Length;
            packets.Add(text[startIdx..packetEnd]);
            searchFrom = packetEnd;
        }

        return packets;
    }

    private static XDocument? MergeXmpPackets(List<string> packets)
    {
        // Use the last valid packet as the base (typically the most recent/complete edit)
        // and preserve any <rdf:Description> elements from earlier packets whose namespaces
        // aren't already represented.
        var parsedDocs = new List<XDocument>();
        foreach (string packet in packets)
        {
            try
            {
                parsedDocs.Add(XDocument.Parse(packet));
            }
            catch
            {
                // Skip malformed packet and keep going with the valid ones.
            }
        }

        if (parsedDocs.Count == 0) return null;
        if (parsedDocs.Count == 1) return parsedDocs[0];

        XDocument baseDoc = parsedDocs[^1];
        var baseRdf = baseDoc.Descendants(RdfNs + "RDF").FirstOrDefault();
        if (baseRdf is null) return baseDoc;

        // Collect existing dc:subject values from base so we don't lose tags from earlier packets.
        var existingSubjects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var li in baseRdf.Descendants(DcNs + "subject").Descendants(RdfNs + "li"))
        {
            var val = li.Value.Trim();
            if (!string.IsNullOrEmpty(val)) existingSubjects.Add(val);
        }

        for (int index = 0; index < parsedDocs.Count - 1; index++)
        {
            var earlierRdf = parsedDocs[index].Descendants(RdfNs + "RDF").FirstOrDefault();
            if (earlierRdf is null) continue;

            foreach (var li in earlierRdf.Descendants(DcNs + "subject").Descendants(RdfNs + "li"))
            {
                var val = li.Value.Trim();
                if (!string.IsNullOrEmpty(val) && existingSubjects.Add(val))
                {
                    var baseBag = baseRdf.Descendants(DcNs + "subject").Descendants(RdfNs + "Bag").FirstOrDefault();
                    baseBag?.Add(new XElement(RdfNs + "li", val));
                }
            }
        }

        return baseDoc;
    }

    // ───────────────────────────── JPEG (APP1 XMP segment) ─────────────────────────────

    private static byte[]? ReadJpegXmp(string filePath)
    {
        using var stream = File.OpenRead(filePath);
        if (stream.ReadByte() != 0xFF || stream.ReadByte() != 0xD8) return null;

        Span<byte> lengthBytes = stackalloc byte[2];
        byte[] headerBuffer = new byte[JpegXmpHeader.Length];

        while (true)
        {
            int prefix = stream.ReadByte();
            if (prefix != 0xFF) break;

            int marker;
            do
            {
                marker = stream.ReadByte();
            } while (marker == 0xFF);

            if (marker < 0 || marker == 0xDA || marker == 0xD9) break;
            if (marker is (>= 0xD0 and <= 0xD8) or 0x01) continue;

            if (stream.Read(lengthBytes) != 2) break;
            int segmentLength = BinaryPrimitives.ReadUInt16BigEndian(lengthBytes);
            if (segmentLength < 2) break;

            int payloadLength = segmentLength - 2;
            if (marker == 0xE1 && payloadLength >= JpegXmpHeader.Length)
            {
                if (stream.Read(headerBuffer, 0, headerBuffer.Length) != headerBuffer.Length) break;
                int xmpLength = payloadLength - headerBuffer.Length;
                if (headerBuffer.AsSpan().SequenceEqual(JpegXmpHeader))
                {
                    var xmpPayload = new byte[xmpLength];
                    stream.ReadExactly(xmpPayload);
                    return xmpPayload;
                }
                stream.Seek(xmpLength, SeekOrigin.Current);
            }
            else
            {
                stream.Seek(payloadLength, SeekOrigin.Current);
            }
        }

        return null;
    }

    private static void WriteJpegXmp(string sourcePath, string tempPath, Func<byte[]?, byte[]> transformXmp)
    {
        using var input = File.OpenRead(sourcePath);
        if (input.ReadByte() != 0xFF || input.ReadByte() != 0xD8)
        {
            throw new InvalidDataException("Not a valid JPEG file.");
        }

        byte[]? existingXmp = null;
        var preservedSegments = new List<(byte Marker, long Start, int Length)>();
        long tailOffset = input.Length;

        Span<byte> lengthBytes = stackalloc byte[2];
        byte[] headerBuffer = new byte[JpegXmpHeader.Length];

        while (input.Position < input.Length)
        {
            long segmentStart = input.Position;
            int prefix = input.ReadByte();
            if (prefix != 0xFF)
            {
                tailOffset = segmentStart;
                break;
            }

            int marker;
            do
            {
                marker = input.ReadByte();
            } while (marker == 0xFF);

            if (marker < 0 || marker == 0xDA || marker == 0xD9)
            {
                tailOffset = segmentStart;
                break;
            }

            if (marker is (>= 0xD0 and <= 0xD8) or 0x01)
            {
                preservedSegments.Add(((byte)marker, segmentStart, (int)(input.Position - segmentStart)));
                continue;
            }

            if (input.Read(lengthBytes) != 2)
            {
                tailOffset = segmentStart;
                break;
            }

            int segmentLength = BinaryPrimitives.ReadUInt16BigEndian(lengthBytes);
            if (segmentLength < 2)
            {
                tailOffset = segmentStart;
                break;
            }

            int payloadLength = segmentLength - 2;
            long segmentEnd = input.Position + payloadLength;
            if (segmentEnd > input.Length)
            {
                tailOffset = segmentStart;
                break;
            }

            bool isXmpSegment = false;
            if (marker == 0xE1 && payloadLength >= JpegXmpHeader.Length)
            {
                input.ReadExactly(headerBuffer);
                if (headerBuffer.AsSpan().SequenceEqual(JpegXmpHeader))
                {
                    isXmpSegment = true;
                    if (existingXmp is null)
                    {
                        existingXmp = new byte[payloadLength - JpegXmpHeader.Length];
                        input.ReadExactly(existingXmp);
                    }
                }
            }

            input.Position = segmentEnd;
            if (!isXmpSegment)
            {
                preservedSegments.Add(((byte)marker, segmentStart, (int)(segmentEnd - segmentStart)));
            }
        }

        byte[] newXmp = transformXmp(existingXmp);
        if (newXmp.Length > MaxJpegXmpPayloadBytes)
        {
            throw new NotSupportedException(
                "XMP metadata exceeds JPEG APP1 64 KB limit. Install exiftool.exe on PATH for extended XMP.");
        }

        using var output = File.Create(tempPath);
        output.Write([0xFF, 0xD8]);

        // JFIF APP0 (0xFFE0) must immediately follow SOI if present.
        int index = 0;
        while (index < preservedSegments.Count && preservedSegments[index].Marker == 0xE0)
        {
            CopySlice(input, output, preservedSegments[index].Start, preservedSegments[index].Length);
            index++;
        }

        // Write updated XMP APP1 segment.
        Span<byte> app1Header = stackalloc byte[4];
        app1Header[0] = 0xFF;
        app1Header[1] = 0xE1;
        BinaryPrimitives.WriteUInt16BigEndian(app1Header[2..4], (ushort)(2 + JpegXmpHeader.Length + newXmp.Length));
        output.Write(app1Header);
        output.Write(JpegXmpHeader);
        output.Write(newXmp);

        // Write all remaining non-XMP segments verbatim (preserving EXIF, ICC, Photoshop 8BIM, tables, etc.).
        for (; index < preservedSegments.Count; index++)
        {
            CopySlice(input, output, preservedSegments[index].Start, preservedSegments[index].Length);
        }

        // Copy Start-of-Scan (0xFFDA) through EOF untouched.
        input.Position = tailOffset;
        input.CopyTo(output);
    }

    private static void CopySlice(Stream source, Stream destination, long offset, int length)
    {
        source.Position = offset;
        byte[] buffer = new byte[Math.Min(length, 81920)];
        int remaining = length;
        while (remaining > 0)
        {
            int read = source.Read(buffer, 0, Math.Min(buffer.Length, remaining));
            if (read == 0) break;
            destination.Write(buffer, 0, read);
            remaining -= read;
        }
    }

    // ───────────────────────────── PNG (iTXt chunk) ─────────────────────────────

    private static byte[]? ReadPngXmp(string filePath)
    {
        using var stream = File.OpenRead(filePath);
        Span<byte> header = stackalloc byte[8];
        if (stream.Read(header) != 8 || !header.SequenceEqual(PngSignature)) return null;

        Span<byte> chunkHeader = stackalloc byte[8];
        while (stream.Read(chunkHeader) == 8)
        {
            uint length = BinaryPrimitives.ReadUInt32BigEndian(chunkHeader[..4]);
            string type = Encoding.ASCII.GetString(chunkHeader[4..8]);

            if (type == "iTXt" && length > PngXmpKeyword.Length + 4 && length < 16 * 1024 * 1024)
            {
                var data = new byte[length];
                stream.ReadExactly(data);
                stream.Seek(4, SeekOrigin.Current); // CRC

                if (data.AsSpan(0, PngXmpKeyword.Length).SequenceEqual(PngXmpKeyword))
                {
                    return ExtractPngItxtText(data);
                }
            }
            else
            {
                stream.Seek(length + 4L, SeekOrigin.Current);
                if (type == "IEND") break;
            }
        }

        return null;
    }

    private static byte[]? ExtractPngItxtText(byte[] data)
    {
        // Format: keyword\0 + compressionFlag(1) + compressionMethod(1) + languageTag\0 + translatedKeyword\0 + text
        int index = PngXmpKeyword.Length;
        if (index + 2 >= data.Length) return null;
        byte compressionFlag = data[index];
        if (compressionFlag != 0) return null; // uncompressed XMP is standard per spec
        index += 2;

        // Skip languageTag\0
        while (index < data.Length && data[index] != 0) index++;
        index++;
        // Skip translatedKeyword\0
        while (index < data.Length && data[index] != 0) index++;
        index++;

        if (index >= data.Length) return null;
        return data[index..];
    }

    private static void WritePngXmp(string sourcePath, string destPath, Func<byte[]?, byte[]> transformXmp)
    {
        byte[]? existingXmp = ReadPngXmp(sourcePath);
        byte[] newXmp = transformXmp(existingXmp);

        using var input = File.OpenRead(sourcePath);
        using var output = File.Create(destPath);

        Span<byte> signature = stackalloc byte[8];
        input.ReadExactly(signature);
        if (!signature.SequenceEqual(PngSignature))
        {
            throw new InvalidDataException("Invalid PNG signature.");
        }
        output.Write(signature);

        bool insertedXmp = false;
        Span<byte> chunkHeader = stackalloc byte[8];
        Span<byte> crcBytes = stackalloc byte[4];
        while (input.Read(chunkHeader) == 8)
        {
            uint length = BinaryPrimitives.ReadUInt32BigEndian(chunkHeader[..4]);
            string type = Encoding.ASCII.GetString(chunkHeader[4..8]);
            var payload = new byte[length];
            input.ReadExactly(payload);
            input.ReadExactly(crcBytes);

            // Drop existing XMP iTXt chunk
            if (type == "iTXt" && payload.Length >= PngXmpKeyword.Length &&
                payload.AsSpan(0, PngXmpKeyword.Length).SequenceEqual(PngXmpKeyword))
            {
                continue;
            }

            // Insert updated XMP iTXt chunk immediately before IEND
            if (type == "IEND" && !insertedXmp)
            {
                WritePngItxtXmpChunk(output, newXmp);
                insertedXmp = true;
            }

            output.Write(chunkHeader);
            output.Write(payload);
            output.Write(crcBytes);

            if (type == "IEND") break;
        }
    }

    private static void WritePngItxtXmpChunk(Stream output, byte[] xmpBytes)
    {
        // keyword\0 + compressionFlag(0) + compressionMethod(0) + lang(\0) + translated(\0) + xmpBytes
        var chunkData = new byte[PngXmpKeyword.Length + 4 + xmpBytes.Length];
        PngXmpKeyword.CopyTo(chunkData, 0);
        // 4 zero bytes already initialized
        xmpBytes.CopyTo(chunkData, PngXmpKeyword.Length + 4);

        byte[] typeBytes = Encoding.ASCII.GetBytes("iTXt");
        Span<byte> lengthBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(lengthBytes, (uint)chunkData.Length);

        uint crc = ComputeCrc32(typeBytes, chunkData);
        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc);

        output.Write(lengthBytes);
        output.Write(typeBytes);
        output.Write(chunkData);
        output.Write(crcBytes);
    }

    // ───────────────────────────── WebP (RIFF VP8X + XMP ) ─────────────────────────────

    private static byte[]? ReadWebpXmp(string filePath)
    {
        using var stream = File.OpenRead(filePath);
        Span<byte> riffHeader = stackalloc byte[12];
        if (stream.Read(riffHeader) != 12) return null;
        if (Encoding.ASCII.GetString(riffHeader[..4]) != "RIFF" ||
            Encoding.ASCII.GetString(riffHeader[8..12]) != "WEBP")
        {
            return null;
        }

        Span<byte> chunkHeader = stackalloc byte[8];
        while (stream.Read(chunkHeader) == 8)
        {
            string fourCc = Encoding.ASCII.GetString(chunkHeader[..4]);
            uint chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(chunkHeader[4..8]);
            long paddedSize = chunkSize + (chunkSize & 1);

            if (fourCc == "XMP " && chunkSize > 0 && chunkSize < 16 * 1024 * 1024)
            {
                var data = new byte[chunkSize];
                stream.ReadExactly(data);
                return data;
            }

            stream.Seek(paddedSize, SeekOrigin.Current);
        }

        return null;
    }

    private static void WriteWebpXmp(string sourcePath, string destPath, Func<byte[]?, byte[]> transformXmp)
    {
        var chunks = new List<(string FourCc, byte[] Data)>();
        byte[]? existingXmp = null;

        using (var input = File.OpenRead(sourcePath))
        {
            Span<byte> riffHeader = stackalloc byte[12];
            input.ReadExactly(riffHeader);
            if (Encoding.ASCII.GetString(riffHeader[..4]) != "RIFF" ||
                Encoding.ASCII.GetString(riffHeader[8..12]) != "WEBP")
            {
                throw new InvalidDataException("Invalid WebP RIFF header.");
            }

            Span<byte> chunkHeader = stackalloc byte[8];
            while (input.Read(chunkHeader) == 8)
            {
                string fourCc = Encoding.ASCII.GetString(chunkHeader[..4]);
                uint chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(chunkHeader[4..8]);
                var data = new byte[chunkSize];
                input.ReadExactly(data);
                if ((chunkSize & 1) == 1 && input.Position < input.Length)
                {
                    input.Seek(1, SeekOrigin.Current);
                }

                if (fourCc == "XMP ")
                {
                    existingXmp = data;
                }
                else
                {
                    chunks.Add((fourCc, data));
                }
            }
        }

        byte[] newXmp = transformXmp(existingXmp);

        // Ensure VP8X extended header chunk exists with XMP flag (bit 2 = 0x04) set
        int vp8xIndex = chunks.FindIndex(c => c.FourCc == "VP8X");
        if (vp8xIndex >= 0)
        {
            var vp8xData = chunks[vp8xIndex].Data;
            if (vp8xData.Length >= 10)
            {
                vp8xData[0] |= 0x04; // Set XMP metadata flag
            }
        }
        else
        {
            if (!TryExtractSimpleWebpDimensions(chunks, out int width, out int height))
            {
                throw new NotSupportedException("Unable to determine WebP canvas dimensions for VP8X header.");
            }

            var vp8xData = new byte[10];
            vp8xData[0] = 0x04; // XMP flag
            int widthMinusOne = Math.Max(0, width - 1);
            int heightMinusOne = Math.Max(0, height - 1);
            vp8xData[4] = (byte)(widthMinusOne & 0xFF);
            vp8xData[5] = (byte)((widthMinusOne >> 8) & 0xFF);
            vp8xData[6] = (byte)((widthMinusOne >> 16) & 0xFF);
            vp8xData[7] = (byte)(heightMinusOne & 0xFF);
            vp8xData[8] = (byte)((heightMinusOne >> 8) & 0xFF);
            vp8xData[9] = (byte)((heightMinusOne >> 16) & 0xFF);
            chunks.Insert(0, ("VP8X", vp8xData));
        }

        chunks.Add(("XMP ", newXmp));

        long payloadSize = 4; // "WEBP"
        foreach (var (_, data) in chunks)
        {
            payloadSize += 8 + data.Length + (data.Length & 1);
        }

        using var output = File.Create(destPath);
        output.Write(Encoding.ASCII.GetBytes("RIFF"));
        Span<byte> sizeBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(sizeBytes, (uint)payloadSize);
        output.Write(sizeBytes);
        output.Write(Encoding.ASCII.GetBytes("WEBP"));

        foreach (var (fourCc, data) in chunks)
        {
            output.Write(Encoding.ASCII.GetBytes(fourCc));
            BinaryPrimitives.WriteUInt32LittleEndian(sizeBytes, (uint)data.Length);
            output.Write(sizeBytes);
            output.Write(data);
            if ((data.Length & 1) == 1)
            {
                output.WriteByte(0);
            }
        }
    }

    private static bool TryExtractSimpleWebpDimensions(List<(string FourCc, byte[] Data)> chunks, out int width, out int height)
    {
        width = 0;
        height = 0;

        foreach (var (fourCc, data) in chunks)
        {
            if (fourCc == "VP8 " && data.Length >= 10 && data[3] == 0x9D && data[4] == 0x01 && data[5] == 0x2A)
            {
                width = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(6, 2)) & 0x3FFF;
                height = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(8, 2)) & 0x3FFF;
                return width > 0 && height > 0;
            }
            if (fourCc == "VP8L" && data.Length >= 5 && data[0] == 0x2F)
            {
                uint bits = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(1, 4));
                width = (int)(bits & 0x3FFF) + 1;
                height = (int)((bits >> 14) & 0x3FFF) + 1;
                return width > 0 && height > 0;
            }
        }

        return false;
    }

    // ───────────────────────────── ISO-BMFF / QuickTime (MP4 / MOV / HEIC / AVIF) ─────────────────────────────

    private static byte[]? ReadIsoBmffXmp(string filePath)
    {
        using var stream = File.OpenRead(filePath);
        long fileLength = stream.Length;
        Span<byte> header = stackalloc byte[8];
        Span<byte> extSizeBuf = stackalloc byte[8];
        Span<byte> uuidBuf = stackalloc byte[16];
        Span<byte> freeHeader = stackalloc byte[8];

        while (stream.Position + 8 <= fileLength)
        {
            long boxStart = stream.Position;
            stream.ReadExactly(header);
            uint size32 = BinaryPrimitives.ReadUInt32BigEndian(header[..4]);
            string boxType = Encoding.ASCII.GetString(header[4..8]);

            long boxSize = size32;
            long headerLen = 8;
            if (size32 == 1)
            {
                if (stream.Position + 8 > fileLength) break;
                stream.ReadExactly(extSizeBuf);
                boxSize = (long)BinaryPrimitives.ReadUInt64BigEndian(extSizeBuf);
                headerLen = 16;
            }
            else if (size32 == 0)
            {
                boxSize = fileLength - boxStart;
            }

            if (boxSize < headerLen || boxStart + boxSize > fileLength) break;

            if (boxType == "uuid" && boxSize >= headerLen + 16)
            {
                stream.ReadExactly(uuidBuf);
                if (uuidBuf.SequenceEqual(IsoBmffXmpUuid))
                {
                    long payloadLen = boxSize - headerLen - 16;
                    if (payloadLen > 0 && payloadLen < 16 * 1024 * 1024)
                    {
                        var data = new byte[payloadLen];
                        stream.ReadExactly(data);
                        return data;
                    }
                }
            }

            stream.Position = boxStart + boxSize;
        }

        return null;
    }

    /// <summary>
    /// Replaces the Adobe XMP <c>uuid</c> box of an MP4 / MOV / M4V without copying the file. Our own box sits at the very
    /// end, so it is overwritten there and the file is cut to the new length; if there is none yet (or someone else's sits
    /// in the middle) the new box is appended and the old one turned into a blank 'free' box of the same size, so no
    /// offset in the file moves. Nothing but the tail is ever written.
    /// </summary>
    private static void WriteIsoBmffXmpInPlace(string filePath, Func<byte[]?, byte[]> transformXmp)
    {
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        long fileLength = stream.Length;

        var xmpBoxes = new List<(long Start, long Size, long HeaderLength)>();
        byte[]? existingXmp = null;
        long lastBoxStart = -1, lastBoxSize = 0;
        bool lastBoxToEnd = false;

        Span<byte> header = stackalloc byte[16];
        Span<byte> uuid = stackalloc byte[16];
        long position = 0;
        while (position < fileLength)
        {
            if (fileLength - position < 8) throw new NotSupportedException("Unexpected bytes after the last box of this video.");

            stream.Position = position;
            stream.ReadExactly(header[..8]);
            uint size32 = BinaryPrimitives.ReadUInt32BigEndian(header);
            string boxType = Encoding.ASCII.GetString(header[4..8]);

            long boxSize = size32;
            long headerLength = 8;
            bool toEnd = false;
            if (size32 == 1)
            {
                if (fileLength - position < 16) throw new NotSupportedException("Truncated box header.");
                stream.ReadExactly(header[8..16]);
                boxSize = (long)BinaryPrimitives.ReadUInt64BigEndian(header[8..16]);
                headerLength = 16;
            }
            else if (size32 == 0)
            {
                boxSize = fileLength - position;
                toEnd = true;
            }

            if (boxSize < headerLength || position + boxSize > fileLength) throw new NotSupportedException("A box of this video runs past the end of the file.");

            if (boxType == "uuid" && !toEnd && boxSize >= headerLength + 16)
            {
                stream.ReadExactly(uuid);
                if (uuid.SequenceEqual(IsoBmffXmpUuid))
                {
                    xmpBoxes.Add((position, boxSize, headerLength));
                    long payloadLength = boxSize - headerLength - 16;
                    if (existingXmp is null && payloadLength > 0 && payloadLength < 16 * 1024 * 1024)
                    {
                        existingXmp = new byte[payloadLength];
                        stream.ReadExactly(existingXmp);
                    }
                }
            }

            lastBoxStart = position;
            lastBoxSize = boxSize;
            lastBoxToEnd = toEnd;
            position += boxSize;
        }

        byte[] newXmp = transformXmp(existingXmp);
        long newBoxSize = 8 + 16 + newXmp.Length;
        if (newBoxSize > uint.MaxValue) throw new NotSupportedException("XMP packet too large.");
        var newBox = new byte[newBoxSize];
        BinaryPrimitives.WriteUInt32BigEndian(newBox, (uint)newBoxSize);
        "uuid"u8.CopyTo(newBox.AsSpan(4, 4));
        IsoBmffXmpUuid.CopyTo(newBox.AsSpan(8, 16));
        newXmp.CopyTo(newBox.AsSpan(24));

        // The one at the very end is overwritten below; any other becomes a blank 'free' box (it stays the same size).
        bool replaceLast = xmpBoxes.Count > 0 && xmpBoxes[^1].Start + xmpBoxes[^1].Size == fileLength;
        foreach (var (start, size, headerLength) in xmpBoxes)
        {
            if (replaceLast && start == xmpBoxes[^1].Start) continue;
            stream.Position = start + 4;
            stream.Write("free"u8);
            stream.Position = start + headerLength;
            stream.Write(new byte[size - headerLength]);
        }

        if (replaceLast)
        {
            // Overwrite our own box at the end, then cut off whatever is left of a longer old one.
            stream.Position = xmpBoxes[^1].Start;
            stream.Write(newBox);
            stream.SetLength(stream.Position);
            return;
        }

        if (lastBoxToEnd)
        {
            // "Runs to the end of the file" would swallow the new box: give that last box its real size first.
            if (lastBoxSize > uint.MaxValue) throw new NotSupportedException("Last box too large to resize.");
            stream.Position = lastBoxStart;
            Span<byte> sizeBytes = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(sizeBytes, (uint)lastBoxSize);
            stream.Write(sizeBytes);
        }

        stream.Position = fileLength;
        stream.Write(newBox);
    }

    // ───────────────────────────── CRC32 & Shell Notify ─────────────────────────────

    private static uint[] BuildCrc32Table()
    {
        var table = new uint[256];
        for (uint index = 0; index < 256; index++)
        {
            uint crc = index;
            for (int bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) != 0 ? (0xEDB88320U ^ (crc >> 1)) : (crc >> 1);
            }
            table[index] = crc;
        }
        return table;
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> chunkType, ReadOnlySpan<byte> chunkData)
    {
        uint crc = 0xFFFFFFFFU;
        foreach (byte value in chunkType)
        {
            crc = Crc32Table[(crc ^ value) & 0xFF] ^ (crc >> 8);
        }
        foreach (byte value in chunkData)
        {
            crc = Crc32Table[(crc ^ value) & 0xFF] ^ (crc >> 8);
        }
        return crc ^ 0xFFFFFFFFU;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern void SHChangeNotify(int wEventId, uint uFlags, string dwItem1, IntPtr dwItem2);
}
