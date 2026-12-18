using System.Globalization;
using System.Text.Json;
using Re.Vocab.Core;

namespace Re.Module.Dev;

internal sealed partial class DevOperations
{
    private const int DiffFileLimit = 100;

    private static ProductCommandResult Diff(DevDiffInput input)
    {
        if (string.IsNullOrWhiteSpace(input.Left) || string.IsNullOrWhiteSpace(input.Right))
            return ProductCommandResult.Failure("dev diff needs two module directories or packages.");
        try
        {
            var left = DevSnapshots.Read(input.Left, hashFiles: true);
            var right = DevSnapshots.Read(input.Right, hashFiles: true);
            var differences = new List<DevDiffField>();
            var changed = false;

            void Compare(string name, string? leftValue, string? rightValue)
            {
                if (string.Equals(leftValue, rightValue, StringComparison.Ordinal))
                    return;
                changed = true;
                differences.Add(new DevDiffField(
                    name, leftValue ?? "(none)", rightValue ?? "(none)"));
            }

            void CompareList(
                string name, IReadOnlyList<string> leftValues, IReadOnlyList<string> rightValues)
            {
                var added = rightValues
                    .Except(leftValues, StringComparer.Ordinal)
                    .OrderBy(value => value, StringComparer.Ordinal)
                    .ToArray();
                var removed = leftValues
                    .Except(rightValues, StringComparer.Ordinal)
                    .OrderBy(value => value, StringComparer.Ordinal)
                    .ToArray();
                if (added.Length == 0 && removed.Length == 0)
                    return;
                changed = true;
                foreach (var value in added)
                    differences.Add(new DevDiffField($"Added {name}", "(none)", value));
                foreach (var value in removed)
                    differences.Add(new DevDiffField($"Removed {name}", value, "(none)"));
            }

            Compare("Format", left.Format, right.Format);
            Compare("Module", left.Manifest.Module, right.Manifest.Module);
            Compare("Version", left.Manifest.Version, right.Manifest.Version);
            Compare("Kind", left.Manifest.Kind, right.Manifest.Kind);
            Compare("Distribution", left.Manifest.Distribution, right.Manifest.Distribution);
            Compare("Execution", left.Manifest.Execution, right.Manifest.Execution);
            Compare("Assembly", left.Manifest.Assembly, right.Manifest.Assembly);
            Compare("Entry", left.Manifest.Entry, right.Manifest.Entry);
            Compare(
                "Host API",
                left.Manifest.MinHostApi?.ToString(CultureInfo.InvariantCulture),
                right.Manifest.MinHostApi?.ToString(CultureInfo.InvariantCulture));
            CompareList("capability", left.Manifest.Capabilities, right.Manifest.Capabilities);
            CompareList(
                "dependency",
                left.Manifest.Requirements.Select(requirement => requirement.Display).ToArray(),
                right.Manifest.Requirements.Select(requirement => requirement.Display).ToArray());
            CompareList("permission", left.Manifest.Permissions, right.Manifest.Permissions);
            CompareList("game", left.Manifest.Games, right.Manifest.Games);
            CompareList("platform", left.Manifest.Platforms, right.Manifest.Platforms);
            Compare(
                "Settings",
                left.Manifest.Settings.ToString(CultureInfo.InvariantCulture),
                right.Manifest.Settings.ToString(CultureInfo.InvariantCulture));
            Compare(
                "Signature",
                left.Manifest.Signed ? "present" : "unsigned",
                right.Manifest.Signed ? "present" : "unsigned");
            Compare(
                "Issues",
                left.Manifest.Issues.Count.ToString(CultureInfo.InvariantCulture),
                right.Manifest.Issues.Count.ToString(CultureInfo.InvariantCulture));
            Compare("SHA256", left.Sha256, right.Sha256);
            Compare(
                "Bytes",
                left.Bytes.ToString(CultureInfo.InvariantCulture),
                right.Bytes.ToString(CultureInfo.InvariantCulture));
            Compare(
                "Files",
                left.Files.ToString(CultureInfo.InvariantCulture),
                right.Files.ToString(CultureInfo.InvariantCulture));

            var added = right.Digests.Keys
                .Except(left.Digests.Keys, StringComparer.Ordinal)
                .OrderBy(path => path, StringComparer.Ordinal)
                .ToArray();
            var removed = left.Digests.Keys
                .Except(right.Digests.Keys, StringComparer.Ordinal)
                .OrderBy(path => path, StringComparer.Ordinal)
                .ToArray();
            var modified = left.Digests.Keys
                .Where(path => right.Digests.TryGetValue(path, out var digest)
                    && !string.Equals(digest, left.Digests[path], StringComparison.Ordinal))
                .OrderBy(path => path, StringComparer.Ordinal)
                .ToArray();
            changed |= added.Length > 0 || removed.Length > 0 || modified.Length > 0;

            var truncated = added.Length > DiffFileLimit
                || removed.Length > DiffFileLimit
                || modified.Length > DiffFileLimit;
            var fields = new List<ResultField>
            {
                new("Left", Describe(left)),
                new("Right", Describe(right)),
                new("Changed", changed ? "yes" : "no"),
                new("Fields", differences.Count.ToString(CultureInfo.InvariantCulture)),
                new("Files", $"+{added.Length} -{removed.Length} ~{modified.Length}"),
                new("Result", changed ? "different" : "identical"),
            };
            foreach (var difference in differences)
                fields.Add(new ResultField("Field", $"{difference.Name}: {difference.Left} -> {difference.Right}"));
            AddFiles(fields, "Added", added);
            AddFiles(fields, "Removed", removed);
            AddFiles(fields, "Modified", modified);
            if (truncated)
                fields.Add(new ResultField("Truncated", $"Only the first {DiffFileLimit} paths per group are shown."));
            if (changed && input.FailOnChange)
                fields.Add(new ResultField("Error", "The module snapshots differ."));
            var failed = changed && input.FailOnChange;
            return new ProductCommandResult(
                !failed,
                fields,
                new DevDiffView(
                    Side(left),
                    Side(right),
                    differences,
                    added.Take(DiffFileLimit).ToArray(),
                    removed.Take(DiffFileLimit).ToArray(),
                    modified.Take(DiffFileLimit).ToArray(),
                    added.Length,
                    removed.Length,
                    modified.Length,
                    changed,
                    input.FailOnChange,
                    truncated))
            {
                Error = failed
                    ? new ProductError(
                        "dev.diff-changed",
                        "The module snapshots differ.")
                    : null,
            };
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or InvalidDataException
                or JsonException)
        {
            return ProductCommandResult.Failure($"Could not diff the modules: {exception.Message}");
        }
    }

