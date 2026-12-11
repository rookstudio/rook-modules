using Re.GameKit;

namespace Re.Module.Library.Install;

/// <summary>Read-only verification and ownership-scoped removal for a recorded install. Uninstall
/// never walks the install root looking for things to delete: it removes only the entries in the
/// ownership manifest and reports every other path as kept.</summary>
internal static class LibraryInstallerMaintenance
{
    private static readonly StringComparer Paths =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

    internal static LibraryInstallVerification Verify(
        LibraryInstallState state,
        InstallOwnershipManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(manifest);
        var root = Path.GetFullPath(state.InstallRoot);
        var issues = new List<LibraryInstallVerificationIssue>();
        var missing = 0;
        var modified = 0;

        foreach (var entry in manifest.Entries)
        {
            if (!TryFullPath(root, entry.Path, out var full, out var unsafeReason))
            {
                issues.Add(new LibraryInstallVerificationIssue(
                    entry.Path, "unsafe", null, unsafeReason));
                continue;
            }

            try
            {
                if (entry.Kind == "directory")
                {
                    if (LibraryInstaller.IsLinked(full))
                    {
                        issues.Add(new LibraryInstallVerificationIssue(
                            entry.Path, "unsafe", "directory", "symbolic link"));
                        continue;
                    }

                    if (!Directory.Exists(full))
                    {
                        missing++;
                        issues.Add(new LibraryInstallVerificationIssue(
                            entry.Path, "missing", "directory", null));
                    }

                    continue;
                }

                if (entry.Kind is not ("file" or "symlink"))
                {
                    issues.Add(new LibraryInstallVerificationIssue(
                        entry.Path, "unsafe", "file or directory", entry.Kind));
                    continue;
                }

                if (LibraryInstaller.IsLinked(full))
                {
                    issues.Add(new LibraryInstallVerificationIssue(
                        entry.Path, "unsafe", "regular file", "symbolic link"));
                    continue;
                }

                if (!File.Exists(full))
                {
                    missing++;
                    issues.Add(new LibraryInstallVerificationIssue(
                        entry.Path, "missing", "file", null));
                    continue;
                }

                var size = new FileInfo(full).Length;
                var hash = entry.Hash is null ? null : InstallOwnershipTracker.HashOf(full);
                var sizeMatches = entry.Hash is null ? entry.Size == 0 || entry.Size == size
                    : entry.Size == size;
                var hashMatches = entry.Hash is null
                    || string.Equals(entry.Hash, hash, StringComparison.OrdinalIgnoreCase);
                if (!sizeMatches || !hashMatches)
                {
                    modified++;
                    issues.Add(new LibraryInstallVerificationIssue(
                        entry.Path,
                        "modified",
                        Describe(entry),
                        $"size {size}, sha256 {hash ?? "unavailable"}"));
                }
            }
            catch (Exception exception) when (exception is IOException
                or UnauthorizedAccessException)
            {
                issues.Add(new LibraryInstallVerificationIssue(
                    entry.Path, "unreadable", null, exception.Message));
            }
        }

        var ownedPaths = manifest.Entries
            .Select(entry => entry.Path)
            .ToHashSet(Paths);
        var unowned = 0;
        foreach (var path in Tree(root))
        {
            if (ownedPaths.Contains(path))
                continue;
            unowned++;
            issues.Add(new LibraryInstallVerificationIssue(path, "unowned"));
        }

        var clean = missing == 0
            && modified == 0
            && !issues.Any(issue => issue.Kind is "unsafe" or "unreadable");
        return new LibraryInstallVerification(
            state.RecipeId,
            state.Name,
            root,
            state.Status,
            clean,
            manifest.Entries.Count(entry => entry.Kind != "directory"),
            manifest.Entries.Count(entry => entry.Kind == "directory"),
            missing,
            modified,
            unowned,
            issues,
            manifest.Unverifiable);
    }

    internal static LibraryInstallUninstallResult Uninstall(
        LibraryInstallState state,
        InstallOwnershipManifest manifest,
        bool apply)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(manifest);
        var root = Path.GetFullPath(state.InstallRoot);
        var next = Next(state);
        if (!Directory.Exists(root))
        {
            return new LibraryInstallUninstallResult(
                true,
                !apply,
                state.RecipeId,
                root,
                apply ? "removed" : "planned",
                [],
                [],
                "The install root was already missing; only the install record remains.",
                next);
        }

        if (LibraryInstaller.IsLinked(root))
        {
            throw new InstallerException(
                InstallerErrors.PathEscape,
                $"Refusing to uninstall through a symbolic link: {root}");
        }

