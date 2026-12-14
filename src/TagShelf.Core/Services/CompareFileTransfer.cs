using TagShelf.Core.Storage;

namespace TagShelf.Core.Services;

public sealed record CompareFileTransfer(
    string SourcePath, FileVersion? SourceVersion, string DestinationPath, FileVersion? DestinationVersion)
{
    public static void ValidateBatch(IReadOnlyList<CompareFileTransfer> transfers)
    {
        var sourcePaths = transfers.Select(transfer => Path.GetFullPath(transfer.SourcePath))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var destinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var destinationIds = new HashSet<(ulong Volume, ulong Low, ulong High)>();
        var sourceIds = transfers.Where(transfer => transfer.SourceVersion.HasValue)
            .Select(transfer => transfer.SourceVersion!.Value)
            .Select(version => (version.Volume, version.IdLow, version.IdHigh)).ToHashSet();
        foreach (var transfer in transfers)
        {
            var path = Path.GetFullPath(transfer.DestinationPath);
            if (sourcePaths.Contains(path) || !destinations.Add(path) ||
                (transfer.DestinationVersion is FileVersion version &&
                (sourceIds.Contains((version.Volume, version.IdLow, version.IdHigh)) ||
                !destinationIds.Add((version.Volume, version.IdLow, version.IdHigh)))))
            {
                throw new IOException("The selected files have overlapping copy targets. Run Compare again and resolve the matches individually.");
            }
            transfer.Validate();
        }
    }

    public void Validate()
    {
        if (SourceVersion is not FileVersion source || FileVersion.TryCapture(SourcePath) != source)
        {
            throw new IOException($"'{Path.GetFileName(SourcePath)}' changed or could not be verified. Run Compare again.");
        }
        if (DestinationVersion is FileVersion destination)
        {
            if (source.RefersToSameFile(destination) || FileVersion.TryCapture(DestinationPath) != destination)
            {
                throw new IOException($"'{Path.GetFileName(DestinationPath)}' changed or resolves to the source. Run Compare again.");
            }
        }
        else if (File.Exists(DestinationPath) || Directory.Exists(DestinationPath))
        {
            throw new IOException($"'{Path.GetFileName(DestinationPath)}' already exists at the target location.");
        }
    }

    public void Copy()
    {
        Validate();
        string directory = Path.GetDirectoryName(Path.GetFullPath(DestinationPath))!;
        Directory.CreateDirectory(directory);
        string stagedPath = Path.Combine(directory, $".tagshelf_copy_{Guid.NewGuid():N}.tmp");
        try
        {
            using var source = new FileStream(SourcePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            File.Copy(SourcePath, stagedPath);
            Validate();
            if (DestinationVersion.HasValue)
            {
                File.Replace(stagedPath, DestinationPath, null);
            }
            else
            {
                File.Move(stagedPath, DestinationPath);
            }
        }
        finally
        {
            if (File.Exists(stagedPath)) File.Delete(stagedPath);
        }
    }

    public void MoveNew()
    {
        if (DestinationVersion.HasValue) throw new InvalidOperationException("This move requires an unused destination.");
        Validate();
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(DestinationPath))!);
        Validate();
        File.Move(SourcePath, DestinationPath);
    }
}
