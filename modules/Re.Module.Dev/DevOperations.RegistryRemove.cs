using System.Text.Json;
using System.Text.Json.Nodes;
using Re.Vocab.Core;

namespace Re.Module.Dev;

internal sealed partial class DevOperations
{
    private static ProductCommandResult RegistryRemove(DevRegistryRemoveInput input)
    {
        if (string.IsNullOrWhiteSpace(input.Registry)
            || string.IsNullOrWhiteSpace(input.Id))
        {
            return ProductCommandResult.Failure(
                "dev registry remove needs a registry directory and a module id.");
        }
        if (!SafeModuleId(input.Id))
            return ProductCommandResult.Failure($"'{input.Id}' is not a safe module id.");

        try
        {
            var registry = Path.GetFullPath(input.Registry);
            if (!Directory.Exists(registry))
                return ProductCommandResult.Failure($"'{registry}' is not a registry directory.");
            var modules = Path.Combine(registry, "modules");
            var entryPath = Path.Combine(modules, input.Id + ".json");
            if (!File.Exists(entryPath))
                return ProductCommandResult.Failure(
                    $"Registry entry '{entryPath}' does not exist.");

            var entryText = File.ReadAllText(entryPath);
            string? packageUrl;
            try
            {
                var entry = JsonNode.Parse(entryText);
                packageUrl = TextOf(entry?["package"]?["url"]);
            }
            catch (JsonException exception)
            {
                return ProductCommandResult.Failure(
                    $"Registry entry '{entryPath}' is not valid JSON: {exception.Message}");
            }

            string? packagePath = null;
            if (!string.IsNullOrWhiteSpace(packageUrl))
            {
                if (Path.IsPathRooted(packageUrl))
                {
                    return ProductCommandResult.Failure(
                        $"Registry entry package URL '{packageUrl}' is absolute; refusing to delete it.");
                }
                packagePath = Path.GetFullPath(Path.Combine(registry, packageUrl));
                if (!IsUnder(registry, packagePath))
                {
                    return ProductCommandResult.Failure(
                        $"Registry entry package URL '{packageUrl}' escapes the registry; refusing to delete it.");
                }
            }

            var references = ReferencingEntries(modules, entryPath, packageUrl);
            File.Delete(entryPath);

            var packageStatus = "none";
            if (packagePath is null)
            {
                packageStatus = "no package URL";
            }
            else if (input.KeepPackage)
            {
                packageStatus = "kept (--keep-package)";
            }
            else if (references.Count > 0)
            {
                packageStatus = $"kept (referenced by {string.Join(", ", references)})";
            }
            else if (File.Exists(packagePath))
            {
                try
                {
                    File.Delete(packagePath);
                    packageStatus = "removed";
                }
                catch (Exception exception) when (
                    exception is IOException or UnauthorizedAccessException)
                {
                    TryRestoreEntry(entryPath, entryText);
                    return ProductCommandResult.Failure(
                        $"Could not remove package '{packagePath}': {exception.Message}; the entry was restored.");
                }
            }
            else
            {
                packageStatus = "already missing";
            }

            return new ProductCommandResult(
                true,
                [
                    new ResultField("Registry", registry),
                    new ResultField("Module", input.Id),
                    new ResultField("Entry", entryPath),
                    new ResultField("Package", packageStatus),
                    new ResultField("References", references.Count == 0 ? "none" : string.Join(", ", references)),
                    new ResultField("Next", $"rl dev registry check \"{registry}\" --allow-unsigned"),
                ],
                new DevRegistryRemoveView(
                    registry,
                    input.Id,
                    entryPath,
                    packagePath,
                    packageStatus,
                    references));
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return ProductCommandResult.Failure(
                $"Could not remove the registry entry: {exception.Message}");
        }
    }

    private static IReadOnlyList<string> ReferencingEntries(
        string modules,
        string removedEntry,
        string? packageUrl)
    {
        if (string.IsNullOrWhiteSpace(packageUrl) || !Directory.Exists(modules))
            return [];
        var references = new List<string>();
        foreach (var path in Directory.EnumerateFiles(modules, "*.json", SearchOption.TopDirectoryOnly)
                     .OrderBy(path => path, StringComparer.Ordinal))
        {
            if (string.Equals(Path.GetFullPath(path), Path.GetFullPath(removedEntry), StringComparison.Ordinal))
                continue;
            try
            {
                var entry = JsonNode.Parse(File.ReadAllText(path));
                var url = TextOf(entry?["package"]?["url"]);
                if (string.Equals(url?.Trim(), packageUrl.Trim(), StringComparison.Ordinal))
                    references.Add(Path.GetFileNameWithoutExtension(path));
            }
            catch (Exception exception) when (exception is IOException or JsonException)
            {
                // A malformed sibling keeps the package: deleting it could break that entry.
                references.Add(Path.GetFileNameWithoutExtension(path) + " (unreadable)");
            }
        }
        return references;
    }

    private static bool IsUnder(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        return relative != ".."
            && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            && !Path.IsPathRooted(relative);
    }

    private static void TryRestoreEntry(string entryPath, string text)
    {
        try
        {
            File.WriteAllText(entryPath, text);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The caller reports the package failure; a restore failure is an additional risk.
        }
    }
}

/// <summary>The typed result of removing one package from a child registry.</summary>
internal sealed record DevRegistryRemoveView(
    string Registry,
    string Module,
    string Entry,
    string? Package,
    string PackageStatus,
    IReadOnlyList<string> References)
{
    public int PayloadSchemaVersion { get; init; } = DevPayload.SchemaVersion;
}
