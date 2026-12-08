using Re.GameKit;

namespace Re.GameFamilies.Loaders;

/// <summary>The closed declaration of one loader pack: the wrapper name inside the archive, the
/// root files it may place and the complete file allowlist it may own. A loader can never write a
/// path the pack did not declare, and no root path is accepted unless it is a declared top-level
/// file.</summary>
public sealed class LoaderOptions
{
    /// <summary>Declares the loader pack's display name, archive wrapper, root files and exact
    /// file allowlist.</summary>
    /// <param name="displayName">Human-readable loader name used in diagnostics.</param>
    /// <param name="loaderName">The archive wrapper directory stripped during install.</param>
    /// <param name="topLevelFiles">Root-level files the loader owns beside the game executable.</param>
    /// <param name="allowedPaths">The complete set of files the loader may write.</param>
    /// <param name="allowedRoots">The directories a loader may own beyond top-level files;
    /// defaults to BepInEx and doorstop_libs for the BepInEx family. A BepInEx 6 IL2CPP pack adds
    /// dotnet; a MelonLoader pack declares MelonLoader; a reviewed corlib pack adds its own
    /// root.</param>
    public LoaderOptions(
        string displayName,
        string loaderName,
        IReadOnlyList<string> topLevelFiles,
        IReadOnlyList<string> allowedPaths,
        IReadOnlyCollection<string>? allowedRoots = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(displayName);
        ArgumentNullException.ThrowIfNull(loaderName);
        ArgumentNullException.ThrowIfNull(topLevelFiles);
        ArgumentNullException.ThrowIfNull(allowedPaths);

        DisplayName = displayName;
        // An empty wrapper is a loader package whose files sit at the archive root; some
        // community BepInEx reuploads are unwrapped.
        LoaderName = loaderName.Trim().TrimEnd('/');
        TopLevelFiles = Normalize(topLevelFiles, nameof(topLevelFiles));
        AllowedPaths = Normalize(allowedPaths, nameof(allowedPaths));
        AllowedRoots = NormalizeRoots(allowedRoots, nameof(allowedRoots));
        if (AllowedPaths.Count == 0)
            throw new ArgumentException("The loader allowlist is empty.", nameof(allowedPaths));

        var topSet = new HashSet<string>(TopLevelFiles, StringComparer.OrdinalIgnoreCase);
        foreach (var file in TopLevelFiles)
        {
            if (file.Contains('/', StringComparison.Ordinal))
            {
                throw new ArgumentException(
                    $"Top-level loader file '{file}' is not a root file.",
                    nameof(topLevelFiles));
            }
            if (file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException(
                    $"Top-level loader file '{file}' is an executable; a loader never owns the "
                    + "game executable.",
                    nameof(topLevelFiles));
            }
            if (!AllowedPaths.Contains(file, StringComparer.OrdinalIgnoreCase))
            {
                throw new ArgumentException(
                    $"Top-level loader file '{file}' is not in the allowlist.",
                    nameof(topLevelFiles));
            }
        }

        foreach (var path in AllowedPaths)
        {
            if (!path.Contains('/', StringComparison.Ordinal))
            {
                if (!topSet.Contains(path))
                {
                    throw new ArgumentException(
                        $"Allowed loader path '{path}' is a root file that is not declared as a "
                        + "top-level loader file.",
                        nameof(allowedPaths));
                }
                continue;
            }
            if (!AllowedRoots.Any(root => path.StartsWith(root + "/", StringComparison.Ordinal)))
            {
                throw new ArgumentException(
                    $"Allowed loader path '{path}' is outside "
                    + $"{string.Join(", ", AllowedRoots.Select(root => root + "/"))}.",
                    nameof(allowedPaths));
            }
        }
    }

    /// <summary>Human-readable loader name used in diagnostics.</summary>
    public string DisplayName { get; }

    /// <summary>The archive wrapper directory stripped during install; empty when the package
    /// has no wrapper folder.</summary>
    public string LoaderName { get; }

    /// <summary>Root-level files the loader owns beside the game executable.</summary>
    public IReadOnlyList<string> TopLevelFiles { get; }

    /// <summary>The complete set of files the loader may write.</summary>
    public IReadOnlyList<string> AllowedPaths { get; }

    /// <summary>The directories the loader may own, in ordinal order.</summary>
    public IReadOnlyList<string> AllowedRoots { get; }

    /// <summary>Whether the game is currently running. Defaults to never running.</summary>
    public Func<bool> IsGameRunning { get; init; } = static () => false;

    /// <summary>The preloader file every loader pack must contain.</summary>
    public string PreloaderRelativePath { get; init; } = "BepInEx/core/BepInEx.Preloader.dll";

    /// <summary>The loader configuration file a new profile copies.</summary>
    public string ConfigRelativePath { get; init; } = "BepInEx/config/BepInEx.cfg";

    /// <summary>Directories no loader write or deletion may touch, such as the game's own save
    /// directory. Empty when the pack declares no separate user-data root.</summary>
    public IReadOnlyList<string> SealedRoots { get; init; } = [];

    private static string[] NormalizeRoots(
        IReadOnlyCollection<string>? roots,
        string parameter)
    {
        var source = roots is { Count: > 0 } ? roots : ["BepInEx", "doorstop_libs"];
        var values = new List<string>();
        foreach (var root in source)
        {
            var value = (root ?? string.Empty).Trim().TrimEnd('/');
            if (value.Length == 0
                || value.Contains('/', StringComparison.Ordinal)
                || value.Contains('\\', StringComparison.Ordinal)
                || value is "." or ".."
                || value.Any(char.IsControl))
            {
                throw new ArgumentException(
                    $"'{root}' is not a single directory name.", parameter);
            }
            if (!values.Contains(value, StringComparer.Ordinal))
                values.Add(value);
        }
        values.Sort(StringComparer.Ordinal);
        return values.ToArray();
    }

    private static string[] Normalize(IReadOnlyList<string> values, string parameter)
    {
        var normalized = new string[values.Count];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < values.Count; index++)
        {
            if (!PathSafety.TryRelative(values[index], out var path))
            {
                throw new ArgumentException(
                    $"'{values[index]}' is not a safe relative path.",
                    parameter);
            }
            if (!seen.Add(path))
            {
                throw new ArgumentException(
                    $"'{path}' is listed more than once.",
                    parameter);
            }
            normalized[index] = path;
        }
        return normalized;
    }
}
