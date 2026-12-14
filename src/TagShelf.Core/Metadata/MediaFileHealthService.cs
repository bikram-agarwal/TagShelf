using TagShelf.Core.Storage;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using TagShelf.Core.Models;
using TagShelf.Core.Resources;

namespace TagShelf.Core.Metadata;

/// <summary>
/// Fast, header-only health checks for media files that Windows Explorer / WIC cannot tag cleanly
/// (fragmented MP4s, mismatched container extensions, and multi-root JPEG XMP packets), plus
/// lossless FFmpeg remuxing for fragmented MP4s.
/// </summary>
public static class MediaFileHealthService
{
    private static readonly byte[] JpegXmpHeader = Encoding.ASCII.GetBytes("http://ns.adobe.com/xap/1.0/\0");
    private static readonly byte[] EbmlMagic = [0x1A, 0x45, 0xDF, 0xA3];

    public static (MediaFileIssue Issue, string? Detail) Inspect(string filePath, bool isCloudOnly)
    {
        if (isCloudOnly || string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return (MediaFileIssue.None, null);
        }

        string ext = Path.GetExtension(filePath).ToLowerInvariant();
        try
        {
            return ext switch
            {
                ".mp4" or ".m4v" or ".mov" => InspectIsoBmffVideo(filePath, ext),
                ".webm" or ".mkv" => DescribeEbmlExtension(ReadEbmlExtension(filePath), ext),
                ".jpg" or ".jpeg" => InspectJpegXmp(filePath),
                _ => (MediaFileIssue.None, null)
            };
        }
        catch
        {
            return (MediaFileIssue.None, null);
        }
    }

    private static (MediaFileIssue Issue, string? Detail) InspectIsoBmffVideo(string filePath, string ext)
    {
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        long fileLength = stream.Length;
        if (fileLength < 12) return (MediaFileIssue.None, null);

        Span<byte> header = stackalloc byte[16];
        stream.ReadExactly(header[..8]);

        if (header[..4].SequenceEqual(EbmlMagic))
        {
            stream.Position = EbmlMagic.Length;
            return DescribeEbmlExtension(ReadEbmlExtension(stream), ext);
        }

        // Walk top-level ISO-BMFF boxes (seeking past mdat so even multi-GB videos finish in <1ms).
        long position = 0;
        int boxesChecked = 0;
        while (position + 8 <= fileLength && boxesChecked < 64)
        {
            boxesChecked++;
            stream.Position = position;
            stream.ReadExactly(header[..8]);
            uint size32 = BinaryPrimitives.ReadUInt32BigEndian(header[..4]);
            string boxType = Encoding.ASCII.GetString(header[4..8]);

            long boxSize = size32;
            long headerLength = 8;
            if (size32 == 1)
            {
                if (position + 16 > fileLength) break;
                stream.ReadExactly(header[8..16]);
                boxSize = (long)BinaryPrimitives.ReadUInt64BigEndian(header[8..16]);
                headerLength = 16;
            }
            else if (size32 == 0)
            {
                boxSize = fileLength - position;
            }

            if (boxSize < headerLength || position + boxSize > fileLength) break;

            if (boxType == "moof")
            {
                return (MediaFileIssue.FragmentedMp4,
                    Strings.FileIssueFragmentedMp4Detail);
            }

            if (boxType == "moov" && ContainsChildBox(stream, position + headerLength, position + boxSize, "mvex"))
            {
                return (MediaFileIssue.FragmentedMp4,
                    Strings.FileIssueFragmentedMp4Detail);
            }

            position += boxSize;
        }

        return (MediaFileIssue.None, null);
    }

    private static (MediaFileIssue Issue, string? Detail) DescribeEbmlExtension(string? detected, string original)
        => detected is not null && !string.Equals(detected, original, StringComparison.OrdinalIgnoreCase)
            ? (MediaFileIssue.WrongExtension, Strings.Format(Strings.FileIssueWrongExtensionDetailFormat, original, detected))
            : (MediaFileIssue.None, null);

    private static string? ReadEbmlExtension(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        Span<byte> magic = stackalloc byte[4];
        if (stream.Length < magic.Length) return null;
        stream.ReadExactly(magic);
        return magic.SequenceEqual(EbmlMagic) ? ReadEbmlExtension(stream) : null;
    }

    // The stream starts just after the EBML header ID. Inspect only the bounded header, never the media payload.
    private static string? ReadEbmlExtension(Stream stream)
    {
        const int maxHeaderSize = 64 * 1024;
        const long docTypeId = 0x4282;
        long size = ReadEbmlInteger(stream, stream.Length, keepMarker: false);
        if (size <= 0 || size > maxHeaderSize || size > stream.Length - stream.Position) return null;
        long end = stream.Position + size;
        while (stream.Position < end)
        {
            long id = ReadEbmlInteger(stream, end, keepMarker: true);
            long length = ReadEbmlInteger(stream, end, keepMarker: false);
            if (id < 0 || length < 0 || length > end - stream.Position) return null;

            if (id == docTypeId)
            {
                if (length is < 1 or > 32) return null;
                Span<byte> data = stackalloc byte[(int)length];
                stream.ReadExactly(data);
                return Encoding.ASCII.GetString(data).TrimEnd('\0') switch
                {
                    "matroska" => ".mkv",
                    "webm" => ".webm",
                    _ => null
                };
            }
            stream.Position += length;
        }
        return null;
    }

