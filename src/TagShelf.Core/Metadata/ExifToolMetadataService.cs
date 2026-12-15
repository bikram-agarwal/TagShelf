using System.Diagnostics;
using TagShelf.Core.Diagnostics;
using TagShelf.Core.Models;

namespace TagShelf.Core.Metadata;

/// <summary>
/// Optional ExifTool fallback for formats where the Windows Property System handler
/// does not support writing System.Keywords (such as .webp, .heic, or .mov).
/// </summary>
public sealed class ExifToolMetadataService
{
    /// <summary>How long one ExifTool run may take before it is killed. ExifTool writes to a temporary file and swaps it in
    /// at the end, so stopping it half way leaves the original untouched.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(3);

    private readonly Func<string?> _customPathResolver;
    private readonly TimeSpan _timeout;

    public ExifToolMetadataService(Func<string?> customPathResolver, TimeSpan? timeout = null)
    {
        _customPathResolver = customPathResolver;
        _timeout = timeout ?? DefaultTimeout;
    }

    private static ProcessStartInfo CreateStartInfo(string exifToolPath, bool preserveDateModified)
    {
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
        return startInfo;
    }

    /// <summary>
    /// Runs ExifTool to completion. Its output is drained as it runs (a full pipe would otherwise stall it for good), and
    /// a run that outlasts the timeout — a file another program holds, a cloud file that never finishes downloading —
    /// is killed together with anything it started, instead of leaving the edit hanging forever.
    /// </summary>
    private void Run(ProcessStartInfo startInfo, string operation, string targetExtension)
    {
        var stopwatch = Stopwatch.StartNew();
        DiagnosticLog.Verbose("ExifTool", $"Starting {operation} for {targetExtension}.");

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Failed to start exiftool.exe.");

        var stdOut = process.StandardOutput.ReadToEndAsync();
        var stdErr = process.StandardError.ReadToEndAsync();

        if (!process.WaitForExit(_timeout))
        {
            try { process.Kill(entireProcessTree: true); } catch { /* it may have just exited */ }
            process.WaitForExit();
            DiagnosticLog.Warn("ExifTool", $"{operation} timed out after {_timeout.TotalSeconds:0}s for {targetExtension}.");
            throw new TimeoutException($"ExifTool did not finish within {_timeout.TotalSeconds:0} seconds and was stopped; the file was not changed.");
        }

        process.WaitForExit();   // lets the output readers finish
        stdOut.GetAwaiter().GetResult();
        var errorText = stdErr.GetAwaiter().GetResult();
        stopwatch.Stop();

        if (process.ExitCode != 0)
        {
            DiagnosticLog.Error("ExifTool", $"{operation} failed for {targetExtension} (exit {process.ExitCode}, {stopwatch.ElapsedMilliseconds} ms): {errorText.Trim()}");
            throw new IOException($"ExifTool failed (exit {process.ExitCode}): {errorText.Trim()}");
        }

        DiagnosticLog.Verbose("ExifTool", $"Completed {operation} for {targetExtension} in {stopwatch.ElapsedMilliseconds} ms.");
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
        var startInfo = CreateStartInfo(exifToolPath, preserveDateModified);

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

        Run(startInfo, "WriteTags", DiagnosticLog.DescribeFileExtension(filePath));
    }

    public void WriteRating(string filePath, int rating, bool preserveDateModified)
    {
        var exifToolPath = FindExecutablePath()
            ?? throw new NotSupportedException(
                $"Windows cannot write ratings natively to '{Path.GetExtension(filePath)}' files, and exiftool.exe was not found.");

        int clamped = Math.Clamp(rating, 0, 5);
        var startInfo = CreateStartInfo(exifToolPath, preserveDateModified);

        startInfo.ArgumentList.Add(clamped == 0 ? "-XMP:Rating=" : $"-XMP:Rating={clamped}");
        startInfo.ArgumentList.Add(filePath);

        Run(startInfo, "WriteRating", DiagnosticLog.DescribeFileExtension(filePath));
    }
}

public sealed class CompositeMetadataService : IMetadataService
{
    private readonly WindowsPropertyMetadataService _windowsService;
    private readonly ExifToolMetadataService _exifToolService;
    private readonly NativeXmpMetadataService _nativeXmpService;
    private readonly Func<MetadataWriteMode> _writeModeProvider;