        var owned = Validate(root, manifest);
        if (!apply)
        {
            var planned = owned
                .Select(path => path.Entry.Path)
                .OrderBy(path => path, StringComparer.Ordinal)
                .ToArray();
            return new LibraryInstallUninstallResult(
                true,
                true,
                state.RecipeId,
                root,
                "planned",
                planned,
                Unowned(root, owned),
                null,
                next);
        }

        var removed = new List<string>();
        var kept = new List<string>();
        var failures = new List<string>();
        foreach (var (entry, full) in owned.Where(path =>
            path.Entry.Kind != "directory" && !IsStateEntry(path.Entry)))
        {
            try
            {
                if (!File.Exists(full))
                    continue;
                if (LibraryInstaller.IsLinked(full))
                {
                    failures.Add(entry.Path + ": symbolic link");
                    kept.Add(entry.Path);
                    continue;
                }

                File.Delete(full);
                removed.Add(entry.Path);
            }
            catch (Exception exception) when (exception is IOException
                or UnauthorizedAccessException)
            {
                failures.Add(entry.Path + ": " + exception.Message);
                kept.Add(entry.Path);
            }
        }

        foreach (var (entry, full) in owned
            .Where(path => path.Entry.Kind == "directory")
            .OrderByDescending(path => path.Entry.Path.Count(character => character == '/'))
            .ThenBy(path => path.Entry.Path, StringComparer.Ordinal))
        {
            try
            {
                if (!Directory.Exists(full))
                    continue;
                if (LibraryInstaller.IsLinked(full))
                {
                    failures.Add(entry.Path + ": symbolic link");
                    kept.Add(entry.Path);
                    continue;
                }

                if (Directory.EnumerateFileSystemEntries(full).Any())
                {
                    kept.Add(entry.Path);
                    continue;
                }

                Directory.Delete(full);
                removed.Add(entry.Path);
            }
            catch (Exception exception) when (exception is IOException
                or UnauthorizedAccessException)
            {
                failures.Add(entry.Path + ": " + exception.Message);
                kept.Add(entry.Path);
            }
        }

        // Snapshot unowned paths before state files disappear. A walk failure must leave the
        // manifest in place so a retry can still identify the remaining tree.
        IReadOnlyList<string> unowned;
        try
        {
            unowned = Unowned(root, owned);
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException)
        {
            unowned = [];
            failures.Add("unowned scan: " + exception.Message);
        }

        if (failures.Count == 0)
        {
            // The manifest and journal go last: a failure below leaves the ownership record in
            // place so a retry can still identify every remaining owned path.
            foreach (var (entry, full) in owned
                .Where(path => IsStateEntry(path.Entry))
                .OrderBy(path => path.Entry.Path.EndsWith(
                    "ownership.json", StringComparison.Ordinal) ? 1 : 0))
            {
                try
                {
                    if (!File.Exists(full))
                        continue;
                    File.Delete(full);
                    removed.Add(entry.Path);
                }
                catch (Exception exception) when (exception is IOException
                    or UnauthorizedAccessException)
                {
                    failures.Add(entry.Path + ": " + exception.Message);
                    kept.Add(entry.Path);
                }
            }
        }
        else
        {
            kept.AddRange(owned
                .Where(path => IsStateEntry(path.Entry))
                .Select(path => path.Entry.Path));
        }

        RemoveEmptyRook(root, removed, kept);
        foreach (var path in unowned)
        {
            if (!removed.Contains(path, Paths))
                kept.Add(path);
        }

        var warnings = new List<string>();
        try
        {
            if (Directory.Exists(root)
                && !LibraryInstaller.IsLinked(root)
                && !Directory.EnumerateFileSystemEntries(root).Any())
            {
                Directory.Delete(root);
                removed.Add(".");
            }
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException)
        {
            // The owned tree is gone; a remaining empty root is cleanup noise, not a reason to
            // leave an unretryable install record without its manifest.
            warnings.Add("empty install root could not be removed: " + exception.Message);
        }

        if (failures.Count > 0)
            warnings.Insert(0, "Some owned paths could not be removed: "
                + string.Join("; ", failures));
        if (state.GameId is { Length: > 0 } gameId && failures.Count == 0)
        {
            warnings.Add($"The game entry '{gameId}' was not removed; run "
                + $"'rl library remove {gameId} --yes' to remove it.");
        }

        var warning = warnings.Count == 0 ? null : string.Join(" ", warnings);

