using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Re.GameKit;

namespace Re.Module.Library.Install;

/// <summary>One path the installer created below its install root.</summary>
internal sealed class InstallOwnedEntry
{
    public string Path { get; set; } = "";
    public string Kind { get; set; } = "";
    public long Size { get; set; }
    public string? Hash { get; set; }
}

/// <summary>The durable ownership manifest stored next to the install journal in
/// <c>.rook/ownership.json</c>. Ownership only ever lists paths the install itself created; files
/// that already existed when the install started are recorded as an external baseline and never
/// claimed.</summary>
internal sealed class InstallOwnershipManifest
{
    public int SchemaVersion { get; set; } = 1;
    public string RecipeId { get; set; } = "";
    public string InstallRoot { get; set; } = "";
    public DateTimeOffset RecordedAt { get; set; }
    public List<string> Unverifiable { get; set; } = [];
    public List<InstallOwnedEntry> Entries { get; set; } = [];
}

/// <summary>A snapshot of one path below the install root.</summary>
internal sealed record InstallOwnedSnapshot(string Kind, long Size, string? Hash);

/// <summary>Builds and persists the ownership manifest while an install runs. A step's effects are
/// captured from the paths it can touch, compared with the pre-install baseline, and committed
/// before the journal advances to the next step.</summary>
internal sealed class InstallOwnershipTracker
{
    internal const string ManifestPath = ".rook/ownership.json";
    internal const string JournalPath = ".rook/install.json";

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

    private static readonly StringComparer Paths =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    private readonly string _root;
    private readonly string _recipeId;
    private readonly List<string> _unverifiable;
    private readonly Dictionary<string, InstallOwnedEntry> _entries;
    private readonly HashSet<string> _baseline;

    private InstallOwnershipTracker(
        string root,
        string recipeId,
        List<string> unverifiable,
        Dictionary<string, InstallOwnedEntry> entries,
        HashSet<string> baseline)
    {
        _root = root;
        _recipeId = recipeId;
        _unverifiable = unverifiable;
        _entries = entries;
        _baseline = baseline;
    }

    internal static async Task<InstallOwnershipTracker> OpenAsync(
        string root,
        InstallRecipe recipe,
        CancellationToken ct)
    {
        var fullRoot = Path.GetFullPath(root);
        var manifest = Load(fullRoot) ?? new InstallOwnershipManifest();
        if (manifest.SchemaVersion != 1)
        {
            throw new InstallerException(
                InstallerErrors.OwnershipInvalid,
                $"Unsupported ownership manifest schema {manifest.SchemaVersion} in {fullRoot}.");
        }

        if (manifest.RecipeId.Length > 0
            && !manifest.RecipeId.Equals(recipe.Id, StringComparison.Ordinal))
        {
            throw new InstallerException(
                InstallerErrors.OwnershipConflict,
                $"The install root is owned by recipe '{manifest.RecipeId}', not '{recipe.Id}'.");
        }

        if (manifest.InstallRoot.Length > 0
            && !manifest.InstallRoot.Equals(fullRoot, PathComparison))
        {
            throw new InstallerException(
                InstallerErrors.OwnershipConflict,
                $"The ownership manifest belongs to {manifest.InstallRoot}, not {fullRoot}.");
        }

        manifest.RecipeId = recipe.Id;
        manifest.InstallRoot = fullRoot;
        manifest.RecordedAt = DateTimeOffset.UtcNow;
        manifest.Unverifiable = DescribeUnverifiable(recipe);

        var entries = new Dictionary<string, InstallOwnedEntry>(Paths);
        foreach (var entry in manifest.Entries)
        {
            if (!PathSafety.TryRelative(entry.Path, out var normalized)
                || !normalized.Equals(entry.Path, StringComparison.Ordinal))
            {
                throw new InstallerException(
                    InstallerErrors.OwnershipInvalid,
                    $"The ownership manifest contains an unsafe path '{entry.Path}'.");
            }

            entries[normalized] = entry;
        }

        AddInternal(entries, JournalPath);
        AddInternal(entries, ManifestPath);
        var baseline = BaselinePaths(fullRoot);
        var tracker = new InstallOwnershipTracker(
            fullRoot, recipe.Id, manifest.Unverifiable, entries, baseline);
        await tracker.SaveAsync(ct).ConfigureAwait(false);
        return tracker;
    }

