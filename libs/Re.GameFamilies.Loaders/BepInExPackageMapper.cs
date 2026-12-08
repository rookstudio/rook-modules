using Re.GameKit;

namespace Re.GameFamilies.Loaders;

/// <summary>One file a package installs into a profile, relative to the profile root.</summary>
/// <param name="Path">Forward-slash path relative to the profile root.</param>
/// <param name="Content">The file's complete bytes.</param>
public sealed record PackageFile(string Path, byte[] Content);

/// <summary>Maps a Thunderstore-shaped package archive into BepInEx content paths. Loader core
/// files are never included; documentation and unknown layouts are skipped with a warning.</summary>
public static class BepInExPackageMapper
{
    private static readonly string[] DocumentationNames =
    [
        "readme", "readme.md", "readme.txt",
        "changelog", "changelog.md", "changelog.txt",
        "manifest.json", "icon.png", "icon.jpg", "icon.jpeg",
        "license", "license.md", "license.txt",
    ];

    /// <summary>Maps every installable file in the archive, sorted by destination path.</summary>
    /// <param name="zip">The package archive bytes.</param>
    /// <param name="packageNamespace">The package owner used in the plugin directory name.</param>
    /// <param name="packageName">The package name used in the plugin directory name.</param>
    /// <param name="warnings">Receives one line for every skipped non-documentation entry.</param>
    /// <param name="limits">Optional archive limits.</param>
    /// <returns>The mapped files, ordered by <see cref="PackageFile.Path"/>.</returns>
    public static IReadOnlyList<PackageFile> Map(
        byte[] zip,
        string packageNamespace,
        string packageName,
        ICollection<string> warnings,
        ArchiveLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(zip);
        ArgumentException.ThrowIfNullOrWhiteSpace(packageNamespace);
        ArgumentException.ThrowIfNullOrWhiteSpace(packageName);
        ArgumentNullException.ThrowIfNull(warnings);
        var packageDirectory = $"{packageNamespace.Trim()}-{packageName.Trim()}";
        if (!PathSafety.TryFileStem(packageDirectory, 128, out var reason))
            throw new ArgumentException(reason, nameof(packageName));

        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var folded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var entries = ArchiveReader.Read(zip, limits);
        ArchiveReader.RequireFiles(entries);
        foreach (var entry in entries)
        {
            if (entry.IsDirectory)
                continue;
            var mapped = MapEntry(entry.Path, packageDirectory);
            if (mapped is null)
            {
                if (!IsDocumentation(entry.Path))
                {
                    warnings.Add(
                        $"Skipped {entry.Path} from {packageNamespace}/{packageName}.");
                }
                continue;
            }
            if (!PathSafety.TryRelative(mapped, out var path))
            {
                throw new InvalidDataException(
                    $"'{entry.Path}' maps to a path outside the profile.");
            }
            if (!folded.Add(path))
            {
                throw new InvalidDataException(
                    $"'{entry.Path}' maps to '{path}', which differs only by case from another "
                    + "entry; the profile is not portable to Windows.");
            }
            files[path] = entry.Content;
        }
        return files
            .Select(pair => new PackageFile(pair.Key, pair.Value))
            .OrderBy(file => file.Path, StringComparer.Ordinal)
            .ToArray();
    }

    private static readonly string[] ContentDirectories =
        ["patchers", "monomod", "config"];

    private static string? MapEntry(string path, string packageDirectory)
    {
        if (path.StartsWith("BepInEx/core/", StringComparison.Ordinal)
            || path.StartsWith("core/", StringComparison.Ordinal))
        {
            return null;
        }
        if (path.StartsWith("BepInEx/plugins/", StringComparison.Ordinal))
            return Plugin(path["BepInEx/plugins/".Length..], packageDirectory);
        if (path.StartsWith("plugins/", StringComparison.Ordinal))
            return Plugin(path["plugins/".Length..], packageDirectory);
        foreach (var content in ContentDirectories)
        {
            var prefixed = $"BepInEx/{content}/";
            if (path.StartsWith(prefixed, StringComparison.Ordinal))
                return $"BepInEx/{content}/" + path[prefixed.Length..];
            var bare = $"{content}/";
            if (path.StartsWith(bare, StringComparison.Ordinal))
                return $"BepInEx/{content}/" + path[bare.Length..];
        }
        if (path.Contains('/', StringComparison.Ordinal))
            return null;
        if (IsDocumentation(path))
            return null;
        return path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            ? $"BepInEx/plugins/{packageDirectory}/{path}"
            : null;
    }

    private static string? Plugin(string rest, string packageDirectory) =>
        string.IsNullOrWhiteSpace(rest)
            ? null
            : $"BepInEx/plugins/{packageDirectory}/{rest}";

    private static bool IsDocumentation(string path)
    {
        var file = path.Replace('\\', '/');
        var slash = file.LastIndexOf('/');
        if (slash >= 0)
            file = file[(slash + 1)..];
        return DocumentationNames.Any(name => string.Equals(
            file,
            name,
            StringComparison.OrdinalIgnoreCase));
    }
}
