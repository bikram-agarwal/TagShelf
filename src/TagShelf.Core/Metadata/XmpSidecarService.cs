using System.Text;
using System.Xml.Linq;
using TagShelf.Core.Models;

namespace TagShelf.Core.Metadata;

/// <summary>
/// Metadata fields explicitly present in an XMP sidecar file.
/// <see cref="HasTags"/> and <see cref="HasRating"/> distinguish an explicitly cleared field
/// (e.g. empty <c>dc:subject</c> or <c>xmp:Rating="0"</c>) from a field omitted from the sidecar,
/// so cleared values override embedded metadata instead of resurrecting stale embedded values.
/// </summary>
public readonly record struct SidecarMetadata(
    bool HasTags,
    string[] Tags,
    bool HasRating,
    int Rating);

/// <summary>Size and last-write timestamp of a media file's active XMP sidecar (0, 0 when none exists).</summary>
public readonly record struct SidecarStamp(long SizeBytes, long LastWriteTicks);

/// <summary>
/// Reads, writes, and resolves XMP sidecar files (<c>filename.ext.xmp</c> and <c>filename.xmp</c>)
/// while preserving all unmanaged XMP namespaces and fields.
/// </summary>
public static class XmpSidecarService
{
    public const string SidecarExtension = ".xmp";

    private static readonly XNamespace XNs = "adobe:ns:meta/";
    private static readonly XNamespace RdfNs = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";
    private static readonly XNamespace DcNs = "http://purl.org/dc/elements/1.1/";
    private static readonly XNamespace XmpNs = "http://ns.adobe.com/xap/1.0/";
    private static readonly XNamespace MicrosoftPhotoNs = "http://ns.microsoft.com/photo/1.0/";

    public static bool IsSidecarPath(string path) =>
        !string.IsNullOrWhiteSpace(path) &&
        Path.GetExtension(path).Equals(SidecarExtension, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Returns candidate sidecar paths in deterministic precedence order:
    /// 1) <c>photo.jpg.xmp</c> (extension-inclusive: digiKam / Immich / Darktable / ExifTool)
    /// 2) <c>photo.xmp</c> (extension-replaced: Adobe Lightroom / Bridge)
    /// </summary>
    public static IReadOnlyList<string> GetCandidateSidecarPaths(string mediaFilePath)
    {
        if (string.IsNullOrWhiteSpace(mediaFilePath)) return [];

        string extensionInclusive = mediaFilePath + SidecarExtension;
        string extensionReplaced = Path.ChangeExtension(mediaFilePath, SidecarExtension);

        if (string.Equals(extensionInclusive, extensionReplaced, StringComparison.OrdinalIgnoreCase))
        {
            return [extensionInclusive];
        }

        return [extensionInclusive, extensionReplaced];
    }

    /// <summary>
    /// Finds the active existing sidecar for <paramref name="mediaFilePath"/> using deterministic precedence
    /// (<c>photo.jpg.xmp</c> before <c>photo.xmp</c>). Returns null when neither exists.
    /// </summary>
    public static string? FindExistingSidecarPath(string mediaFilePath)
    {
        foreach (string candidate in GetCandidateSidecarPaths(mediaFilePath))
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }
        return null;
    }

    /// <summary>
    /// Picks the sidecar path to write to: updates an existing sidecar if present (preserving the user's naming
    /// convention), otherwise creates <c>filename.ext.xmp</c> so same-stem pairs (e.g. Live Photo JPG + MOV) never collide.
    /// </summary>
    public static string GetTargetSidecarPathForWrite(string mediaFilePath) =>
        FindExistingSidecarPath(mediaFilePath) ?? (mediaFilePath + SidecarExtension);

    /// <summary>
    /// Returns the size and last-write timestamp of the active sidecar for <paramref name="mediaFilePath"/>,
    /// or <c>(0, 0)</c> when no sidecar exists.
    /// </summary>
    public static SidecarStamp GetSidecarStamp(string mediaFilePath)
    {
        string? sidecarPath = FindExistingSidecarPath(mediaFilePath);
        if (sidecarPath is null) return default;

        try
        {
            var info = new FileInfo(sidecarPath);
            return info.Exists ? new SidecarStamp(info.Length, info.LastWriteTimeUtc.Ticks) : default;
        }
        catch
        {
            return default;
        }
    }