    /// <summary>Records the paths a completed step created or replaced. Execute and wine steps run
    /// arbitrary programs, so their output stays outside ownership and is reported as
    /// unverifiable instead.</summary>
    internal async Task AfterStepAsync(
        InstallStep step,
        bool completed,
        CancellationToken ct)
    {
        var type = step.Type.Trim().ToLowerInvariant();
        // A download lands in RL_INSTALLER_CACHE, not below the install root; step.To is only the
        // artifact key used by extract, copy or move. The step that materializes the artifact
        // claims the root paths, so download itself has no ownership scope.
        if (type is "download" or "execute" or "wine")
            return;

        var after = new Dictionary<string, InstallOwnedSnapshot>(Paths);
        foreach (var scope in Scopes(step, type))
        {
            foreach (var pair in SnapshotScope(_root, scope))
                after[pair.Key] = pair.Value;
        }

        foreach (var (relative, snapshot) in after)
        {
            if (IsInternal(relative))
                continue;
            if (_entries.ContainsKey(relative) || !_baseline.Contains(relative))
            {
                _entries[relative] = new InstallOwnedEntry
                {
                    Path = relative,
                    Kind = snapshot.Kind,
                    Size = snapshot.Size,
                    Hash = snapshot.Hash,
                };
                ClaimParents(relative);
            }
        }

        if (completed && type == "move")
            PruneMoveSource(step.From!, step.To!);
        await SaveAsync(ct).ConfigureAwait(false);
    }

    internal async Task SaveAsync(CancellationToken ct)
    {
        var manifest = new InstallOwnershipManifest
        {
            RecipeId = _recipeId,
            InstallRoot = _root,
            RecordedAt = DateTimeOffset.UtcNow,
            Unverifiable = _unverifiable,
            Entries = _entries.Values
                .OrderBy(entry => entry.Path, StringComparer.Ordinal)
                .ToList(),
        };

        LibraryInstaller.EnsureDirectory(_root, Path.Combine(_root, ".rook"));
        using var set = new ConfinedFileSet(_root);
        set.Write(
            ManifestPath,
            Encoding.UTF8.GetBytes(JsonSerializer.Serialize(manifest, Json)));
        await set.CommitAsync(ct).ConfigureAwait(false);
    }

    internal static InstallOwnershipManifest? Load(string root)
    {
        var directory = Path.Combine(Path.GetFullPath(root), ".rook");
        if (!Directory.Exists(directory))
            return null;
        if (LibraryInstaller.IsLinked(directory))
        {
            throw new InstallerException(
                InstallerErrors.PathEscape,
                $"Refusing to read installer state through a symbolic link: {directory}");
        }

        var path = Path.Combine(directory, "ownership.json");
        if (!File.Exists(path))
            return null;
        if (LibraryInstaller.IsLinked(path))
        {
            throw new InstallerException(
                InstallerErrors.PathEscape,
                $"Refusing to read installer state through a symbolic link: {path}");
        }

        try
        {
            var manifest = JsonSerializer.Deserialize<InstallOwnershipManifest>(
                File.ReadAllText(path), Json);
            if (manifest is null)
            {
                throw new InstallerException(
                    InstallerErrors.OwnershipInvalid,
                    $"The ownership manifest is empty: {path}");
            }

            if (manifest.RecipeId is null || manifest.InstallRoot is null
                || manifest.Entries is null || manifest.Unverifiable is null)
            {
                throw new InstallerException(
                    InstallerErrors.OwnershipInvalid,
                    $"The ownership manifest is incomplete: {path}");
            }

            return manifest;
        }
        catch (Exception exception) when (exception is JsonException or IOException
            or UnauthorizedAccessException)
        {
            throw new InstallerException(
                InstallerErrors.OwnershipInvalid,
                $"Could not read the ownership manifest: {exception.Message}");
        }
    }

    private void ClaimParents(string relative)
    {
        var parent = relative;
        while (true)
        {
            var slash = parent.LastIndexOf('/');
            if (slash <= 0)
                return;
            parent = parent[..slash];
            if (IsInternal(parent) || _entries.ContainsKey(parent)
                || _baseline.Contains(parent))
            {
                continue;
            }

            var full = LibraryInstaller.Resolve(_root, parent);
            if (!Directory.Exists(full) || LibraryInstaller.IsLinked(full))
                continue;
            _entries[parent] = new InstallOwnedEntry
            {
                Path = parent,
                Kind = "directory",
                Size = 0,
                Hash = null,
            };
        }
    }

    private void PruneMoveSource(string from, string to)
    {
        var fromRelative = TryRelative(from);
        if (fromRelative is null or ".")
            return;
        var toRelative = TryRelative(to);
        if (toRelative is not null && Paths.Equals(fromRelative, toRelative))
            return;

        foreach (var key in _entries.Keys
            .Where(key => Paths.Equals(key, fromRelative)
                || key.StartsWith(fromRelative + "/", PathComparison))
            .ToArray())
        {
            _entries.Remove(key);
        }
    }