    private static long ReadEbmlInteger(Stream stream, long end, bool keepMarker)
    {
        if (stream.Position >= end) return -1;
        int first = stream.ReadByte();
        if (first <= 0) return -1;
        int width = 1;
        int marker = 0x80;
        while ((first & marker) == 0)
        {
            width++;
            marker >>= 1;
        }
        if ((keepMarker && width > 4) || width - 1 > end - stream.Position) return -1;

        long value = keepMarker ? first : first & (marker - 1);
        for (int index = 1; index < width; index++)
        {
            int next = stream.ReadByte();
            if (next < 0) return -1;
            value = (value << 8) | (byte)next;
        }
        return !keepMarker && value == (1L << (7 * width)) - 1 ? -1 : value;
    }

    private static bool ContainsChildBox(Stream stream, long start, long end, string targetFourCc)
    {
        Span<byte> header = stackalloc byte[16];
        long position = start;
        int count = 0;
        while (position + 8 <= end && count < 64)
        {
            count++;
            stream.Position = position;
            stream.ReadExactly(header[..8]);
            uint size32 = BinaryPrimitives.ReadUInt32BigEndian(header[..4]);
            string boxType = Encoding.ASCII.GetString(header[4..8]);

            long boxSize = size32;
            long headerLength = 8;
            if (size32 == 1)
            {
                if (position + 16 > end) break;
                stream.ReadExactly(header[8..16]);
                boxSize = (long)BinaryPrimitives.ReadUInt64BigEndian(header[8..16]);
                headerLength = 16;
            }
            else if (size32 == 0)
            {
                boxSize = end - position;
            }

            if (boxSize < headerLength || position + boxSize > end) break;
            if (boxType == targetFourCc) return true;
            position += boxSize;
        }

        return false;
    }

