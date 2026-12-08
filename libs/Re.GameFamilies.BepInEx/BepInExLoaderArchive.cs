using Re.GameKit;

namespace Re.GameFamilies.BepInEx;

/// <summary>The exact file set a loader package is allowed to own after its wrapper folder is
/// stripped and root documentation is dropped. This is the same rule the installed loader applies,
/// exposed so official packs can be generated from the archive bytes instead of hand-written
/// allowlists.</summary>
/// <param name="RootFolder">The wrapper folder the archive was read through.</param>
/// <param name="AllowedPaths">Every owned file, normalized and sorted ordinal.</param>
/// <param name="TopLevelFiles">The owned files beside the game executable, sorted ordinal.</param>
public sealed record BepInExLoaderArchiveContent(
    string RootFolder,
    IReadOnlyList<string> AllowedPaths,
    IReadOnlyList<string> TopLevelFiles);

/// <summary>Reads a BepInEx loader package archive into the pack loader allowlist. It enforces the
/// same wrapper, documentation and file-type rules as <see cref="BepInExLoader.InstallAsync"/> and
/// refuses an archive whose layout the installed loader would later refuse.</summary>
public static class BepInExLoaderArchive
{
    /// <summary>The preloader every usable BepInEx 5 loader archive must carry.</summary>
    public const string PreloaderPath = "BepInEx/core/BepInEx.Preloader.dll";

    /// <summary>Reads the archive through <paramref name="rootFolder"/>. When the wrapper is
    /// omitted it is derived from the archive, which must then have exactly one root folder.</summary>
    /// <param name="zip">The complete loader package bytes.</param>
    /// <param name="rootFolder">The wrapper folder the package uses, or null to derive it.</param>
    /// <exception cref="InvalidDataException">The archive is not a regular-file zip, carries an
    /// entry outside the wrapper, or lacks the preloader.</exception>
    public static BepInExLoaderArchiveContent Read(byte[] zip, string? rootFolder = null)
    {
        ArgumentNullException.ThrowIfNull(zip);
        var entries = BepInExArchive.Read(zip);
        BepInExArchive.RequireFiles(entries);
        var wrapper = string.IsNullOrWhiteSpace(rootFolder)
            ? DeriveRootFolder(entries)
            : rootFolder.Trim().TrimEnd('/');
        if (!PathSafety.TryFileStem(wrapper, 128, out var reason))
            throw new ArgumentException(reason, nameof(rootFolder));

        var prefix = wrapper + "/";
        var files = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (entry.IsDirectory)
                continue;
            var path = entry.Path;
            if (string.Equals(path, wrapper, StringComparison.Ordinal) || path.Length == 0)
                continue;
            if (path.StartsWith(prefix, StringComparison.Ordinal))
            {
                path = path[prefix.Length..];
                if (path.Length == 0 || BepInExArchive.IsRootDocumentation(path))
                    continue;
            }
            else if (BepInExArchive.IsRootDocumentation(path))
            {
                // Loader packages may carry README/manifest/icon outside the wrapper folder.
                continue;
            }
            else
            {
                throw new InvalidDataException(
                    $"Loader archive entry '{entry.Path}' is outside the '{wrapper}' wrapper.");
            }
            if (!files.Add(path))
                throw new InvalidDataException($"Loader archive contains '{path}' more than once.");
        }

        if (files.Count == 0)
        {
            throw new InvalidDataException(
                $"Loader archive has no files under the '{wrapper}' wrapper.");
        }
        var allowed = files.Order(StringComparer.Ordinal).ToArray();
        if (!allowed.Contains(PreloaderPath, StringComparer.Ordinal))
        {
            throw new InvalidDataException(
                $"Loader archive has no '{PreloaderPath}'; it is not a usable BepInEx 5 pack.");
        }
        var topLevel = allowed
            .Where(path => !path.Contains('/', StringComparison.Ordinal))
            .ToArray();
        if (topLevel.Length == 0)
        {
            throw new InvalidDataException(
                "Loader archive has no top-level files beside the game executable.");
        }
        return new BepInExLoaderArchiveContent(wrapper, allowed, topLevel);
    }

    private static string DeriveRootFolder(IReadOnlyList<ArchiveEntryData> entries)
    {
        var roots = entries
            .Where(entry => !entry.IsDirectory && !BepInExArchive.IsRootDocumentation(entry.Path))
            .Select(entry => entry.Path.Split('/', 2)[0])
            .Where(root => root.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (roots.Length == 1)
            return roots[0];
        throw new InvalidDataException(
            roots.Length == 0
                ? "Loader archive has no files to derive a wrapper folder from."
                : "Loader archive has more than one wrapper folder: "
                    + string.Join(", ", roots.Take(5)));
    }
}