    private string? TryRelative(string value)
    {
        try
        {
            var full = LibraryInstaller.Resolve(_root, value);
            var relative = Path.GetRelativePath(_root, full).Replace('\\', '/');
            return relative == "." ? "." : relative;
        }
        catch (Exception exception) when (exception is InstallerException
            or PathSafetyException)
        {
            return null;
        }
    }

    private static IReadOnlyList<string> Scopes(InstallStep step, string type) => type switch
    {
        "extract" => [string.IsNullOrWhiteSpace(step.To) ? "." : step.To],
        "copy" => [step.To!],
        "move" => [step.From!, step.To!],
        "chmodx" => [step.Path!],
        "write_file" or "write_json" => [step.Path!],
        _ => [],
    };

    private static List<string> DescribeUnverifiable(InstallRecipe recipe)
    {
        var unverifiable = new List<string>();
        for (var stageIndex = 0; stageIndex < recipe.Stages.Count; stageIndex++)
        {
            var stage = recipe.Stages[stageIndex];
            for (var stepIndex = 0; stepIndex < stage.Steps.Count; stepIndex++)
            {
                var type = stage.Steps[stepIndex].Type.Trim().ToLowerInvariant();
                if (type is "execute" or "wine")
                {
                    unverifiable.Add(
                        $"{stage.Name} (stage {stageIndex + 1}, step {stepIndex + 1}, {type})");
                }
            }
        }

        return unverifiable;
    }

    private static void AddInternal(
        IDictionary<string, InstallOwnedEntry> entries,
        string path) =>
        entries.TryAdd(path, new InstallOwnedEntry
        {
            Path = path,
            Kind = "file",
            Size = 0,
            Hash = null,
        });

    private static bool IsInternal(string relative) =>
        relative.Equals(".rook", StringComparison.Ordinal)
        || relative.StartsWith(".rook/", StringComparison.Ordinal);

    private static HashSet<string> BaselinePaths(string root)
    {
        var paths = new HashSet<string>(Paths);
        if (!Directory.Exists(root))
            return paths;
        foreach (var entry in Directory.EnumerateFileSystemEntries(root))
        {
            var name = Path.GetFileName(entry);
            if (!IsInternal(name))
                CollectPaths(entry, name, paths);
        }

        return paths;
    }

    private static void CollectPaths(string full, string relative, ISet<string> paths)
    {
        paths.Add(relative);
        if (!Directory.Exists(full) || LibraryInstaller.IsLinked(full))
            return;
        foreach (var entry in Directory.EnumerateFileSystemEntries(full))
            CollectPaths(entry, relative + "/" + Path.GetFileName(entry), paths);
    }

    internal static Dictionary<string, InstallOwnedSnapshot> SnapshotScope(
        string root,
        string relative)
    {
        var snapshot = new Dictionary<string, InstallOwnedSnapshot>(Paths);
        var full = LibraryInstaller.Resolve(root, relative);
        if (!File.Exists(full) && !Directory.Exists(full))
            return snapshot;

        var normalized = Path.GetRelativePath(Path.GetFullPath(root), full)
            .Replace('\\', '/');
        if (normalized == ".")
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(full))
            {
                var name = Path.GetFileName(entry);
                if (IsInternal(name))
                    continue;
                Collect(entry, name, snapshot);
            }

            return snapshot;
        }

        if (IsInternal(normalized))
            return snapshot;
        Collect(full, normalized, snapshot);
        return snapshot;
    }

    private static void Collect(
        string full,
        string relative,
        IDictionary<string, InstallOwnedSnapshot> snapshot)
    {
        if (LibraryInstaller.IsLinked(full))
        {
            snapshot[relative] = new InstallOwnedSnapshot("symlink", 0, null);
            return;
        }

        if (Directory.Exists(full))
        {
            snapshot[relative] = new InstallOwnedSnapshot("directory", 0, null);
            foreach (var entry in Directory.EnumerateFileSystemEntries(full))
            {
                var name = Path.GetFileName(entry);
                Collect(entry, relative + "/" + name, snapshot);
            }

            return;
        }

        var size = SizeOf(full);
        snapshot[relative] = new InstallOwnedSnapshot("file", size, HashOf(full));
    }

    private static long SizeOf(string path)
    {
        try
        {
            return new FileInfo(path).Length;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    internal static string? HashOf(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            return Convert.ToHexStringLower(SHA256.HashData(stream));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