    private static void AddFiles(List<ResultField> fields, string label, IReadOnlyList<string> paths)
    {
        foreach (var path in paths.Take(DiffFileLimit))
            fields.Add(new ResultField(label, path));
    }

    private static string Describe(DevSnapshot snapshot) =>
        $"{snapshot.Manifest.Module ?? "(missing)"} "
        + $"{snapshot.Manifest.Version ?? "(missing)"} [{snapshot.Format}]";

    private static DevDiffSide Side(DevSnapshot snapshot) =>
        new(
            snapshot.Manifest.Module,
            snapshot.Manifest.Version,
            snapshot.Format,
            snapshot.Package,
            snapshot.Sha256,
            snapshot.Bytes,
            snapshot.Files,
            snapshot.Manifest.Signed);
}

/// <summary>One changed manifest field.</summary>
internal sealed record DevDiffField(string Name, string Left, string Right);

/// <summary>One side of a static module comparison.</summary>
internal sealed record DevDiffSide(
    string? Module,
    string? Version,
    string Format,
    string? Package,
    string? Sha256,
    long Bytes,
    int Files,
    bool Signed);

/// <summary>The typed result of a static module comparison.</summary>
internal sealed record DevDiffView(
    DevDiffSide Left,
    DevDiffSide Right,
    IReadOnlyList<DevDiffField> Fields,
    IReadOnlyList<string> AddedFiles,
    IReadOnlyList<string> RemovedFiles,
    IReadOnlyList<string> ModifiedFiles,
    int AddedCount,
    int RemovedCount,
    int ModifiedCount,
    bool Changed,
    bool FailedOnChange,
    bool Truncated)
{
    public int PayloadSchemaVersion { get; init; } = DevPayload.SchemaVersion;
}
