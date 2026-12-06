using System.Diagnostics;

namespace TagShelf.Core.Metadata;

/// <summary>
/// Optional ExifTool fallback for formats where the Windows Property System handler
/// does not support writing System.Keywords (such as .webp, .heic, or .mov).
/// </summary>
public sealed class ExifToolMetadataService
{
    private readonly Func<string?> _customPathResolver;

    public ExifToolMetadataService(Func<string?> customPathResolver)
    {
        _customPathResolver = customPathResolver;
    }

    public string? FindExecutablePath()
    {
        var customPath = _customPathResolver();
        if (!string.IsNullOrWhiteSpace(customPath) && File.Exists(customPath))
        {
            return customPath;
        }

        var localBundled = Path.Combine(AppContext.BaseDirectory, "exiftool.exe");
        if (File.Exists(localBundled))
        {
            return localBundled;
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (var directory in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                var candidate = Path.Combine(directory.Trim(), "exiftool.exe");
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    public void WriteTags(string filePath, IReadOnlyList<string> tags, bool preserveDateModified)
    {
        var exifToolPath = FindExecutablePath()
            ?? throw new NotSupportedException(
                $"Windows cannot write tags natively to '{Path.GetExtension(filePath)}' files, and exiftool.exe was not found. " +
                "Install ExifTool or configure its path in Settings to edit tags on this format.");

        var normalized = WindowsPropertyMetadataService.NormalizeTags(tags);
        var startInfo = new ProcessStartInfo
        {
            FileName = exifToolPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        startInfo.ArgumentList.Add("-overwrite_original");
        if (preserveDateModified)
        {
            startInfo.ArgumentList.Add("-P");
        }

        startInfo.ArgumentList.Add("-XMP-dc:Subject=");
        startInfo.ArgumentList.Add("-IPTC:Keywords=");
        startInfo.ArgumentList.Add("-EXIF:XPKeywords=");

        foreach (var tag in normalized)
        {
            startInfo.ArgumentList.Add($"-XMP-dc:Subject+={tag}");
            startInfo.ArgumentList.Add($"-IPTC:Keywords+={tag}");
        }

        if (normalized.Length > 0)
        {
            startInfo.ArgumentList.Add($"-EXIF:XPKeywords={string.Join(";", normalized)}");
        }

        startInfo.ArgumentList.Add(filePath);

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Failed to start exiftool.exe.");
        var stdErr = process.StandardError.ReadToEnd();
        process.WaitForExit();

        if (process.ExitCode != 0)
        {
            throw new IOException($"ExifTool failed (exit {process.ExitCode}): {stdErr.Trim()}");
        }
    }

    public void WriteRating(string filePath, int rating, bool preserveDateModified)
    {
        var exifToolPath = FindExecutablePath()
            ?? throw new NotSupportedException(
                $"Windows cannot write ratings natively to '{Path.GetExtension(filePath)}' files, and exiftool.exe was not found.");

        int clamped = Math.Clamp(rating, 0, 5);
        var startInfo = new ProcessStartInfo
        {
            FileName = exifToolPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        startInfo.ArgumentList.Add("-overwrite_original");
        if (preserveDateModified)
        {
            startInfo.ArgumentList.Add("-P");
        }

        startInfo.ArgumentList.Add(clamped == 0 ? "-XMP:Rating=" : $"-XMP:Rating={clamped}");
        startInfo.ArgumentList.Add(filePath);

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Failed to start exiftool.exe.");
        var stdErr = process.StandardError.ReadToEnd();
        process.WaitForExit();

        if (process.ExitCode != 0)
        {
            throw new IOException($"ExifTool failed (exit {process.ExitCode}): {stdErr.Trim()}");
        }
    }
}

public sealed class CompositeMetadataService : IMetadataService
{
    private readonly WindowsPropertyMetadataService _windowsService;
    private readonly ExifToolMetadataService _exifToolService;
    private readonly NativeXmpMetadataService _nativeXmpService;

    public CompositeMetadataService(
        WindowsPropertyMetadataService windowsService,
        ExifToolMetadataService exifToolService,
        NativeXmpMetadataService? nativeXmpService = null)
    {
        _windowsService = windowsService;
        _exifToolService = exifToolService;
        _nativeXmpService = nativeXmpService ?? new NativeXmpMetadataService();
    }

    public MediaMetadata ReadMetadata(string filePath, bool isCloudOnly)
    {
        var metadata = _windowsService.ReadMetadata(filePath, isCloudOnly);
        if (!isCloudOnly && (metadata.Tags.Count == 0 || metadata.Rating == 0) &&
            NativeXmpMetadataService.SupportsExtension(Path.GetExtension(filePath)))
        {
            if (_nativeXmpService.TryReadXmpMetadata(filePath, out var xmpTags, out var xmpRating))
            {
                return metadata with
                {
                    Tags = metadata.Tags.Count > 0 ? metadata.Tags : xmpTags,
                    Rating = metadata.Rating > 0 ? metadata.Rating : xmpRating
                };
            }
        }
        return metadata;
    }

    public void WriteTags(string filePath, IReadOnlyList<string> tags, bool preserveDateModified)
    {
        try
        {
            _windowsService.WriteTags(filePath, tags, preserveDateModified);
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or NotSupportedException)
        {
            // Priority: ExifTool if available on PATH / configured -> otherwise built-in pure-.NET XMP writer
            if (_exifToolService.FindExecutablePath() is not null)
            {
                _exifToolService.WriteTags(filePath, tags, preserveDateModified);
            }
            else
            {
                _nativeXmpService.WriteTags(filePath, tags, preserveDateModified);
            }
        }
    }

    public void WriteRating(string filePath, int rating, bool preserveDateModified)
    {
        try
        {
            _windowsService.WriteRating(filePath, rating, preserveDateModified);
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or NotSupportedException)
        {
            if (_exifToolService.FindExecutablePath() is not null)
            {
                _exifToolService.WriteRating(filePath, rating, preserveDateModified);
            }
            else
            {
                _nativeXmpService.WriteRating(filePath, rating, preserveDateModified);
            }
        }
    }
}
