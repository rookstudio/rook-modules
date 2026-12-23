using Re.GameKit;

namespace Re.GameFamilies.Loaders;

/// <summary>A standalone profile writer that applies changes directly under the launcher data
/// root. It writes only inside <c>profiles/&lt;profile&gt;/</c> or the exact <c>active-profile</c>
/// marker, refuses symlinked parents, replaces files atomically and deletes only regular files.
/// A failed commit restores every earlier target to its pre-change state. The production launcher
/// uses its own journaled writer instead.</summary>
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
        // A profile change may repeat a target, and the seed writes may overlap the explicit
        // writes. Before staging rejected duplicates, the last entry won; preserve that behavior
        // here while the archive extractor keeps its own duplicate rejection.
        var staged = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var write in change.Writes)
        {
            ArgumentNullException.ThrowIfNull(write);
            var relative = Target(change.ProfileName, write.RelativePath);
            if (IsUnderLink(relative))
            {
                throw new PathSafetyException(
                    $"'{write.RelativePath}' would be written through a symbolic link.");
            }
            staged[relative] = write.Content;
        }
        foreach (var (relative, content) in staged)
            set.Write(relative, content);
        var deleted = new List<string>();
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
            deleted.Add(relative);
        }
        var snapshots = new List<(string Relative, FileTargetSnapshot Snapshot)>(
            staged.Count + deleted.Count);
        foreach (var relative in staged.Keys.Concat(deleted).Distinct(StringComparer.Ordinal))
            snapshots.Add((relative, FileTargetSnapshots.Capture(_root, relative)));
        try
        {
            await set.CommitAsync(ct).ConfigureAwait(false);
        }
        catch (Exception commitError)
        {
            try
            {
                await FileTargetSnapshots.RestoreAsync(_root, _seals, snapshots)
                    .ConfigureAwait(false);
            }
            catch (Exception rollbackError)
            {
                throw new AggregateException(
                    "The profile change failed and its rollback did not complete.",
                    commitError,
                    rollbackError);
            }
            throw;
        }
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
            return new DirectoryInfo(path).LinkTarget is not null
                || new FileInfo(path).LinkTarget is not null;
        return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0
            || new DirectoryInfo(path).LinkTarget is not null
            || new FileInfo(path).LinkTarget is not null;
    }
}

/// <summary>The pre-change state of one file target inside a root, used to undo a partially
/// committed file set.</summary>
internal sealed record FileTargetSnapshot(
    bool Existed,
    bool IsDirectory,
    bool IsLink,
    bool LinkIsDirectory,
    string? LinkTarget,
    byte[]? Bytes,
    UnixFileMode? Mode);

internal static class FileTargetSnapshots
{
    internal static FileTargetSnapshot Capture(string root, string relative)
    {
        var target = PathSafety.CombineWithin(root, relative);
        var link = new FileInfo(target).LinkTarget ?? new DirectoryInfo(target).LinkTarget;
        if (link is not null)
        {
            var linkIsDirectory = Directory.Exists(target);
            return new FileTargetSnapshot(
                Existed: true,
                IsDirectory: false,
                IsLink: true,
                LinkIsDirectory: linkIsDirectory,
                LinkTarget: link,
                Bytes: null,
                Mode: null);
        }
        if (Directory.Exists(target))
        {
            return new FileTargetSnapshot(
                Existed: true,
                IsDirectory: true,
                IsLink: false,
                LinkIsDirectory: false,
                LinkTarget: null,
                Bytes: null,
                Mode: null);
        }
        if (!File.Exists(target))
        {
            return new FileTargetSnapshot(
                Existed: false,
                IsDirectory: false,
                IsLink: false,
                LinkIsDirectory: false,
                LinkTarget: null,
                Bytes: null,
                Mode: null);
        }
        UnixFileMode? mode = null;
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                mode = File.GetUnixFileMode(target);
            }
            catch (Exception exception) when (exception is IOException
                or UnauthorizedAccessException)
            {
                mode = null;
            }
        }
        return new FileTargetSnapshot(
            Existed: true,
            IsDirectory: false,
            IsLink: false,
            LinkIsDirectory: false,
            LinkTarget: null,
            Bytes: File.ReadAllBytes(target),
            Mode: mode);
    }

    internal static async Task RestoreAsync(
        string root,
        IReadOnlyList<string>? seals,
        IReadOnlyList<(string Relative, FileTargetSnapshot Snapshot)> snapshots)
    {
        var errors = new List<Exception>();
        foreach (var (relative, snapshot) in snapshots)
        {
            try
            {
                await RestoreOneAsync(root, seals, relative, snapshot).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                errors.Add(exception);
            }
        }
        if (errors.Count > 0)
            throw new AggregateException("Not every rolled-back target was restored.", errors);
    }

    private static async Task RestoreOneAsync(
        string root,
        IReadOnlyList<string>? seals,
        string relative,
        FileTargetSnapshot snapshot)
    {
        var target = PathSafety.CombineWithin(root, relative);
        if (snapshot.IsDirectory)
            return;
        if (snapshot.IsLink)
        {
            RemoveCurrentEntry(root, seals, relative, target);
            var parent = ParentRelative(relative);
            if (parent.Length > 0)
                ConfinedFileSystem.CreateDirectory(root, parent);
            if (snapshot.LinkIsDirectory)
                ConfinedFileSystem.CreateDirectoryLink(root, relative, snapshot.LinkTarget!);
            else
                ConfinedFileSystem.CreateFileLink(root, relative, snapshot.LinkTarget!);
            return;
        }
        if (snapshot.Existed)
        {
            using var set = new ConfinedFileSet(root, seals);
            set.Write(relative, snapshot.Bytes!, snapshot.Mode);
            await set.CommitAsync(CancellationToken.None).ConfigureAwait(false);
            return;
        }
        RemoveCurrentEntry(root, seals, relative, target);
    }

    private static string ParentRelative(string relative)
    {
        var slash = relative.LastIndexOf('/');
        return slash < 0 ? string.Empty : relative[..slash];
    }

    private static void RemoveCurrentEntry(
        string root,
        IReadOnlyList<string>? seals,
        string relative,
        string target)
    {
        if (Directory.Exists(target) && !IsLink(target))
            return;
        using var set = new ConfinedFileSet(root, seals);
        set.Remove(relative);
        set.Commit();
    }

    private static bool IsLink(string path)
    {
        var fileLink = new FileInfo(path).LinkTarget;
        if (fileLink is not null)
            return true;
        if (new DirectoryInfo(path).LinkTarget is not null)
            return true;
        if (!File.Exists(path) && !Directory.Exists(path))
            return false;
        return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
    }
}
