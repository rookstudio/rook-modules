using Re.GameKit;

namespace Re.GameFamilies.Loaders;

/// <summary>A standalone profile writer that applies changes directly under the launcher data
/// root. It writes only inside <c>profiles/&lt;profile&gt;/</c> or the exact <c>active-profile</c>
/// marker, refuses symlinked parents, replaces files atomically and deletes only regular files.
/// The production launcher uses its own journaled writer instead.</summary>
public sealed class DirectProfileWriter : IProfileWriter
{
    private readonly string _root;
    private readonly IReadOnlyList<string> _seals;

    /// <summary>Creates the writer over one layout.</summary>
    /// <param name="layout">The layout whose launcher root bounds every write.</param>
    /// <param name="sealedRoots">Directories no profile write may touch.</param>
    public DirectProfileWriter(LoaderLayout layout, IEnumerable<string>? sealedRoots = null)
    {
        ArgumentNullException.ThrowIfNull(layout);
        _root = Path.GetFullPath(layout.LauncherRoot);
        _seals = (sealedRoots ?? []).ToArray();
    }

    /// <inheritdoc />
    public async Task ApplyAsync(ProfileChange change, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(change);
        ContentProfiles.ValidateName(change.ProfileName);
        using var set = new ConfinedFileSet(_root, _seals);
        foreach (var write in change.Writes)
        {
            ArgumentNullException.ThrowIfNull(write);
            var relative = Target(change.ProfileName, write.RelativePath);
            if (IsUnderLink(relative))
            {
                throw new PathSafetyException(
                    $"'{write.RelativePath}' would be written through a symbolic link.");
            }
            set.Write(relative, write.Content);
        }
        foreach (var deletion in change.Deletes)
        {
            var relative = Target(change.ProfileName, deletion.Path);
            if (IsUnderLink(relative))
                continue;
            var target = PathSafety.CombineWithin(_root, relative);
            if (!File.Exists(target) || IsLink(target))
                continue;
            if (!string.Equals(
                    AtomicFile.Sha256File(target),
                    deletion.Sha256,
                    StringComparison.Ordinal))
            {
                continue;
            }
            set.Remove(relative);
        }
        await set.CommitAsync(ct).ConfigureAwait(false);
    }

    private static string Target(string profileName, string relativePath)
    {
        var relative = PathSafety.Relative(relativePath);
        var prefix = $"profiles/{profileName}/";
        if (!string.Equals(
                relative,
                ProfileChange.ActiveProfileTarget,
                StringComparison.Ordinal)
            && !relative.StartsWith(prefix, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"'{relative}' is outside profile '{profileName}'; a profile change may only "
                + "touch its own directory or the active-profile marker.");
        }
        return relative;
    }

    private bool IsUnderLink(string relativePath)
    {
        var segments = PathSafety.Relative(relativePath).Split('/');
        var current = _root;
        for (var index = 0; index < segments.Length - 1; index++)
        {
            current = Path.Combine(current, segments[index]);
            if (IsLink(current))
                return true;
            if (!Directory.Exists(current))
                return false;
        }
        return false;
    }

    private static bool IsLink(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path))
            return new DirectoryInfo(path).LinkTarget is not null;
        return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0
            || new DirectoryInfo(path).LinkTarget is not null;
    }
}
