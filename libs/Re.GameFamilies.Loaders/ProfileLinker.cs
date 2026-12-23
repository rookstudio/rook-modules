using Re.GameKit;

namespace Re.GameFamilies.Loaders;

/// <summary>The directory-link boundary. Linux and macOS use symbolic links; Windows uses a
/// junction. Creation and removal are anchored at the caller's game root through
/// <see cref="ConfinedFileSystem"/>, so swapping a parent for a link cannot redirect them.</summary>
public interface IProfileLinker
{
    /// <summary>Whether the path itself is a link or junction.</summary>
    /// <param name="path">The path to test.</param>
    /// <returns>True when the path is a link.</returns>
    bool IsLink(string path);

    /// <summary>The link target resolved to an absolute path, or null.</summary>
    /// <param name="path">The link to resolve.</param>
    /// <returns>The absolute target, or null when the path is not a link.</returns>
    string? LinkTarget(string path);

    /// <summary>Creates a directory link at <paramref name="linkPath"/> below
    /// <paramref name="root"/>.</summary>
    /// <param name="root">The trusted root the link path must stay below.</param>
    /// <param name="linkPath">Where the link is created.</param>
    /// <param name="targetPath">The directory the link points at.</param>
    void CreateLink(string root, string linkPath, string targetPath);

    /// <summary>Removes the link, never the target, through the trusted root.</summary>
    /// <param name="root">The trusted root the link path must stay below.</param>
    /// <param name="linkPath">The link to remove.</param>
    void RemoveLink(string root, string linkPath);
}

/// <summary>The platform linker used by profile activation.</summary>
public sealed class ProfileLinker : IProfileLinker
{
    /// <inheritdoc />
    public bool IsLink(string path)
    {
        try
        {
            if (new FileInfo(path).LinkTarget is not null
                || new DirectoryInfo(path).LinkTarget is not null)
            {
                return true;
            }
            if (!File.Exists(path) && !Directory.Exists(path))
                return false;
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <inheritdoc />
    public string? LinkTarget(string path)
    {
        var target = new FileInfo(path).LinkTarget ?? new DirectoryInfo(path).LinkTarget;
        if (string.IsNullOrWhiteSpace(target))
            return null;
        var parent = Path.GetDirectoryName(path)
            ?? throw new PathSafetyException($"'{path}' has no parent directory.");
        return Path.GetFullPath(
            Path.IsPathRooted(target) ? target : Path.Combine(parent, target));
    }

    /// <inheritdoc />
    public void CreateLink(string root, string linkPath, string targetPath)
    {
        var normalized = RelativeToRoot(root, linkPath);
        ConfinedFileSystem.CreateDirectoryLink(root, normalized, targetPath);
    }

    /// <inheritdoc />
    public void RemoveLink(string root, string linkPath)
    {
        var normalized = RelativeToRoot(root, linkPath);
        _ = ConfinedFileSystem.DeleteFileOrLink(root, normalized);
    }

    private static string RelativeToRoot(string root, string linkPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        ArgumentException.ThrowIfNullOrWhiteSpace(linkPath);
        var rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var linkFull = Path.GetFullPath(linkPath);
        if (!PathSafety.IsWithin(rootFull, linkFull)
            || string.Equals(rootFull, linkFull, StringComparison.Ordinal))
        {
            throw new PathSafetyException(
                $"The link path '{linkPath}' is outside the confined root '{root}'.");
        }
        var relative = Path.GetRelativePath(rootFull, linkFull)
            .Replace('\\', '/');
        return PathSafety.Relative(relative);
    }
}