    /// <summary>
    /// Resolves all existing supported media files in the same folder that pair with <paramref name="sidecarPath"/>.
    /// Handles both <c>photo.jpg.xmp</c> (exact match) and <c>photo.xmp</c> (stem match).
    /// </summary>
    public static IReadOnlyList<string> FindPairedMediaPathsForSidecar(string sidecarPath)
    {
        if (!IsSidecarPath(sidecarPath)) return [];

        string? directory = Path.GetDirectoryName(sidecarPath);
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory)) return [];

        string withoutXmp = sidecarPath[..^SidecarExtension.Length];
        string innerExt = Path.GetExtension(withoutXmp);

        // Case 1: photo.jpg.xmp -> paired directly with photo.jpg
        if (!string.IsNullOrEmpty(innerExt) && SupportedMediaFormats.IsSupported(innerExt))
        {
            return File.Exists(withoutXmp) ? [withoutXmp] : [];
        }

        // Case 2: photo.xmp -> paired with any supported media file sharing the same stem in that folder
        string stem = Path.GetFileName(withoutXmp);
        if (string.IsNullOrEmpty(stem)) return [];

        var matches = new List<string>();
        try
        {
            foreach (string candidate in Directory.EnumerateFiles(directory, stem + ".*"))
            {
                if (IsSidecarPath(candidate)) continue;
                if (!SupportedMediaFormats.IsSupported(Path.GetExtension(candidate))) continue;

                string candidateStem = Path.GetFileNameWithoutExtension(candidate);
                if (string.Equals(candidateStem, stem, StringComparison.OrdinalIgnoreCase))
                {
                    matches.Add(candidate);
                }
            }
        }
        catch
        {
            // Folder may have vanished or become inaccessible.
        }

        return matches;
    }

    /// <summary>
    /// Returns true if another supported media file in the same folder shares the stem of <paramref name="mediaFilePath"/>
    /// (e.g. <c>IMG_001.MOV</c> alongside <c>IMG_001.JPG</c>). Used before moving/deleting a shared <c>IMG_001.xmp</c>.
    /// </summary>
    public static bool HasSiblingMediaWithSameStem(string mediaFilePath)
    {
        string? directory = Path.GetDirectoryName(mediaFilePath);
        string stem = Path.GetFileNameWithoutExtension(mediaFilePath);
        if (string.IsNullOrEmpty(directory) || string.IsNullOrEmpty(stem) || !Directory.Exists(directory))
        {
            return false;
        }

        try
        {
            foreach (string candidate in Directory.EnumerateFiles(directory, stem + ".*"))
            {
                if (string.Equals(candidate, mediaFilePath, StringComparison.OrdinalIgnoreCase)) continue;
                if (IsSidecarPath(candidate)) continue;
                if (!SupportedMediaFormats.IsSupported(Path.GetExtension(candidate))) continue;
                if (string.Equals(Path.GetFileNameWithoutExtension(candidate), stem, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        catch
        {
            return false;
        }

        return false;
    }

    /// <summary>
    /// Reads tags and rating from the active XMP sidecar for <paramref name="mediaFilePath"/>, if one exists.
    /// </summary>
    public static bool TryReadSidecar(string mediaFilePath, out SidecarMetadata sidecar)
    {
        sidecar = default;
        string? sidecarPath = FindExistingSidecarPath(mediaFilePath);
        if (sidecarPath is null) return false;

        try
        {
            byte[] bytes = File.ReadAllBytes(sidecarPath);
            return TryParseXmpSidecar(bytes, out sidecar);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Parses raw XMP XML bytes and reports which fields are explicitly present in the sidecar.
    /// </summary>
    public static bool TryParseXmpSidecar(byte[] xmpBytes, out SidecarMetadata sidecar)
    {
        sidecar = default;
        var doc = TryParseXmpDocument(xmpBytes);
        if (doc is null) return false;

        var descriptions = doc.Descendants(RdfNs + "Description").ToList();
        bool hasDcSubject = false;
        bool hasMsKeywords = false;
        var dcTags = new List<string>();
        var msTags = new List<string>();

        bool hasRating = false;
        int rating = 0;

        foreach (var description in descriptions)
        {
            var subjectElements = description.Elements(DcNs + "subject").ToList();
            if (subjectElements.Count > 0)
            {
                hasDcSubject = true;
                foreach (var listItem in subjectElements.Descendants(RdfNs + "li"))
                {
                    if (!string.IsNullOrWhiteSpace(listItem.Value))
                    {
                        dcTags.Add(listItem.Value.Trim());
                    }
                }
            }

            var msKeywordElements = description.Elements(MicrosoftPhotoNs + "LastKeywordXMP").ToList();
            if (msKeywordElements.Count > 0)
            {
                hasMsKeywords = true;
                foreach (var listItem in msKeywordElements.Descendants(RdfNs + "li"))
                {
                    if (!string.IsNullOrWhiteSpace(listItem.Value))
                    {
                        msTags.Add(listItem.Value.Trim());
                    }
                }
            }

            if (!hasRating)
            {
                string? xmpRatingText = description.Attribute(XmpNs + "Rating")?.Value
                    ?? description.Element(XmpNs + "Rating")?.Value;
                if (xmpRatingText is not null && int.TryParse(xmpRatingText.Trim(), out int parsedStars))
                {
                    hasRating = true;
                    rating = Math.Clamp(parsedStars, 0, 5);
                }
                else
                {
                    string? msRatingText = description.Attribute(MicrosoftPhotoNs + "Rating")?.Value
                        ?? description.Element(MicrosoftPhotoNs + "Rating")?.Value;
                    if (msRatingText is not null && int.TryParse(msRatingText.Trim(), out int msRating))
                    {
                        hasRating = true;
                        rating = msRating <= 0
                            ? 0
                            : msRating switch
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

        bool hasTags = hasDcSubject || hasMsKeywords;
        string[] tags = hasDcSubject
            ? WindowsPropertyMetadataService.NormalizeTags(dcTags)
            : WindowsPropertyMetadataService.NormalizeTags(msTags);

        sidecar = new SidecarMetadata(hasTags, tags, hasRating, rating);
        return hasTags || hasRating;
    }

    public static string WriteTags(string mediaFilePath, IReadOnlyList<string> tags)
    {
        var normalized = WindowsPropertyMetadataService.NormalizeTags(tags);
        return UpdateSidecarFile(mediaFilePath, existingBytes =>
            BuildUpdatedSidecarPacket(existingBytes, updateTags: true, tags: normalized, updateRating: false, rating: 0));
    }

    public static string WriteRating(string mediaFilePath, int rating)
    {
        int clamped = Math.Clamp(rating, 0, 5);
        return UpdateSidecarFile(mediaFilePath, existingBytes =>
            BuildUpdatedSidecarPacket(existingBytes, updateTags: false, tags: [], updateRating: true, rating: clamped));
    }

    private static string UpdateSidecarFile(string mediaFilePath, Func<byte[]?, byte[]> transform)
    {
        string sidecarPath = GetTargetSidecarPathForWrite(mediaFilePath);
        byte[]? existingBytes = File.Exists(sidecarPath) ? File.ReadAllBytes(sidecarPath) : null;
        byte[] updatedBytes = transform(existingBytes);

        string tempPath = sidecarPath + ".tagshelf.tmp";
        try
        {
            File.WriteAllBytes(tempPath, updatedBytes);
            File.Move(tempPath, sidecarPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { /* ignore cleanup error */ }
            }
        }

        return sidecarPath;
    }

    private static byte[] BuildUpdatedSidecarPacket(
        byte[]? existingXmpBytes,
        bool updateTags,
        string[] tags,
        bool updateRating,
        int rating)
    {
        XDocument doc = (existingXmpBytes is not null ? TryParseXmpDocument(existingXmpBytes) : null)
            ?? CreateEmptyXmpDocument();

        var root = doc.Root ?? CreateEmptyXmpDocument().Root!;
        var rdf = root.Name == RdfNs + "RDF"
            ? root
            : root.Element(RdfNs + "RDF");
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
            foreach (var existingDesc in rdf.Elements(RdfNs + "Description"))
            {
                existingDesc.Elements(DcNs + "subject").Remove();
                existingDesc.Elements(MicrosoftPhotoNs + "LastKeywordXMP").Remove();
            }

            // Always write dc:subject (even as an empty rdf:Bag when clearing tags) so sidecar-first reading
            // distinguishes "explicitly cleared" from "not defined in sidecar".
            var subjectBag = new XElement(RdfNs + "Bag", tags.Select(tag => new XElement(RdfNs + "li", tag)));
            description.Add(new XElement(DcNs + "subject", subjectBag));

            if (tags.Length > 0)
            {
                var msBag = new XElement(RdfNs + "Bag", tags.Select(tag => new XElement(RdfNs + "li", tag)));
                description.Add(new XElement(MicrosoftPhotoNs + "LastKeywordXMP", msBag));
            }
        }

        if (updateRating)
        {
            foreach (var existingDesc in rdf.Elements(RdfNs + "Description"))
            {
                existingDesc.Attribute(XmpNs + "Rating")?.Remove();
                existingDesc.Elements(XmpNs + "Rating").Remove();
                existingDesc.Attribute(MicrosoftPhotoNs + "Rating")?.Remove();
                existingDesc.Elements(MicrosoftPhotoNs + "Rating").Remove();
            }

            // Always write xmp:Rating (including "0" when cleared) so sidecar-first reading does not
            // fall back to a stale embedded rating.
            description.SetAttributeValue(XmpNs + "Rating", rating);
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
                description.SetAttributeValue(MicrosoftPhotoNs + "Rating", msPercent);
            }
        }

        string xmlBody = doc.ToString(SaveOptions.None);
        string packet = $"<?xpacket begin=\"\uFEFF\" id=\"W5M0MpCehiHzreSzNTczkc9d\"?>\n{xmlBody}\n<?xpacket end=\"w\"?>\n";
        return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(packet);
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
            string text = Encoding.UTF8.GetString(xmpBytes).Trim('\0', '\uFEFF', ' ', '\t', '\r', '\n');
            int start = text.IndexOf("<x:xmpmeta", StringComparison.Ordinal);
            if (start < 0) start = text.IndexOf("<rdf:RDF", StringComparison.Ordinal);
            if (start < 0) return null;

            string endTag = text.AsSpan(start).StartsWith("<x:xmpmeta", StringComparison.Ordinal)
                ? "</x:xmpmeta>"
                : "</rdf:RDF>";
            int end = text.LastIndexOf(endTag, StringComparison.Ordinal);
            if (end < start) return null;

            string xml = text.Substring(start, end - start + endTag.Length);
            return XDocument.Parse(xml, LoadOptions.PreserveWhitespace);
        }
        catch
        {
            return null;
        }
    }
}
