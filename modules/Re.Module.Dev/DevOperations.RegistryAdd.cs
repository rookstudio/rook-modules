using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Re.Vocab.Core;

namespace Re.Module.Dev;

internal sealed partial class DevOperations
{
    private static ProductCommandResult RegistryAdd(DevRegistryAddInput input)
    {
        if (string.IsNullOrWhiteSpace(input.Registry)
            || string.IsNullOrWhiteSpace(input.Package))
        {
            return ProductCommandResult.Failure(
                "dev registry add needs a registry directory and a .tar.gz package.");
        }

        try
        {
            var registry = Path.GetFullPath(input.Registry);
            if (File.Exists(registry))
                return ProductCommandResult.Failure($"'{registry}' is a file, not a registry directory.");
            var snapshot = DevSnapshots.Read(input.Package, hashFiles: false);
            if (snapshot.Format != "package" || snapshot.Sha256 is null)
            {
                return ProductCommandResult.Failure(
                    "dev registry add needs a packed .tar.gz package, not a source tree.");
            }

            var manifest = snapshot.Manifest;
            if (manifest.Issues.Count > 0)
            {
                return ProductCommandResult.Failure(
                    "The package manifest is not publishable: " + string.Join("; ", manifest.Issues));
            }
            if (manifest.Module is null || !SafeModuleId(manifest.Module))
                return ProductCommandResult.Failure("The package has no safe module id.");
            if (manifest.Version is null || !SafeVersion(manifest.Version))
                return ProductCommandResult.Failure("The package has no safe version.");
            if (manifest.Kind is not ("game" or "extension"))
                return ProductCommandResult.Failure("The package kind must be game or extension.");
            if (!string.Equals(manifest.Distribution, "registry", StringComparison.Ordinal))
                return ProductCommandResult.Failure(
                    "The package manifest must declare distribution 'registry'.");
            if (manifest.MinHostApi is null or < 1)
                return ProductCommandResult.Failure("The package has no positive minHostApi.");

            var modules = Path.Combine(registry, "modules");
            var packages = Path.Combine(registry, "packages");
            Directory.CreateDirectory(modules);
            Directory.CreateDirectory(packages);
            var entryPath = Path.Combine(modules, manifest.Module + ".json");
            var entryExisted = File.Exists(entryPath);
            if (entryExisted && !input.Replace)
            {
                return ProductCommandResult.Failure(
                    $"Registry entry '{entryPath}' already exists; pass --replace to overwrite it.");
            }

            var packageName = $"{manifest.Module}-{manifest.Version}.tar.gz";
            var packagePath = Path.Combine(packages, packageName);
            var samePackage = string.Equals(
                Path.GetFullPath(input.Package), packagePath, StringComparison.Ordinal);
            var existingHash = File.Exists(packagePath) ? DevWorkspace.Sha256(packagePath) : null;
            var packageChanged = existingHash is null
                || !string.Equals(existingHash, snapshot.Sha256, StringComparison.OrdinalIgnoreCase);
            if (packageChanged && existingHash is not null && !input.Replace)
            {
                return ProductCommandResult.Failure(
                    $"Package '{packagePath}' already exists with a different digest; pass --replace.");
            }

            var packageCreated = false;
            if (!samePackage && packageChanged)
            {
                var temporaryPackage = packagePath + ".tmp-" + Guid.NewGuid().ToString("n");
                File.Copy(input.Package, temporaryPackage, overwrite: true);
                try
                {
                    File.Move(temporaryPackage, packagePath, overwrite: true);
                }
                catch
                {
                    TryDelete(temporaryPackage);
                    throw;
                }
                packageCreated = existingHash is null;
            }

            var entry = BuildEntry(input, manifest, packageName, snapshot.Sha256);
            var temporaryEntry = entryPath + ".tmp-" + Guid.NewGuid().ToString("n");
            try
            {
                File.WriteAllText(
                    temporaryEntry,
                    entry.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
                File.Move(temporaryEntry, entryPath, overwrite: input.Replace);
            }
            catch
            {
                TryDelete(temporaryEntry);
                if (packageCreated)
                    TryDelete(packagePath);
                throw;
            }

            return new ProductCommandResult(
                true,
                [
                    new ResultField("Registry", registry),
                    new ResultField("Module", manifest.Module),
                    new ResultField("Version", manifest.Version),
                    new ResultField("Package", packagePath),
                    new ResultField("SHA256", snapshot.Sha256),
                    new ResultField("Entry", entryPath),
                    new ResultField("Replaced", entryExisted ? "yes" : "no"),
                    new ResultField(
                        "Next",
                        $"rl dev registry check \"{registry}\" --allow-unsigned"),
                ],
                new DevRegistryAddView(
                    registry,
                    manifest.Module,
                    manifest.Version,
                    packagePath,
                    snapshot.Sha256,
                    entryPath,
                    entryExisted));
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or InvalidDataException
                or JsonException)
        {
            return ProductCommandResult.Failure(
                $"Could not add the package to the registry: {exception.Message}");
        }
    }

    private static JsonObject BuildEntry(
        DevRegistryAddInput input,
        DevManifestFacts manifest,
        string packageName,
        string sha256)
    {
        var dependencies = new JsonArray();
        foreach (var requirement in DevSnapshots.RegistryRequirements(manifest.Requirements))
        {
            dependencies.Add(new JsonObject
            {
                ["id"] = requirement.Id,
                ["range"] = requirement.Range,
            });
        }

        var entry = new JsonObject
        {
            ["id"] = manifest.Module,
            ["version"] = manifest.Version,
            ["kind"] = manifest.Kind,
            ["displayName"] = string.IsNullOrWhiteSpace(input.DisplayName)
                ? manifest.Module
                : input.DisplayName.Trim(),
            ["summary"] = string.IsNullOrWhiteSpace(input.Summary)
                ? "Local development package."
                : input.Summary.Trim(),
            ["package"] = new JsonObject
            {
                ["url"] = $"packages/{packageName}",
                ["sha256"] = sha256,
            },
            ["dependencies"] = dependencies,
            ["optional"] = input.Optional,
            ["default"] = input.Default,
            ["minHostApi"] = manifest.MinHostApi ?? 1,
        };
        if (!string.IsNullOrWhiteSpace(input.Group))
            entry["group"] = input.Group.Trim();
        if (!string.IsNullOrWhiteSpace(input.License))
            entry["license"] = input.License.Trim();
        if (!string.IsNullOrWhiteSpace(input.Homepage))
            entry["homepage"] = input.Homepage.Trim();
        if (!string.IsNullOrWhiteSpace(input.Source))
            entry["source"] = input.Source.Trim();
        if (manifest.Platforms.Count > 0)
            entry["platforms"] = new JsonArray(
                manifest.Platforms.Select(value => JsonValue.Create(value)).ToArray());
        var tags = Tags(input.Tags);
        if (tags.Count > 0)
            entry["tags"] = new JsonArray(tags.Select(value => JsonValue.Create(value)).ToArray());
        return entry;
    }

    private static IReadOnlyList<string> Tags(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return [];
        return value
            .Split([',', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    private static bool SafeModuleId(string value) =>
        value.Length is > 0 and <= 64
        && value[0] is not ('.' or '-')
        && value.All(character =>
            char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-');

    private static bool SafeVersion(string value) =>
        value.Length is > 0 and <= 128
        && Regex.IsMatch(
            value,
            "^[0-9]+\\.[0-9]+\\.[0-9]+(?:-[0-9A-Za-z.-]+)?(?:\\+[0-9A-Za-z.-]+)?$",
            RegexOptions.CultureInvariant);

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>The typed result of adding one package to a child registry.</summary>
internal sealed record DevRegistryAddView(
    string Registry,
    string Module,
    string Version,
    string Package,
    string Sha256,
    string Entry,
    bool Replaced)
{
    public int PayloadSchemaVersion { get; init; } = DevPayload.SchemaVersion;
}
