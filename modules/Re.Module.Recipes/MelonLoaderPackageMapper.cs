using Re.GameFamilies.BepInEx;
using Re.GameKit;

namespace Re.Module.Recipes;

/// <summary>Maps a Thunderstore package into a recursive MelonLoader profile. Mirrors r2modman's
/// recursive installer: a top-level <c>UserData</c> directory goes to
/// <c>UserData/&lt;Namespace-Name&gt;</c>, everything else goes to
/// <c>Mods/&lt;Namespace-Name&gt;</c>. Root documentation is not installed; classic MelonLoader
/// needs per-community install rules and never reaches this mapper.</summary>
internal static class MelonLoaderPackageMapper
{
    internal const string Variant = "recursive";

    public static IReadOnlyList<BepInExPackageFile> Map(
        byte[] zip,
        string packageNamespace,
        string packageName,
        string variant,
        ICollection<string> warnings)
    {
        ArgumentNullException.ThrowIfNull(zip);
        ArgumentException.ThrowIfNullOrWhiteSpace(packageNamespace);
        ArgumentException.ThrowIfNullOrWhiteSpace(packageName);
        ArgumentNullException.ThrowIfNull(warnings);
        if (!string.Equals(variant, Variant, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"MelonLoader profile variant '{variant}' needs install rules this family does "
                + "not express.");
        }
        var directory = $"{packageNamespace.Trim()}-{packageName.Trim()}";
        if (!PathSafety.TryFileStem(directory, 128, out var reason))
            throw new ArgumentException(reason, nameof(packageName));

        var entries = BepInExArchive.Read(zip);
        BepInExArchive.RequireFiles(entries);
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (entry.IsDirectory || BepInExArchive.IsRootDocumentation(entry.Path))
                continue;
            var path = entry.Path.StartsWith("UserData/", StringComparison.Ordinal)
                ? $"UserData/{directory}/{entry.Path["UserData/".Length..]}"
                : $"Mods/{directory}/{entry.Path}";
            if (!PathSafety.TryRelative(path, out var normalized)
                || !string.Equals(normalized, path, StringComparison.Ordinal))
            {
                throw new InvalidDataException(
                    $"'{entry.Path}' maps to a path outside the profile.");
            }
            if (!files.TryAdd(path, entry.Content))
            {
                throw new InvalidDataException(
                    $"'{entry.Path}' maps to '{path}', which another entry already owns.");
            }
        }
        if (files.Count == 0)
            warnings.Add($"{packageNamespace}/{packageName} contained no installable files.");
        return files
            .Select(pair => new BepInExPackageFile(pair.Key, pair.Value))
            .OrderBy(file => file.Path, StringComparer.Ordinal)
            .ToArray();
    }
}
