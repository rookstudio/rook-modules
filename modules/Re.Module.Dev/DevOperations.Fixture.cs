using System.Text.Json.Nodes;
using Re.Vocab.Core;

namespace Re.Module.Dev;

internal sealed partial class DevOperations
{
    private ProductCommandResult FixtureList()
    {
        if (info.ActiveRoot is null)
            return ProductCommandResult.Failure("dev fixture requires an isolated profile.");
        if (!DevFixtures.IsInstalled(info.ProductData))
        {
            return new ProductCommandResult(
                true,
                [
                    new ResultField("Fixture", "(none)"),
                    new ResultField("Available", string.Join(", ", DevFixtures.Available)),
                    new ResultField("Next", "rl --profile <root> dev fixture install fake-game"),
                ],
                new DevFixtureListView(null, DevFixtures.Available.ToArray(), null));
        }

        var root = DevFixtures.ModuleRoot(info.ProductData);
        return new ProductCommandResult(
            true,
            [
                new ResultField("Fixture", DevFixtures.ModuleId),
                new ResultField("Status", "installed"),
                new ResultField("Path", root),
                new ResultField("Available", string.Join(", ", DevFixtures.Available)),
                new ResultField("Next", "start a new rl process to load the fixture"),
            ],
            new DevFixtureListView(DevFixtures.ModuleId, DevFixtures.Available.ToArray(), root));
    }

    private ProductCommandResult FixtureInstall(DevFixtureInstallInput input)
    {
        if (info.ActiveRoot is null)
            return ProductCommandResult.Failure("dev fixture install requires an isolated profile.");
        if (!DevFixtures.TryNormalize(input.Name ?? string.Empty, out var fixture))
        {
            return ProductCommandResult.Failure(
                $"Unknown fixture '{input.Name}'. Available: {string.Join(", ", DevFixtures.Available)}.");
        }

        var source = Path.GetDirectoryName(typeof(DevModule).Assembly.Location);
        if (string.IsNullOrWhiteSpace(source) || !File.Exists(Path.Combine(source, "module.json")))
        {
            return ProductCommandResult.Failure(
                "The dev package does not expose its own module directory; reinstall the package.");
        }
        var destination = DevFixtures.ModuleRoot(info.ProductData);
        if (string.Equals(
                Path.GetFullPath(source),
                Path.GetFullPath(destination),
                StringComparison.Ordinal))
        {
            return ProductCommandResult.Failure("The fixture root would overwrite the dev module.");
        }

        try
        {
            if (Directory.Exists(destination))
                Directory.Delete(destination, recursive: true);
            DevWorkspace.CopyDirectory(source, destination);
            var sourceManifest = JsonNode.Parse(File.ReadAllText(Path.Combine(source, "module.json")));
            var version = TextOf(sourceManifest?["version"]) ?? "1.0.0";
            var manifest = new JsonObject
            {
                ["schemaVersion"] = 1,
                ["kind"] = "extension",
                ["distribution"] = "registry",
                ["version"] = version,
                ["id"] = DevFixtures.ModuleId,
                ["assembly"] = "Re.Module.Dev.Fixtures.dll",
                ["entry"] = "Re.Module.Dev.Fixtures.DevFixtureModule",
                ["minHostApi"] = 3,
                ["capabilities"] = new JsonArray(
                    "fixture:fake-game",
                    "fixture:content",
                    "fixture:account",
                    "fixture:versions",
                    "fixture:update",
                    "fixture:verify"),
            };
            File.WriteAllText(
                Path.Combine(destination, DevFixtures.ManifestFile),
                manifest.ToJsonString(new System.Text.Json.JsonSerializerOptions
                {
                    WriteIndented = true,
                }) + "\n");
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            return ProductCommandResult.Failure($"Could not install the fixture: {exception.Message}");
        }

        return new ProductCommandResult(
            true,
            [
                new ResultField("Fixture", fixture),
                new ResultField("Module", DevFixtures.ModuleId),
                new ResultField("Path", destination),
                new ResultField("Version", ReadVersion(destination)),
                new ResultField("Next", "start a new rl process; the production loader composes it"),
            ],
            new DevFixtureView(fixture, DevFixtures.ModuleId, destination, true));
    }

    private ProductCommandResult FixtureRemove(DevFixtureRemoveInput input)
    {
        if (info.ActiveRoot is null)
            return ProductCommandResult.Failure("dev fixture remove requires an isolated profile.");
        var name = string.IsNullOrWhiteSpace(input.Name) ? "all" : input.Name;
        if (name != "all" && !DevFixtures.TryNormalize(name, out _))
        {
            return ProductCommandResult.Failure(
                $"Unknown fixture '{name}'. Use a fixture name or 'all'.");
        }

        var root = DevFixtures.ModuleRoot(info.ProductData);
        var existed = Directory.Exists(root);
        try
        {
            if (existed)
                Directory.Delete(root, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return ProductCommandResult.Failure($"Could not remove the fixture: {exception.Message}");
        }

        return new ProductCommandResult(
            true,
            [
                new ResultField("Fixture", name),
                new ResultField("Status", existed ? "removed" : "not installed"),
                new ResultField("Path", root),
                new ResultField("Next", "start a new rl process to unload it"),
            ],
            new DevFixtureView(name, DevFixtures.ModuleId, root, false));
    }

    private static string? TextOf(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static string ReadVersion(string root)
    {
        try
        {
            var manifest = JsonNode.Parse(
                File.ReadAllText(Path.Combine(root, DevFixtures.ManifestFile)));
            return TextOf(manifest?["version"]) ?? "(unknown)";
        }
        catch (Exception exception) when (
            exception is IOException or System.Text.Json.JsonException)
        {
            return "(unknown)";
        }
    }
}

internal sealed record DevFixtureView(
    string Fixture,
    string Module,
    string Path,
    bool Installed)
{
    public int PayloadSchemaVersion { get; init; } = DevPayload.SchemaVersion;
}

internal sealed record DevFixtureListView(
    string? Installed,
    string[] Available,
    string? Path)
{
    public int PayloadSchemaVersion { get; init; } = DevPayload.SchemaVersion;
}