    public CompositeMetadataService(
        WindowsPropertyMetadataService windowsService,
        ExifToolMetadataService exifToolService,
        NativeXmpMetadataService? nativeXmpService = null,
        Func<MetadataWriteMode>? writeModeProvider = null)
    {
        _windowsService = windowsService;
        _exifToolService = exifToolService;
        _nativeXmpService = nativeXmpService ?? new NativeXmpMetadataService();
        _writeModeProvider = writeModeProvider ?? (() => MetadataWriteMode.Embedded);
    }

    public string? FindExifToolExecutablePath() => _exifToolService.FindExecutablePath();

    public MediaMetadata ReadMetadata(string filePath, bool isCloudOnly)
    {
        var metadata = _windowsService.ReadMetadata(filePath, isCloudOnly);
        if (!isCloudOnly && (metadata.Tags.Count == 0 || metadata.Rating == 0) &&
            NativeXmpMetadataService.SupportsExtension(Path.GetExtension(filePath)))
        {
            if (_nativeXmpService.TryReadXmpMetadata(filePath, out var xmpTags, out var xmpRating))
            {
                metadata = metadata with
                {
                    Tags = metadata.Tags.Count > 0 ? metadata.Tags : xmpTags,
                    Rating = metadata.Rating > 0 ? metadata.Rating : xmpRating,
                    IsReadable = true
                };
            }
        }

        // Sidecar-first field-level precedence: embedded metadata is the base layer, and any field explicitly
        // defined in an XMP sidecar overrides its embedded counterpart (including explicitly cleared values).
        if (!isCloudOnly && XmpSidecarService.TryReadSidecar(filePath, out var sidecar))
        {
            metadata = metadata with
            {
                Tags = sidecar.HasTags ? sidecar.Tags : metadata.Tags,
                Rating = sidecar.HasRating ? sidecar.Rating : metadata.Rating,
                IsReadable = true
            };
        }

        return metadata;
    }

    public void WriteTags(string filePath, IReadOnlyList<string> tags, bool preserveDateModified)
    {
        var writeMode = _writeModeProvider();
        if (writeMode == MetadataWriteMode.Sidecar)
        {
            XmpSidecarService.WriteTags(filePath, tags);
            return;
        }

        WriteEmbeddedTags(filePath, tags, preserveDateModified);

        if (writeMode == MetadataWriteMode.Both || XmpSidecarService.FindExistingSidecarPath(filePath) is not null)
        {
            XmpSidecarService.WriteTags(filePath, tags);
        }
    }

    public void WriteRating(string filePath, int rating, bool preserveDateModified)
    {
        var writeMode = _writeModeProvider();
        if (writeMode == MetadataWriteMode.Sidecar)
        {
            XmpSidecarService.WriteRating(filePath, rating);
            return;
        }

        WriteEmbeddedRating(filePath, rating, preserveDateModified);

        if (writeMode == MetadataWriteMode.Both || XmpSidecarService.FindExistingSidecarPath(filePath) is not null)
        {
            XmpSidecarService.WriteRating(filePath, rating);
        }
    }

    private void WriteEmbeddedTags(string filePath, IReadOnlyList<string> tags, bool preserveDateModified)
    {
        try
        {
            _windowsService.WriteTags(filePath, tags, preserveDateModified);
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or NotSupportedException)
        {
            string ext = DiagnosticLog.DescribeFileExtension(filePath);
            // Priority: ExifTool if available on PATH / configured -> otherwise built-in pure-.NET XMP writer
            if (_exifToolService.FindExecutablePath() is not null)
            {
                DiagnosticLog.Verbose("Metadata", $"Windows Property System WriteTags fallback -> ExifTool for {ext} ({ex.GetType().Name}).");
                _exifToolService.WriteTags(filePath, tags, preserveDateModified);
            }
            else
            {
                DiagnosticLog.Verbose("Metadata", $"Windows Property System WriteTags fallback -> NativeXMP for {ext} ({ex.GetType().Name}).");
                _nativeXmpService.WriteTags(filePath, tags, preserveDateModified);
            }
        }
    }

    private void WriteEmbeddedRating(string filePath, int rating, bool preserveDateModified)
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
