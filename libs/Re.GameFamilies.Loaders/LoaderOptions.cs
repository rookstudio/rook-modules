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
    /// <param name="allowedRoots">The directories a loader may own beyond top-level files. The
    /// family must declare them: a BepInEx 5 pack passes BepInEx and doorstop_libs, a BepInEx 6
    /// IL2CPP pack adds dotnet, a MelonLoader pack declares MelonLoader, a reviewed corlib pack
    /// adds its own root. Empty is accepted only when every allowed path is a top-level
    /// file.</param>
    /// <param name="launcherRelativePath">The one executable the loader itself launches, such as
    /// Northstar's launcher. It is the only executable a top-level loader file may own; a game
    /// executable is never accepted here.</param>
    public LoaderOptions(
        string displayName,
        string loaderName,
        IReadOnlyList<string> topLevelFiles,
        IReadOnlyList<string> allowedPaths,
        IReadOnlyCollection<string> allowedRoots,
        string? launcherRelativePath = null)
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
        LauncherRelativePath = string.Empty;
        if (AllowedPaths.Count == 0)
            throw new ArgumentException("The loader allowlist is empty.", nameof(allowedPaths));

        var topSet = new HashSet<string>(TopLevelFiles, StringComparer.OrdinalIgnoreCase);
        var launcher = string.IsNullOrWhiteSpace(launcherRelativePath)
            ? string.Empty
            : NormalizeOne(launcherRelativePath, nameof(launcherRelativePath));
        LauncherRelativePath = launcher;
        if (launcher.Length > 0)
        {
            if (!launcher.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException(
                    $"Loader launcher '{launcher}' is not an executable.",
                    nameof(launcherRelativePath));
            }
            if (!AllowedPaths.Contains(launcher, StringComparer.OrdinalIgnoreCase))
            {
                throw new ArgumentException(
                    $"Loader launcher '{launcher}' is not in the allowlist.",
                    nameof(launcherRelativePath));
            }
            if (!launcher.Contains('/', StringComparison.Ordinal)
                && !topSet.Contains(launcher))
            {
                throw new ArgumentException(
                    $"Loader launcher '{launcher}' is a root file that is not declared as a "
                    + "top-level loader file.",
                    nameof(launcherRelativePath));
            }
        }
        foreach (var file in TopLevelFiles)
        {
            if (file.Contains('/', StringComparison.Ordinal))
            {
                throw new ArgumentException(
                    $"Top-level loader file '{file}' is not a root file.",
                    nameof(topLevelFiles));
            }
            if (file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(file, launcher, StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException(
                    $"Top-level loader file '{file}' is an executable; only the declared loader "
                    + "launcher may be one.",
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

    /// <summary>The one executable the loader launches, or empty when the loader only injects
    /// through a top-level proxy. It is always in <see cref="AllowedPaths"/>.</summary>
    public string LauncherRelativePath { get; }

    /// <summary>The directories the loader may own, in ordinal order.</summary>
    public IReadOnlyList<string> AllowedRoots { get; }

    /// <summary>Whether the game is currently running. Defaults to never running.</summary>
    public Func<bool> IsGameRunning { get; init; } = static () => false;

    /// <summary>The preloader file every loader pack must contain. The family must supply it; an
    /// empty value is refused.</summary>
    public string PreloaderRelativePath { get; init; } = string.Empty;

    /// <summary>The loader configuration file a new profile copies. Empty when the family has no
    /// seed file.</summary>
    public string ConfigRelativePath { get; init; } = string.Empty;

    /// <summary>Directories no loader write or deletion may touch, such as the game's own save
    /// directory. Empty when the pack declares no separate user-data root.</summary>
    public IReadOnlyList<string> SealedRoots { get; init; } = [];

    /// <summary>Game-relative files another owner, such as a merged profile, placed under the
    /// loader roots. Inspection ignores them instead of reporting them as loader extras.</summary>
    public Func<string, bool>? IsManagedExtra { get; init; }

    private static string NormalizeOne(string value, string parameter)
    {
        if (!PathSafety.TryRelative(value, out var path))
            throw new ArgumentException($"'{value}' is not a safe relative path.", parameter);
        return path;
    }

    private static string[] NormalizeRoots(
        IReadOnlyCollection<string> roots,
        string parameter)
    {
        ArgumentNullException.ThrowIfNull(roots, parameter);
        var values = new List<string>();
        foreach (var root in roots)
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
