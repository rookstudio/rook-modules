using System.Globalization;
using System.Text.Json;
using Re.Vocab.Core;

namespace Re.Module.Dev;

internal sealed partial class DevOperations
{
    private static ProductCommandResult Inspect(DevInspectInput input)
    {
        if (string.IsNullOrWhiteSpace(input.Project))
            return ProductCommandResult.Failure("dev inspect needs a module directory or package.");
        try
        {
            var snapshot = DevSnapshots.Read(input.Project, hashFiles: false);
            var manifest = snapshot.Manifest;
            var next = snapshot.Package is null
                ? $"rl module pack \"{snapshot.Source}\""
                : $"rl module verify \"{snapshot.Source}\"";
            var fields = new List<ResultField>
            {
                new("Module", manifest.Module ?? "(missing)"),
                new("Version", manifest.Version ?? "(missing)"),
                new("Kind", manifest.Kind ?? "(missing)"),
                new("Distribution", manifest.Distribution ?? "(missing)"),
                new("Execution", manifest.Execution ?? "(default)"),
                new("Assembly", manifest.Assembly ?? "(missing)"),
                new("Entry", manifest.Entry ?? "(missing)"),
                new("Host API", manifest.MinHostApi?.ToString(CultureInfo.InvariantCulture) ?? "(missing)"),
                new("Capabilities", Join(manifest.Capabilities)),
                new("Dependencies", JoinRequirements(manifest.Requirements)),
                new("Permissions", Join(manifest.Permissions)),
                new("Games", Join(manifest.Games)),
                new("Platforms", Join(manifest.Platforms)),
                new("Settings", manifest.Settings.ToString(CultureInfo.InvariantCulture)),
                new("Format", snapshot.Format),
                new("Source", snapshot.Source),
                new("SHA256", snapshot.Sha256 ?? "(not hashed; source tree)"),
                new("Bytes", snapshot.Bytes.ToString(CultureInfo.InvariantCulture)),
                new("Files", snapshot.Files.ToString(CultureInfo.InvariantCulture)),
                new("Signature", manifest.Signed ? "present" : "unsigned"),
                new("Next", next),
            };
            foreach (var issue in manifest.Issues)
                fields.Add(new ResultField("Issue", issue));
            return new ProductCommandResult(
                true,
                fields,
                new DevInspectView(
                    manifest.Module,
                    manifest.Version,
                    manifest.Kind,
                    manifest.Distribution,
                    manifest.Execution,
                    manifest.Assembly,
                    manifest.Entry,
                    manifest.MinHostApi,
                    manifest.Capabilities,
                    manifest.Requirements.Select(requirement => requirement.Display).ToArray(),
                    manifest.Permissions,
                    manifest.Games,
                    manifest.Platforms,
                    manifest.Settings,
                    snapshot.Source,
                    snapshot.Package,
                    snapshot.Sha256,
                    snapshot.Bytes,
                    snapshot.Files,
                    manifest.Signed,
                    manifest.Issues,
                    next));
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or InvalidDataException
                or JsonException)
        {
            return ProductCommandResult.Failure($"Could not inspect the module: {exception.Message}");
        }
    }

    private static string Join(IReadOnlyList<string> values) =>
        values.Count == 0 ? "(none)" : string.Join(", ", values);

    private static string JoinRequirements(IReadOnlyList<DevRequirement> values) =>
        values.Count == 0
            ? "(none)"
            : string.Join(", ", values.Select(requirement => requirement.Display));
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
    IReadOnlyList<string> Platforms,
    int Settings,
    string Source,
    string? Package,
    string? Sha256,
    long Bytes,
    int Files,
    bool Signed,
    IReadOnlyList<string> Issues,
    string Next)
{
    public int PayloadSchemaVersion { get; init; } = DevPayload.SchemaVersion;
}
