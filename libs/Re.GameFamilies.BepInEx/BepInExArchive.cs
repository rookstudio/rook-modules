using Re.GameKit;

namespace Re.GameFamilies.BepInEx;

/// <summary>Reads zip archives through <see cref="Archives"/> and applies the loader and package
/// mapping rules. Nothing here touches the filesystem.</summary>
internal static class BepInExArchive
{
    private const int FileTypeMask = 0xF000;
    private const int RegularFile = 0x8000;
    private const int DirectoryFile = 0x4000;

    internal static IReadOnlyList<ArchiveEntryData> Read(
        byte[] bytes,
        ArchiveLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        try
        {
            // Thunderstore zips are expected to use '/', but some community reuploads contain
            // Windows-style separators. Normalize them once so every mapping and allowlist sees
            // the same relative path, and keep directory entries recognizable.
            return Archives.ReadAll(bytes, limits)
                .Select(entry => entry.Path.Contains('\\')
                    ? entry with
                    {
                        Path = entry.Path.Replace('\\', '/'),
                        IsDirectory = entry.IsDirectory
                            || entry.Path.EndsWith('\\'),
                    }
                    : entry)
                .ToArray();
        }
        catch (Exception exception) when (exception is PathSafetyException
            or ArchiveLimitException)
        {
            throw new InvalidDataException(exception.Message, exception);
        }
    }

    /// <summary>Rejects entries whose Unix mode names anything but a regular file or a directory.
    /// Zip archives written without a mode report zero and are accepted.</summary>
    internal static void RequireFiles(IReadOnlyList<ArchiveEntryData> entries)
    {
        foreach (var entry in entries)
        {
            if (entry.IsDirectory)
                continue;
            if (entry.UnixMode == 0)
                continue;
            var type = entry.UnixMode & FileTypeMask;
            if (type is not (RegularFile or DirectoryFile))
            {
                throw new InvalidDataException(
                    $"Archive entry '{entry.Path}' is not a regular file.");
            }
        }
    }

    /// <summary>Strips a wrapper prefix from entries under it, leaving other entries untouched.</summary>
    internal static IReadOnlyList<ArchiveEntryData> StripPrefix(
        IReadOnlyList<ArchiveEntryData> entries,
        string wrapper)
    {
        var trimmed = wrapper.TrimEnd('/');
        var prefix = trimmed + "/";
        return entries
            .Where(entry => !string.Equals(entry.Path, trimmed, StringComparison.Ordinal))
            .Select(entry => entry.Path.StartsWith(prefix, StringComparison.Ordinal)
                ? entry with { Path = entry.Path[prefix.Length..] }
                : entry)
            .Where(entry => entry.Path.Length > 0)
            .ToArray();
    }

    /// <summary>Root-level loader pack documentation that a pack may carry but the loader must not
    /// own.</summary>
    internal static bool IsRootDocumentation(string path) =>
        !path.Contains('/', StringComparison.Ordinal)
        && (path.Equals("README.md", StringComparison.OrdinalIgnoreCase)
            || path.Equals("CHANGELOG.md", StringComparison.OrdinalIgnoreCase)
            || path.Equals("changelog.txt", StringComparison.OrdinalIgnoreCase)
            || path.Equals("changelog.md", StringComparison.OrdinalIgnoreCase)
            || path.Equals("manifest.json", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("icon.", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("license", StringComparison.OrdinalIgnoreCase));
}
