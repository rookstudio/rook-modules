using Re.GameKit;

namespace Re.GameFamilies.BepInEx;

/// <summary>The closed declaration of one BepInEx loader pack: the wrapper name inside the archive,
/// the root files it may place and the complete file allowlist it may own. A loader can never write
/// a path the pack did not declare, and no root path is accepted unless it is a declared top-level
/// file.</summary>
public sealed class BepInExLoaderOptions
{
    /// <summary>Declares the loader pack's display name, archive wrapper, root files and exact
    /// file allowlist.</summary>
    /// <param name="displayName">Human-readable loader name used in diagnostics.</param>
    /// <param name="loaderName">The archive wrapper directory stripped during install.</param>
    /// <param name="topLevelFiles">Root-level files the loader owns beside the game executable.</param>
    /// <param name="allowedPaths">The complete set of files the loader may write.</param>
    public BepInExLoaderOptions(
        string displayName,
        string loaderName,
        IReadOnlyList<string> topLevelFiles,
        IReadOnlyList<string> allowedPaths)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(displayName);
        ArgumentException.ThrowIfNullOrWhiteSpace(loaderName);
        ArgumentNullException.ThrowIfNull(topLevelFiles);
        ArgumentNullException.ThrowIfNull(allowedPaths);

        DisplayName = displayName;
        LoaderName = loaderName.Trim().TrimEnd('/');
        if (LoaderName.Length == 0)
            throw new ArgumentException("The loader wrapper name is empty.", nameof(loaderName));
        TopLevelFiles = Normalize(topLevelFiles, nameof(topLevelFiles));
        AllowedPaths = Normalize(allowedPaths, nameof(allowedPaths));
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
            if (!path.StartsWith("BepInEx/", StringComparison.Ordinal)
                && !path.StartsWith("doorstop_libs/", StringComparison.Ordinal))
            {
                throw new ArgumentException(
                    $"Allowed loader path '{path}' is outside BepInEx/ and doorstop_libs/.",
                    nameof(allowedPaths));
            }
        }
    }

    /// <summary>Human-readable loader name used in diagnostics.</summary>
    public string DisplayName { get; }

    /// <summary>The archive wrapper directory stripped during install.</summary>
    public string LoaderName { get; }

    /// <summary>Root-level files the loader owns beside the game executable.</summary>
    public IReadOnlyList<string> TopLevelFiles { get; }

    /// <summary>The complete set of files the loader may write.</summary>
    public IReadOnlyList<string> AllowedPaths { get; }

    /// <summary>Whether the game is currently running. Defaults to never running.</summary>
    public Func<bool> IsGameRunning { get; init; } = static () => false;

    /// <summary>The preloader file every loader pack must contain.</summary>
    public string PreloaderRelativePath { get; init; } = "BepInEx/core/BepInEx.Preloader.dll";

    /// <summary>The loader configuration file a new profile copies.</summary>
    public string ConfigRelativePath { get; init; } = "BepInEx/config/BepInEx.cfg";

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