    private static (MediaFileIssue Issue, string? Detail) InspectJpegXmp(string filePath)
    {
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (stream.Length < 4) return (MediaFileIssue.None, null);

        if (stream.ReadByte() != 0xFF || stream.ReadByte() != 0xD8)
        {
            return (MediaFileIssue.None, null);
        }

        Span<byte> lengthBytes = stackalloc byte[2];
        byte[] headerBuffer = new byte[JpegXmpHeader.Length];

        while (stream.Position < stream.Length)
        {
            int prefix = stream.ReadByte();
            if (prefix != 0xFF) break;

            int marker;
            do
            {
                marker = stream.ReadByte();
            } while (marker == 0xFF);

            if (marker < 0 || marker == 0xDA || marker == 0xD9) break;
            if (marker == 0xD8 || (marker >= 0xD0 && marker <= 0xD7)) continue;

            if (stream.Read(lengthBytes) < 2) break;
            int segmentLength = BinaryPrimitives.ReadUInt16BigEndian(lengthBytes);
            int payloadLength = segmentLength - 2;
            if (payloadLength < 0 || stream.Position + payloadLength > stream.Length) break;

            if (marker == 0xE1 && payloadLength >= JpegXmpHeader.Length)
            {
                stream.ReadExactly(headerBuffer);
                if (headerBuffer.AsSpan().SequenceEqual(JpegXmpHeader))
                {
                    int xmpLength = payloadLength - JpegXmpHeader.Length;
                    var xmpBytes = new byte[xmpLength];
                    stream.ReadExactly(xmpBytes);
                    string text = Encoding.UTF8.GetString(xmpBytes);
                    int firstIdx = text.IndexOf("<x:xmpmeta", StringComparison.OrdinalIgnoreCase);
                    if (firstIdx >= 0 && text.IndexOf("<x:xmpmeta", firstIdx + 10, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        return (MediaFileIssue.MalformedJpegXmp,
                            Strings.FileIssueMalformedJpegXmpDetail);
                    }

                    return (MediaFileIssue.None, null);
                }

                stream.Seek(payloadLength - JpegXmpHeader.Length, SeekOrigin.Current);
            }
            else
            {
                stream.Seek(payloadLength, SeekOrigin.Current);
            }
        }

        return (MediaFileIssue.None, null);
    }

    public static string? FindFfmpegPath()
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                string candidate = Path.Combine(dir.Trim(), "ffmpeg.exe");
                if (File.Exists(candidate)) return candidate;
            }
            catch
            {
                // Ignore malformed PATH entries.
            }
        }

        return null;
    }

    /// <summary>
    /// Losslessly remuxes a fragmented MP4 into a standard fast-start MP4 using FFmpeg (-c copy),
    /// preserving creation/modified timestamps.
    /// </summary>
    public static async Task RemuxFragmentedMp4Async(
        string filePath,
        bool preserveDateModified,
        CancellationToken cancellationToken = default,
        Action<string>? prepareReplacement = null)
    {
        string ffmpegPath = FindFfmpegPath()
            ?? throw new InvalidOperationException(Strings.FfmpegNotFoundError);
        string ffprobePath = Path.Combine(Path.GetDirectoryName(ffmpegPath)!, "ffprobe.exe");
        if (!File.Exists(ffprobePath))
        {
            throw new InvalidOperationException("Install ffprobe.exe alongside ffmpeg.exe to verify the repaired file before replacing the original.");
        }

        var originalVersion = FileVersion.Capture(filePath);
        DateTime originalCreationUtc = File.GetCreationTimeUtc(filePath);
        DateTime originalWriteUtc = File.GetLastWriteTimeUtc(filePath);
        string directory = Path.GetDirectoryName(filePath) ?? string.Empty;
        string tempPath = Path.Combine(directory, $".tagshelf_remux_{Guid.NewGuid():N}{Path.GetExtension(filePath)}");

        try
        {
            string originalStreams = await ProbeStreamsAsync(ffprobePath, filePath, cancellationToken).ConfigureAwait(false);
            await RunMediaToolAsync(ffmpegPath,
                ["-nostdin", "-n", "-i", filePath, "-map", "0", "-map_metadata", "0", "-map_chapters", "0",
                 "-c", "copy", "-movflags", "+faststart", tempPath],
                cancellationToken).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();
            prepareReplacement?.Invoke(tempPath);
            string repairedStreams = await ProbeStreamsAsync(ffprobePath, tempPath, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(originalStreams, repairedStreams, StringComparison.Ordinal) ||
                Inspect(tempPath, isCloudOnly: false).Issue != MediaFileIssue.None)
            {
                throw new IOException("The repaired video did not preserve all streams or is still fragmented.");
            }

            File.SetCreationTimeUtc(tempPath, originalCreationUtc);
            if (preserveDateModified) File.SetLastWriteTimeUtc(tempPath, originalWriteUtc);
            cancellationToken.ThrowIfCancellationRequested();
            if (FileVersion.Capture(filePath) != originalVersion)
            {
                throw new IOException("The original video changed during repair. Run the repair again.");
            }
            File.Replace(tempPath, filePath, null);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { }
            }
        }
    }

    private static async Task<string> ProbeStreamsAsync(string executable, string path, CancellationToken cancellationToken)
    {
        string streams = await RunMediaToolAsync(executable,
            ["-v", "error", "-show_entries", "stream=index,codec_name,codec_type", "-of", "compact=p=0", path],
            cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(streams)) throw new IOException("No streams could be verified in the video.");
        return streams.Trim();
    }

    private static async Task<string> RunMediaToolAsync(
        string executable, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };
        foreach (string argument in arguments) startInfo.ArgumentList.Add(argument);

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException(Strings.FfmpegStartFailedError);
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { /* Already exited. */ }
            await process.WaitForExitAsync().ConfigureAwait(false);
            throw;
        }

        string stderr = await errors.ConfigureAwait(false);
        if (process.ExitCode != 0)
        {
            string detail = string.IsNullOrWhiteSpace(stderr)
                ? Strings.Format(Strings.FfmpegExitCodeFormat, process.ExitCode)
                : stderr.Trim().Split('\n')[^1].Trim();
            throw new IOException(Strings.Format(Strings.FfmpegRemuxFailedFormat, detail));
        }
        return await output.ConfigureAwait(false);
    }

    /// <summary>
    /// Rewrites a JPEG with multiple concatenated XMP packets into a single clean XMP packet,
    /// preserving existing tags and metadata.
    /// </summary>
    public static void RepairMalformedJpegXmp(string filePath, bool preserveDateModified)
    {
        var nativeXmp = new NativeXmpMetadataService();
        nativeXmp.TryReadXmpMetadata(filePath, out var existingTags, out _);
        nativeXmp.WriteTags(filePath, existingTags, preserveDateModified);
    }

    /// <summary>Renames an EBML video using its declared document type.</summary>
    public static string RenameWrongExtension(string filePath, Action<string>? beforeMove = null)
    {
        string extension = ReadEbmlExtension(filePath)
            ?? throw new IOException(Strings.FileIssueUnknownContainer);
        if (string.Equals(extension, Path.GetExtension(filePath), StringComparison.OrdinalIgnoreCase))
            return filePath;

        string directory = Path.GetDirectoryName(filePath) ?? string.Empty;
        string stem = Path.GetFileNameWithoutExtension(filePath);
        string candidate = Path.Combine(directory, stem + extension);
        int suffix = 1;
        while (File.Exists(candidate) || Directory.Exists(candidate))
        {
            candidate = Path.Combine(directory, $"{stem} ({suffix++}){extension}");
        }

        beforeMove?.Invoke(candidate);
        File.Move(filePath, candidate);
        return candidate;
    }
}
