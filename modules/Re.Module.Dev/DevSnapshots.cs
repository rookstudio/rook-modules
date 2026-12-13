using System.Security.Cryptography;
using System.Text.Json;

namespace Re.Module.Dev;

/// <summary>One dependency in the host's normalized form. A schema-4 <c>requires</c> entry keeps
/// its range and optionality; legacy <c>after</c> and <c>afterOptional</c> ids become <c>*</c>
/// requirements, just as the loader normalizes them.</summary>
internal sealed record DevRequirement(string Id, string Range, bool Optional)
{
    public string Display => Optional ? $"{Id} {Range} (optional)" : $"{Id} {Range}";
}

/// <summary>The manifest facts one module source tree or package declares.</summary>
internal sealed record DevManifestFacts(
    string? Module,
    string? Version,
    int SchemaVersion,
    string? Kind,
    string? Distribution,
    string? Execution,
    string? Assembly,
    string? Entry,
    int? MinHostApi,
    int? ContractVersion,
    IReadOnlyList<string> Capabilities,
    IReadOnlyList<DevRequirement> Requirements,
    IReadOnlyList<string> Permissions,
    IReadOnlyList<string> Games,
    IReadOnlyList<string> Platforms,
    int Settings,
    bool Signed,
    IReadOnlyList<string> Issues);

/// <summary>One static module snapshot. Digests are relative paths with '/' separators and are
/// empty when the caller only needs manifest facts.</summary>
internal sealed record DevSnapshot(
    string Source,
    string? Package,
    string Format,
    string? Sha256,
    long Bytes,
    int Files,
    DevManifestFacts Manifest,
    IReadOnlyDictionary<string, string> Digests);

/// <summary>Reads a module directory or .tar.gz without loading or executing its code. Archives are
/// unpacked into a temporary workspace that is removed before returning.</summary>
internal static class DevSnapshots
{
    private static readonly HashSet<string> SkipDirectories = new(StringComparer.Ordinal)
    {
        "bin", "obj", ".git", "artifacts", "node_modules", ".vs",
    };

