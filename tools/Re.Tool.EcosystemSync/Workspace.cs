using System.Text;

namespace Re.Tool.EcosystemSync;

/// <summary>File layout and byte-level apply/check for one rook-modules checkout. The generator
/// owns packs/*.json and catalog/state.json, plus the source module's catalog/games.json; packs/index.json belongs
/// to scripts/build-pack-index.py and is never written here.</summary>
internal sealed class Workspace
{
    public Workspace(string root)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        Root = Path.GetFullPath(root);
        PacksDirectory = Path.Combine(Root, "modules", "Re.Module.Recipes", "packs");
        CatalogDirectory = Path.Combine(Root, "modules", "Re.Module.Recipes", "catalog");
        SourceCatalogDirectory = Path.Combine(
            Root, "modules", "Re.Module.Thunderstore", "catalog");
    }

    public string Root { get; }

    public string PacksDirectory { get; }

    public string CatalogDirectory { get; }

    /// <summary>The package-source module that owns the generated game catalog.</summary>
    public string SourceCatalogDirectory { get; }

    public string PackIndexPath => Path.Combine(PacksDirectory, "index.json");

    public string SnapshotPath => Path.Combine(CatalogDirectory, "ecosystem.json");

    public string LoadersPath => Path.Combine(CatalogDirectory, "loaders.json");

    public string OverridesPath => Path.Combine(CatalogDirectory, "overrides.json");

    public string CatalogPath => Path.Combine(SourceCatalogDirectory, "games.json");

    public string StatePath => Path.Combine(CatalogDirectory, "state.json");

    /// <summary>Reviewed 32x32 PNGs keyed by pack id. The directory is optional; a missing file
    /// means the generator keeps the deterministic identicon for that pack.</summary>
    public string ArtDirectory => Path.Combine(CatalogDirectory, "art");

    public string PackPath(string id) => Path.Combine(PacksDirectory, id + ".json");

    public bool HasSnapshot => File.Exists(SnapshotPath);

    public bool HasLoaders => File.Exists(LoadersPath);

    public string ReadOverridesText() =>
        ReadText(OverridesPath, "write modules/Re.Module.Recipes/catalog/overrides.json first");

    public SnapshotDocument ReadSnapshot() =>
        Parse<SnapshotDocument>(SnapshotPath, "ecosystem snapshot");

    public LoaderDocument ReadLoaders() =>
        Parse<LoaderDocument>(LoadersPath, "loader pins");

    public OverridesDocument ReadOverrides()
    {
        var overrides = Parse<OverridesDocument>(OverridesPath, "overrides");
        Throw(overrides.Validate(), "overrides");
        return overrides;
    }

    public StateDocument? ReadState() =>
        File.Exists(StatePath) ? Parse<StateDocument>(StatePath, "pack state") : null;

    public string? TryReadPack(string id)
    {
        var path = PackPath(id);
        return File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8) : null;
    }

    public IReadOnlyDictionary<string, string> ReadCurated(IEnumerable<string> ids)
    {
        var curated = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var id in ids)
        {
            var json = TryReadPack(id)
                ?? throw new SyncException($"curated pack '{id}' is missing at {PackPath(id)}.");
            curated.Add(id, json);
        }
        return curated;
    }

    public IReadOnlyList<string> PackIds() =>
        Directory.Exists(PacksDirectory)
            ? Directory.EnumerateFiles(PacksDirectory, "*.json")
                .Select(Path.GetFileNameWithoutExtension)
                .Where(id => id is not null && !string.Equals(id, "index", StringComparison.Ordinal))
                .Select(id => id!)
                .Order(StringComparer.Ordinal)
                .ToArray()
            : [];

    /// <summary>Writes the generated pack set, catalog and state; deletes stale generated packs.
    /// A hand-added pack file that is not curated is refused rather than deleted.</summary>
    public void Apply(
        SyncResult result,
        StateDocument? previousState,
        IReadOnlyCollection<string> curated,
        TextWriter output)
    {
        var curatedSet = new HashSet<string>(curated, StringComparer.Ordinal);
        var previous = previousState?.Packs?.Keys.ToHashSet(StringComparer.Ordinal) ?? [];
        var stale = previous
            .Where(id => !result.Packs.ContainsKey(id) && !curatedSet.Contains(id))
            .ToArray();
        var known = result.Packs.Keys
            .Concat(curatedSet)
            .Concat(stale)
            .ToHashSet(StringComparer.Ordinal);
        var unknown = PackIds().Where(id => !known.Contains(id)).ToArray();
        if (unknown.Length > 0)
        {
            throw new SyncException(
                "untracked pack files (add them to catalog/overrides.json curated or remove them): "
                + string.Join(", ", unknown));
        }

        Directory.CreateDirectory(PacksDirectory);
        Directory.CreateDirectory(CatalogDirectory);
        Directory.CreateDirectory(SourceCatalogDirectory);
        var written = 0;
        foreach (var (id, json) in result.Packs)
        {
            if (WriteIfChanged(PackPath(id), json))
                written++;
        }
        foreach (var id in stale)
        {
            var path = PackPath(id);
            if (File.Exists(path))
                File.Delete(path);
        }
        if (WriteIfChanged(CatalogPath, result.Catalog))
            written++;
        if (WriteIfChanged(StatePath, result.State))
            written++;
        output.WriteLine(
            $"ecosystem sync: {result.PackCount} generated, {result.CuratedCount} curated, "
            + $"{result.CatalogOnlyCount} catalog-only; {written} file(s) changed.");
        foreach (var warning in result.Warnings)
            output.WriteLine($"  warning: {warning}");
    }

    /// <summary>Returns every drift between the committed tree and the rebuilt bytes. Empty means
    /// the generated supply is exactly what the pinned inputs produce.</summary>
    public IReadOnlyList<string> Check(
        SyncResult result,
        StateDocument? previousState,
        IReadOnlyCollection<string> curated)
    {
        var drift = new List<string>();
        Compare(CatalogPath, result.Catalog, drift);
        Compare(StatePath, result.State, drift);
        foreach (var (id, json) in result.Packs)
            Compare(PackPath(id), json, drift);

        var curatedSet = new HashSet<string>(curated, StringComparer.Ordinal);
        foreach (var id in curatedSet.Where(id => !File.Exists(PackPath(id))))
            drift.Add($"{PackPath(id)}: curated pack is missing");
        var previous = previousState?.Packs?.Keys.ToHashSet(StringComparer.Ordinal) ?? [];
        var stale = previous
            .Where(id => !result.Packs.ContainsKey(id) && !curatedSet.Contains(id))
            .ToArray();
        foreach (var id in stale.Where(id => File.Exists(PackPath(id))))
            drift.Add($"{PackPath(id)}: stale generated pack is still present");
        var known = result.Packs.Keys
            .Concat(curatedSet)
            .Concat(stale)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var id in PackIds().Where(id => !known.Contains(id)))
            drift.Add($"{PackPath(id)}: untracked pack file");
        if (!File.Exists(PackIndexPath))
            drift.Add($"{PackIndexPath}: pack index is missing");
        return drift;
    }

    public void WriteSnapshot(string json) => WriteIfChanged(SnapshotPath, json);

    public void WriteLoaders(string json) => WriteIfChanged(LoadersPath, json);

    private static void Compare(string path, string expected, List<string> drift)
    {
        if (!File.Exists(path))
        {
            drift.Add($"{path}: missing");
            return;
        }
        var actual = File.ReadAllText(path, Encoding.UTF8);
        if (!string.Equals(actual, expected, StringComparison.Ordinal))
            drift.Add($"{path}: differs from the generated document");
    }

    private T Parse<T>(string path, string name)
    {
        if (!File.Exists(path))
            throw new SyncException($"{name}: {path} is missing.");
        return Json.Parse<T>(File.ReadAllText(path, Encoding.UTF8), name);
    }

    private static string ReadText(string path, string hint)
    {
        if (!File.Exists(path))
            throw new SyncException($"{path} is missing; {hint}.");
        return File.ReadAllText(path, Encoding.UTF8);
    }

    private static bool WriteIfChanged(string path, string content)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);
        if (File.Exists(path)
            && string.Equals(File.ReadAllText(path, Encoding.UTF8), content, StringComparison.Ordinal))
        {
            return false;
        }
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(temporary, path, overwrite: true);
        return true;
    }

    private static void Throw(IReadOnlyList<string> errors, string name)
    {
        if (errors.Count > 0)
            throw new SyncException($"{name}: {string.Join("; ", errors)}");
    }
}
