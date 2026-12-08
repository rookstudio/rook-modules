using Re.GameKit;

namespace Re.GameFamilies.Loaders;

/// <summary>A standalone profile writer that applies changes directly under the launcher data
/// root. It writes only inside <c>profiles/&lt;profile&gt;/</c> or the exact <c>active-profile</c>
/// marker, refuses symlinked parents, replaces files atomically and deletes only regular files.
/// The production launcher uses its own journaled writer instead.</summary>
public sealed class DirectProfileWriter : IProfileWriter
{
    private readonly string _root;

    /// <summary>Creates the writer over one layout.</summary>
    /// <param name="layout">The layout whose launcher root bounds every write.</param>
    public DirectProfileWriter(LoaderLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        _root = Path.GetFullPath(layout.LauncherRoot);
    }

    /// <inheritdoc />
    public async Task ApplyAsync(ProfileChange change, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(change);
        ContentProfiles.ValidateName(change.ProfileName);
        foreach (var write in change.Writes)
        {
            ArgumentNullException.ThrowIfNull(write);
            var target = Target(change.ProfileName, write.RelativePath);
            if (IsUnderLink(write.RelativePath))
            {
                throw new PathSafetyException(
                    $"'{write.RelativePath}' would be written through a symbolic link.");
            }
            await AtomicFile
                .WriteAsync(target, write.Content, ct: ct)
                .ConfigureAwait(false);
        }
        foreach (var deletion in change.Deletes)
        {
            var target = Target(change.ProfileName, deletion.Path);
            if (IsUnderLink(deletion.Path))
                continue;
            if (!File.Exists(target) || IsLink(target))
                continue;
            if (!string.Equals(
                    AtomicFile.Sha256File(target),
                    deletion.Sha256,
                    StringComparison.Ordinal))
            {
                continue;
            }
            File.Delete(target);
        }
    }

    private string Target(string profileName, string relativePath)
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
        return PathSafety.CombineWithin(_root, relative);
    }

    private bool IsUnderLink(string relativePath)
    {
        var segments = PathSafety.Relative(relativePath).Split('/');
        var current = _root;
        for (var index = 0; index < segments.Length - 1; index++)
        {
            current = Path.Combine(current, segments[index]);
            if (!Directory.Exists(current))
                return false;
            if (IsLink(current))
                return true;
        }
        return false;
    }

    private static bool IsLink(string path) =>
        (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0
        || new DirectoryInfo(path).LinkTarget is not null;
}