    public static DevSnapshot Read(string value, bool hashFiles)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        var path = Path.GetFullPath(value);
        if (!Directory.Exists(path) && !File.Exists(path))
            throw new InvalidDataException($"'{path}' does not exist.");
        if (File.Exists(path)
            && !path.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                "A module snapshot accepts a directory or a .tar.gz package.");
        }

        if (Directory.Exists(path))
        {
            var (files, bytes, digests) = Scan(path, skipBuildOutput: true, hashFiles);
            return new DevSnapshot(
                path,
                null,
                "source",
                null,
                bytes,
                files,
                ReadManifest(Path.Combine(path, "module.json")),
                digests);
        }

        using var workspace = DevWorkspace.Create(keep: false);
        var moduleId = workspace.Extract(path);
        var moduleRoot = Path.Combine(workspace.Modules, moduleId);
        var (moduleFiles, _, moduleDigests) = Scan(
            moduleRoot, skipBuildOutput: false, hashFiles);
        return new DevSnapshot(
            path,
            path,
            "package",
            DevWorkspace.Sha256(path),
            new FileInfo(path).Length,
            moduleFiles,
            ReadManifest(Path.Combine(moduleRoot, "module.json")),
            moduleDigests);
    }

    internal static DevManifestFacts ReadManifest(string manifestPath)
    {
        if (!File.Exists(manifestPath))
            throw new InvalidDataException($"'{manifestPath}' is missing module.json.");

        using var document = JsonDocument.Parse(File.ReadAllText(manifestPath));
        var manifest = document.RootElement;
        if (manifest.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("module.json must be an object.");

        var id = ReadText(manifest, "id");
        var version = ReadText(manifest, "version");
        var schema = ReadInteger(manifest, "schemaVersion") ?? 1;
        var kind = ReadText(manifest, "kind");
        var distribution = ReadText(manifest, "distribution");
        var execution = ReadText(manifest, "execution");
        var assembly = ReadText(manifest, "assembly");
        var entry = ReadText(manifest, "entry");
        var minimum = ReadInteger(manifest, "minHostApi");
        var contract = ReadInteger(manifest, "contractVersion");
        var capabilities = ReadStrings(manifest, "capabilities");
        var permissions = ReadStrings(manifest, "permissions");
        var games = ReadGames(manifest);
        var platforms = ReadStrings(manifest, "platforms");
        var settings = manifest.TryGetProperty("settings", out var settingValue)
            && settingValue.ValueKind == JsonValueKind.Array
                ? settingValue.GetArrayLength()
                : 0;
        var signed = !string.IsNullOrWhiteSpace(ReadText(manifest, "signature"));
        var issues = new List<string>();
        if (id is null)
            issues.Add("id is missing");
        if (version is null)
            issues.Add("version is missing");
        if (schema is < 1 or > 4)
            issues.Add("schemaVersion must be 1, 2, 3 or 4");
        if (kind is not ("game" or "extension"))
            issues.Add("kind must be game or extension");
        if (assembly is null)
            issues.Add("assembly is missing");
        if (entry is null)
            issues.Add("entry is missing");
        if (minimum is null or < 1)
            issues.Add("minHostApi must be a positive integer");
        if (kind == "game" && games.Count == 0)
            issues.Add("a game must declare contributes.games");
        if (kind == "extension" && games.Count > 0)
            issues.Add("an extension must not declare contributes.games");
        var requirements = ReadRequirements(manifest, schema, issues);

        return new DevManifestFacts(
            id,
            version,
            schema,
            kind,
            distribution,
            execution,
            assembly,
            entry,
            minimum,
            contract,
            capabilities,
            requirements,
            permissions,
            games,
            platforms,
            settings,
            signed,
            issues);
    }

    /// <summary>Legacy <c>after</c> and <c>afterOptional</c> ids fold into the same sorted list as
    /// schema-4 <c>requires</c> entries, matching the loader's normalization.</summary>
    private static IReadOnlyList<DevRequirement> ReadRequirements(
        JsonElement manifest,
        int schema,
        ICollection<string> issues)
    {
        var requirements = new List<DevRequirement>();
        if (manifest.TryGetProperty("requires", out var requires))
        {
            if (requires.ValueKind != JsonValueKind.Array)
            {
                issues.Add("requires must be an array of { id, range, optional }");
            }
            else
            {
                foreach (var entry in requires.EnumerateArray())
                {
                    if (entry.ValueKind != JsonValueKind.Object)
                    {
                        issues.Add("requires entries must be objects with id, range, optional");
                        continue;
                    }
                    var id = ReadText(entry, "id");
                    if (string.IsNullOrWhiteSpace(id))
                    {
                        issues.Add("requires entry is missing id");
                        continue;
                    }
                    var range = ReadText(entry, "range");
                    var optional = entry.TryGetProperty("optional", out var optionalValue)
                        && optionalValue.ValueKind == JsonValueKind.True;
                    requirements.Add(new DevRequirement(
                        id.Trim(),
                        string.IsNullOrWhiteSpace(range) ? "*" : range.Trim(),
                        optional));
                }
            }
            if (schema < 4)
                issues.Add("requires requires schemaVersion 4");
        }

        foreach (var id in ReadStrings(manifest, "after"))
            requirements.Add(new DevRequirement(id, "*", false));
        if (schema >= 2)
        {
            foreach (var id in ReadStrings(manifest, "afterOptional"))
                requirements.Add(new DevRequirement(id, "*", true));
        }
        return requirements.OrderBy(requirement => requirement.Id, StringComparer.Ordinal).ToArray();
    }

    /// <summary>The non-optional requirements a registry entry must offer. The registry dependency
    /// model carries a range but no optionality, and its dependencies are installed eagerly, so
    /// optional ordering hints stay out. One id appears once, preferring a declared range.</summary>
    public static IReadOnlyList<DevRequirement> RegistryRequirements(
        IReadOnlyList<DevRequirement> requirements)
    {
        var byId = new Dictionary<string, DevRequirement>(StringComparer.Ordinal);
        foreach (var requirement in requirements)
        {
            if (requirement.Optional)
                continue;
            if (byId.TryGetValue(requirement.Id, out var existing)
                && !string.Equals(existing.Range, "*", StringComparison.Ordinal))
            {
                continue;
            }
            byId[requirement.Id] = requirement;
        }
        return byId.Values.OrderBy(requirement => requirement.Id, StringComparer.Ordinal).ToArray();
    }

    private static (int Files, long Bytes, IReadOnlyDictionary<string, string> Digests) Scan(
        string root,
        bool skipBuildOutput,
        bool hashFiles)
    {
        var files = 0;
        long bytes = 0;
        var digests = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(root, file);
            if (skipBuildOutput
                && relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    .Any(part => SkipDirectories.Contains(part)))
            {
                continue;
            }

            try
            {
                bytes += new FileInfo(file).Length;
                files++;
                if (hashFiles)
                {
                    using var stream = File.OpenRead(file);
                    digests[relative.Replace(Path.DirectorySeparatorChar, '/')] =
                        Convert.ToHexStringLower(SHA256.HashData(stream));
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
        return (files, bytes, digests);
    }

    private static string? ReadText(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static int? ReadInteger(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt32(out var number)
            ? number
            : null;

    private static IReadOnlyList<string> ReadStrings(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Array)
            return [];
        var values = new List<string>();
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } text)
                values.Add(text);
        }
        return values;
    }

    private static IReadOnlyList<string> ReadGames(JsonElement manifest)
    {
        if (!manifest.TryGetProperty("contributes", out var contributes)
            || contributes.ValueKind != JsonValueKind.Object
            || !contributes.TryGetProperty("games", out var games)
            || games.ValueKind != JsonValueKind.Array)
        {
            return [];
        }
        var values = new List<string>();
        foreach (var game in games.EnumerateArray())
        {
            if (game.ValueKind == JsonValueKind.String && game.GetString() is { Length: > 0 } id)
            {
                values.Add(id);
            }
            else if (game.ValueKind == JsonValueKind.Object
                && ReadText(game, "id") is { Length: > 0 } objectId)
            {
                values.Add(objectId);
            }
        }
        return values;
    }
}
