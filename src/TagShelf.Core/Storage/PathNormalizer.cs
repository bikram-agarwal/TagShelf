namespace TagShelf.Core.Storage;

/// <summary>
/// One definition of "a folder path without its trailing separator" for the whole app. Plain <c>TrimEnd('\\')</c> turns
/// the root of a drive, <c>D:\</c>, into <c>D:</c> — and on Windows <c>D:</c> is not the root, it is "the current
/// directory on drive D". <c>Path.Combine("D:", "Photos")</c> then yields <c>D:Photos</c> and <c>Directory.Exists("D:")</c>
/// answers for whatever folder the process happens to be in, so a library folder added as a whole drive silently broke
/// the folder tree.
/// </summary>
public static class PathNormalizer
{
    private static readonly char[] Separators = [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar];

    /// <summary>
    /// Absolute folder path with the trailing separator removed — except for a drive root, which stays <c>D:\</c>.
    /// </summary>
    public static string NormalizeFolder(string folderPath) => TrimFolder(Path.GetFullPath(folderPath));

    /// <summary>
    /// Removes trailing separators from an already-absolute folder path, keeping a drive root as <c>D:\</c>.
    /// Also repairs the bare <c>D:</c> form that older versions stored.
    /// </summary>
    public static string TrimFolder(string folderPath)
    {
        var trimmed = folderPath.TrimEnd(Separators);
        return IsBareDrive(trimmed) ? trimmed + Path.DirectorySeparatorChar : trimmed;
    }

    /// <summary>The folder path ending in exactly one separator, ready to be used as a "starts with" prefix.</summary>
    public static string AsPrefix(string folderPath)
    {
        var trimmed = folderPath.TrimEnd(Separators);
        return trimmed + Path.DirectorySeparatorChar;
    }

    /// <summary>True when <paramref name="path"/> is <paramref name="folder"/> itself or lies anywhere inside it.</summary>
    public static bool IsSameOrInside(string folder, string path)
    {
        if (string.Equals(TrimFolder(folder), TrimFolder(path), StringComparison.OrdinalIgnoreCase)) return true;
        return path.StartsWith(AsPrefix(folder), StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsBareDrive(string trimmed) =>
        trimmed.Length == 2 && trimmed[1] == ':' && char.IsAsciiLetter(trimmed[0]);
}