        return new LibraryInstallUninstallResult(
            true,
            false,
            state.RecipeId,
            root,
            failures.Count == 0 ? "removed" : "partial",
            removed,
            kept.Distinct(Paths).OrderBy(path => path, StringComparer.Ordinal).ToArray(),
            warning,
            next);
    }

    private static List<(InstallOwnedEntry Entry, string Full)> Validate(
        string root,
        InstallOwnershipManifest manifest)
    {
        var owned = new List<(InstallOwnedEntry Entry, string Full)>(manifest.Entries.Count);
        foreach (var entry in manifest.Entries)
        {
            if (!PathSafety.TryRelative(entry.Path, out var normalized)
                || !normalized.Equals(entry.Path, StringComparison.Ordinal))
            {
                throw new InstallerException(
                    InstallerErrors.OwnershipInvalid,
                    $"The ownership manifest contains an unsafe path '{entry.Path}'.");
            }

            if (entry.Kind is not ("file" or "directory" or "symlink"))
            {
                throw new InstallerException(
                    InstallerErrors.OwnershipInvalid,
                    $"The ownership manifest has an unknown kind '{entry.Kind}' for "
                    + $"'{entry.Path}'.");
            }

            var full = LibraryInstaller.Resolve(root, entry.Path);
            try
            {
                LibraryInstaller.EnsureNoLinkedDestinationParent(
                    root, Path.GetDirectoryName(full)!);
            }
            catch (PathSafetyException exception)
            {
                throw new InstallerException(InstallerErrors.PathEscape, exception.Message);
            }

            if (LibraryInstaller.IsLinked(full))
            {
                throw new InstallerException(
                    InstallerErrors.PathEscape,
                    $"Refusing to remove a symbolic link: {entry.Path}");
            }

            if (entry.Kind == "directory" && File.Exists(full))
            {
                throw new InstallerException(
                    InstallerErrors.OwnershipConflict,
                    $"Owned directory '{entry.Path}' is now a file.");
            }

            if (entry.Kind != "directory" && Directory.Exists(full))
            {
                throw new InstallerException(
                    InstallerErrors.OwnershipConflict,
                    $"Owned file '{entry.Path}' is now a directory.");
            }

            owned.Add((entry, full));
        }

        return owned;
    }

    private static bool IsStateEntry(InstallOwnedEntry entry) =>
        entry.Path is ".rook/install.json" or ".rook/ownership.json";

    private static void RemoveEmptyRook(
        string root,
        ICollection<string> removed,
        ICollection<string> kept)
    {
        var rook = Path.Combine(root, ".rook");
        try
        {
            if (!Directory.Exists(rook) || LibraryInstaller.IsLinked(rook))
                return;
            if (Directory.EnumerateFileSystemEntries(rook).Any())
            {
                kept.Add(".rook");
                return;
            }

            Directory.Delete(rook);
            removed.Add(".rook");
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException)
        {
            kept.Add(".rook");
        }
    }

    private static IReadOnlyList<string> Unowned(
        string root,
        IReadOnlyList<(InstallOwnedEntry Entry, string Full)> owned)
    {
        var ownedPaths = owned.Select(path => path.Entry.Path).ToHashSet(Paths);
        return Tree(root)
            .Where(path => !ownedPaths.Contains(path))
            .ToArray();
    }

    private static IEnumerable<string> Tree(string root)
    {
        if (!Directory.Exists(root) || LibraryInstaller.IsLinked(root))
            yield break;
        foreach (var child in Directory.EnumerateFileSystemEntries(root))
        {
            var name = Path.GetFileName(child);
            if (name.Equals(".rook", StringComparison.Ordinal))
                continue;
            foreach (var path in Walk(child, name))
                yield return path;
        }
    }

    private static IEnumerable<string> Walk(string full, string relative)
    {
        yield return relative;
        if (!Directory.Exists(full) || LibraryInstaller.IsLinked(full))
            yield break;
        foreach (var child in Directory.EnumerateFileSystemEntries(full))
        {
            var name = Path.GetFileName(child);
            foreach (var path in Walk(child, relative + "/" + name))
                yield return path;
        }
    }

    private static bool TryFullPath(
        string root,
        string relative,
        out string full,
        out string? reason)
    {
        full = "";
        reason = null;
        if (!PathSafety.TryRelative(relative, out var normalized)
            || !normalized.Equals(relative, StringComparison.Ordinal))
        {
            reason = "unsafe relative path";
            return false;
        }

        try
        {
            full = LibraryInstaller.Resolve(root, relative);
            LibraryInstaller.EnsureNoLinkedDestinationParent(root, Path.GetDirectoryName(full)!);
            return true;
        }
        catch (Exception exception) when (exception is InstallerException
            or PathSafetyException)
        {
            reason = exception.Message;
            return false;
        }
    }

    private static string Describe(InstallOwnedEntry entry) =>
        entry.Hash is null
            ? $"size {entry.Size}"
            : $"size {entry.Size}, sha256 {entry.Hash}";

    private static string? Next(LibraryInstallState state) =>
        state.GameId is { Length: > 0 } gameId
            ? $"rl library remove {gameId} --yes"
            : "rl library list";
}
