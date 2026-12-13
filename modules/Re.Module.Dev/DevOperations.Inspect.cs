using System.Globalization;
using System.Text.Json;
using Re.Vocab.Core;

namespace Re.Module.Dev;

internal sealed partial class DevOperations
{
    private static readonly HashSet<string> InspectSkipDirectories = new(StringComparer.Ordinal)
    {
        "bin", "obj", ".git", "artifacts", "node_modules", ".vs",
    };

    private ProductCommandResult Inspect(DevInspectInput input)
    {
        if (string.IsNullOrWhiteSpace(input.Project))
            return ProductCommandResult.Failure("dev inspect needs a module directory or package.");
        var path = Path.GetFullPath(input.Project);
        if (!Directory.Exists(path) && !File.Exists(path))
            return ProductCommandResult.Failure($"'{path}' does not exist.");
        if (File.Exists(path)
            && !path.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase))
        {
            return ProductCommandResult.Failure(
                "dev inspect accepts a module directory or a .tar.gz package.");
        }

        DevWorkspace? workspace = null;
        try
        {
            string manifestPath;
            string source;
            string? package = null;
            string? sha256 = null;
            long bytes;
            int files;
            var skipBuildOutput = Directory.Exists(path);
            if (skipBuildOutput)
            {
                manifestPath = Path.Combine(path, "module.json");
                source = path;
                (files, bytes) = CountFiles(path, skipBuildOutput);
            }
            else
            {
                workspace = DevWorkspace.Create(keep: false);
                package = path;
                source = path;
                var moduleId = workspace.Extract(path);
                var moduleRoot = Path.Combine(workspace.Modules, moduleId);
                manifestPath = Path.Combine(moduleRoot, "module.json");
                sha256 = DevWorkspace.Sha256(path);
                bytes = new FileInfo(path).Length;
                (files, _) = CountFiles(moduleRoot, skipBuildOutput: false);
            }

            if (!File.Exists(manifestPath))
                return ProductCommandResult.Failure($"'{manifestPath}' is missing module.json.");

            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(File.ReadAllText(manifestPath));
            }
            catch (Exception exception) when (exception is IOException or JsonException)
            {
                return ProductCommandResult.Failure($"module.json is not valid JSON: {exception.Message}");
            }

            using (document)
            {
                var manifest = document.RootElement;
                if (manifest.ValueKind != JsonValueKind.Object)
                    return ProductCommandResult.Failure("module.json must be an object.");

                var id = ReadText(manifest, "id");
                var version = ReadText(manifest, "version");
                var kind = ReadText(manifest, "kind");
                var distribution = ReadText(manifest, "distribution");
                var execution = ReadText(manifest, "execution");
                var assembly = ReadText(manifest, "assembly");
                var entry = ReadText(manifest, "entry");
                var minimum = ReadInteger(manifest, "minHostApi");
                var capabilities = ReadStrings(manifest, "capabilities");
                var dependencies = ReadStrings(manifest, "after");
                var permissions = ReadStrings(manifest, "permissions");
                var games = ReadGames(manifest);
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

                var next = package is null
                    ? $"rl module pack \"{path}\""
                    : $"rl module verify \"{path}\"";
                var fields = new List<ResultField>
                {
                    new("Module", id ?? "(missing)"),
                    new("Version", version ?? "(missing)"),
                    new("Kind", kind ?? "(missing)"),
                    new("Distribution", distribution ?? "(missing)"),
                    new("Execution", execution ?? "(default)"),
                    new("Assembly", assembly ?? "(missing)"),
                    new("Entry", entry ?? "(missing)"),
                    new("Host API", minimum?.ToString(CultureInfo.InvariantCulture) ?? "(missing)"),
                    new("Capabilities", capabilities.Count == 0 ? "(none)" : string.Join(", ", capabilities)),
                    new("Dependencies", dependencies.Count == 0 ? "(none)" : string.Join(", ", dependencies)),
                    new("Permissions", permissions.Count == 0 ? "(none)" : string.Join(", ", permissions)),
                    new("Games", games.Count == 0 ? "(none)" : string.Join(", ", games)),
                    new("Settings", settings.ToString(CultureInfo.InvariantCulture)),
                    new("Format", package is null ? "source" : "package"),
                    new("Source", source),
                    new("SHA256", sha256 ?? "(not hashed; source tree)"),
                    new("Bytes", bytes.ToString(CultureInfo.InvariantCulture)),
                    new("Files", files.ToString(CultureInfo.InvariantCulture)),
                    new("Signature", signed ? "present" : "unsigned"),
                    new("Next", next),
                };
                foreach (var issue in issues)
                    fields.Add(new ResultField("Issue", issue));
                return new ProductCommandResult(
                    true,
                    fields,
                    new DevInspectView(
                        id,
                        version,
                        kind,
                        distribution,
                        execution,
                        assembly,
                        entry,
                        minimum,
                        capabilities,
                        dependencies,
                        permissions,
                        games,
                        settings,
                        source,
                        package,
                        sha256,
                        bytes,
                        files,
                        signed,
                        issues,
                        next));
            }
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or InvalidDataException
                or JsonException)
        {
            return ProductCommandResult.Failure($"Could not inspect the module: {exception.Message}");
        }
        finally
        {
            workspace?.Dispose();
        }
    }

    private static (int Files, long Bytes) CountFiles(string root, bool skipBuildOutput)
    {
        var files = 0;
        long bytes = 0;
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            if (skipBuildOutput)
            {
                var relative = Path.GetRelativePath(root, file);
                if (relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    .Any(part => InspectSkipDirectories.Contains(part)))
                {
                    continue;
                }
            }
            try
            {
                bytes += new FileInfo(file).Length;
                files++;
            }
            catch (IOException)
            {
            }
        }
        return (files, bytes);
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
                values.Add(id);
        }
        return values;
    }
}

/// <summary>The static facts one source tree or package declares.</summary>
internal sealed record DevInspectView(
    string? Module,
    string? Version,
    string? Kind,
    string? Distribution,
    string? Execution,
    string? Assembly,
    string? Entry,
    int? MinHostApi,
    IReadOnlyList<string> Capabilities,
    IReadOnlyList<string> Dependencies,
    IReadOnlyList<string> Permissions,
    IReadOnlyList<string> Games,
    int Settings,
    string Source,
    string? Package,
    string? Sha256,
    long Bytes,
    int Files,
    bool Signed,
    IReadOnlyList<string> Issues,
    string Next);
