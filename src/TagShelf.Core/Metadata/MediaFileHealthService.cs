using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using TagShelf.Core.Models;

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
            return (MediaFileIssue.WrongExtension,
                $"This file is a WebM/Matroska video saved with a '{ext}' extension.");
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
                    "Fragmented MP4 (DASH/fMP4) - Windows Explorer cannot read or edit its tags.");
            }

            if (boxType == "moov" && ContainsChildBox(stream, position + headerLength, position + boxSize, "mvex"))
            {
                return (MediaFileIssue.FragmentedMp4,
                    "Fragmented MP4 (DASH/fMP4) - Windows Explorer cannot read or edit its tags.");
            }

            position += boxSize;
        }

        return (MediaFileIssue.None, null);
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
                            "Malformed XMP metadata (multiple root packets) - TagShelf will repair it when saving tags.");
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
        CancellationToken cancellationToken = default)
    {
        string ffmpegPath = FindFfmpegPath()
            ?? throw new InvalidOperationException("ffmpeg.exe was not found on PATH.");

        DateTime originalCreationUtc = File.GetCreationTimeUtc(filePath);
        DateTime originalWriteUtc = File.GetLastWriteTimeUtc(filePath);

        string directory = Path.GetDirectoryName(filePath) ?? string.Empty;
        string ext = Path.GetExtension(filePath);
        string tempPath = Path.Combine(directory, $".tagshelf_remux_{Guid.NewGuid():N}{ext}");

        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = ffmpegPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            };
            startInfo.ArgumentList.Add("-y");
            startInfo.ArgumentList.Add("-i");
            startInfo.ArgumentList.Add(filePath);
            startInfo.ArgumentList.Add("-c");
            startInfo.ArgumentList.Add("copy");
            startInfo.ArgumentList.Add("-movflags");
            startInfo.ArgumentList.Add("+faststart");
            startInfo.ArgumentList.Add(tempPath);

            using var process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("Failed to start ffmpeg.exe.");

            Task<string> stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            string stderr = await stderrTask.ConfigureAwait(false);

            if (process.ExitCode != 0 || !File.Exists(tempPath) || new FileInfo(tempPath).Length == 0)
            {
                string detail = string.IsNullOrWhiteSpace(stderr)
                    ? $"ffmpeg exited with code {process.ExitCode}."
                    : stderr.Trim().Split('\n')[^1].Trim();
                throw new InvalidOperationException($"FFmpeg remux failed: {detail}");
            }

            File.Move(tempPath, filePath, overwrite: true);

            try
            {
                File.SetCreationTimeUtc(filePath, originalCreationUtc);
                if (preserveDateModified)
                {
                    File.SetLastWriteTimeUtc(filePath, originalWriteUtc);
                }
            }
            catch
            {
                // Non-fatal if filesystem rejects timestamp restoration.
            }
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { }
            }
        }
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

    /// <summary>
    /// Renames a WebM/Matroska file saved with an incorrect extension (e.g. .mp4) to .webm.
    /// </summary>
    public static string RenameWrongExtension(string filePath)
    {
        string directory = Path.GetDirectoryName(filePath) ?? string.Empty;
        string stem = Path.GetFileNameWithoutExtension(filePath);
        string candidate = Path.Combine(directory, stem + ".webm");
        int suffix = 1;
        while (File.Exists(candidate))
        {
            candidate = Path.Combine(directory, $"{stem} ({suffix++}).webm");
        }

        File.Move(filePath, candidate);
        return candidate;
    }
}
