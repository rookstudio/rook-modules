using System.Globalization;
using System.Text.Json;
using Re.Vocab.Core;

namespace Re.Module.Dev;

internal sealed partial class DevOperations
{
    private const int ScenarioOutputLimit = 4000;

    private async Task<ProductCommandResult> ScenarioAsync(
        DevScenarioInput input,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(input.Project))
            return ProductCommandResult.Failure("dev scenario needs a module directory or package.");
        if (string.IsNullOrWhiteSpace(input.Script))
            return ProductCommandResult.Failure("dev scenario needs a JSON script.");

        var source = Path.GetFullPath(input.Project);
        if (!Directory.Exists(source) && !File.Exists(source))
            return ProductCommandResult.Failure($"'{source}' does not exist.");
        if (File.Exists(source)
            && !source.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase))
        {
            return ProductCommandResult.Failure(
                "dev scenario accepts a module directory or a .tar.gz package.");
        }

        IReadOnlyList<DevScenarioSpec> steps;
        try
        {
            steps = ReadScript(Path.GetFullPath(input.Script));
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or JsonException
                or InvalidDataException)
        {
            return ProductCommandResult.Failure($"Could not read the scenario script: {exception.Message}");
        }
        if (steps.Count == 0)
            return ProductCommandResult.Failure("The scenario script contains no commands.");

        using var workspace = DevWorkspace.Create(input.Keep);
        var environment = ChildEnvironment(input.Install ? null : workspace.Modules);
        string archive;
        if (Directory.Exists(source))
        {
            var pack = await DevProcess.RunAsync(
                info.Executable,
                [
                    "--profile", workspace.Profile, "--no-color", "module", "pack", source,
                    "--output", workspace.Packages,
                ],
                source,
                ChildEnvironment(null),
                TimeSpan.FromMinutes(20),
                ct).ConfigureAwait(false);
            if (!pack.Succeeded)
                return ProductCommandResult.Failure(
                    $"rl module pack failed.\n{Tail(pack.Output, ScenarioOutputLimit)}");
            archive = Directory.EnumerateFiles(workspace.Packages, "*.tar.gz")
                .OrderBy(path => path, StringComparer.Ordinal)
                .FirstOrDefault()
                ?? string.Empty;
            if (archive.Length == 0)
                return ProductCommandResult.Failure("rl module pack produced no archive.");
        }
        else
        {
            archive = source;
        }

        string moduleId;
        try
        {
            moduleId = workspace.Extract(archive);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return ProductCommandResult.Failure($"The module package is not a usable archive: {exception.Message}");
        }

        var bundled = 0;
        var fixtures = false;
        var install = "not requested";
        if (input.Install)
        {
            var installed = await InstallAsync(archive, workspace, ct).ConfigureAwait(false);
            if (!installed.Succeeded)
                return ProductCommandResult.Failure(
                    $"rl module install failed.\n{Tail(installed.Output, ScenarioOutputLimit)}");
            install = "passed";
            fixtures = !input.NoFixtures
                && DevFixtures.CopyInstalled(info.ProductData, workspace.UserModules, moduleId);
        }
        else
        {
            bundled = workspace.CopyBundled(info.BaseDirectory, moduleId);
            fixtures = !input.NoFixtures
                && DevFixtures.CopyInstalled(info.ProductData, workspace.Modules, moduleId);
        }

        var workingDirectory = Directory.Exists(source)
            ? source
            : Path.GetDirectoryName(source) ?? info.BaseDirectory;
        var results = new List<DevScenarioStep>();
        var failed = false;
        foreach (var step in steps)
        {
            if (failed && !input.ContinueOnFailure)
                break;
            var command = new List<string> { "--profile", workspace.Profile, "--no-color" };
            command.AddRange(step.Arguments);
            var run = await DevProcess.RunAsync(
                info.Executable,
                command,
                workingDirectory,
                input.Install ? ChildEnvironment(null) : environment,
                TimeSpan.FromMinutes(10),
                ct).ConfigureAwait(false);
            var failures = new List<string>();
            if (run.TimedOut)
                failures.Add("command timed out");
            if (step.ExitCode is { } expectedExit)
            {
                if (run.ExitCode != expectedExit)
                    failures.Add($"expected exit {expectedExit}, got {run.ExitCode}");
            }
            else if (!run.Succeeded)
            {
                failures.Add($"exit {run.ExitCode}");
            }
            if (ContainsModuleFailure(run.Output))
                failures.Add("module load failure");
            foreach (var expectedText in step.Contains)
            {
                if (!run.Output.Contains(expectedText, StringComparison.Ordinal))
                    failures.Add($"missing '{expectedText}'");
            }
            foreach (var forbidden in step.NotContains)
            {
                if (run.Output.Contains(forbidden, StringComparison.Ordinal))
                    failures.Add($"unexpected '{forbidden}'");
            }
            var succeeded = failures.Count == 0;
            failed |= !succeeded;
            results.Add(new DevScenarioStep(
                results.Count + 1,
                step.Name,
                string.Join(' ', step.Arguments),
                run.ExitCode,
                succeeded,
                failures,
                Tail(run.Output, ScenarioOutputLimit)));
        }

        var passed = results.Count(step => step.Succeeded);
        var failedCount = results.Count(step => !step.Succeeded);
        var fields = new List<ResultField>
        {
            new("Module", moduleId),
            new("Profile", workspace.Profile),
            new("Root", workspace.Root),
            new("Install", install),
            new("Bundled", bundled.ToString(CultureInfo.InvariantCulture)),
            new("Fixtures", fixtures ? DevFixtures.ModuleId : "none"),
            new("Commands", results.Count.ToString(CultureInfo.InvariantCulture)),
            new("Passed", passed.ToString(CultureInfo.InvariantCulture)),
            new("Failed", failedCount.ToString(CultureInfo.InvariantCulture)),
            new("Result", failed ? "FAILED" : "passed"),
            new("Kept", input.Keep ? "yes" : "no"),
        };
        foreach (var step in results)
        {
            fields.Add(new ResultField(
                $"Step {step.Index}",
                $"{step.Name} -> exit {step.ExitCode.ToString(CultureInfo.InvariantCulture)}"));
            foreach (var failure in step.Failures)
                fields.Add(new ResultField("Reason", failure));
            if (!step.Succeeded && step.Output.Length > 0)
                fields.Add(new ResultField("Output", step.Output));
        }
        return new ProductCommandResult(
            !failed,
            fields,
            new DevScenarioView(
                moduleId,
                workspace.Profile,
                workspace.Root,
                input.Install,
                bundled,
                fixtures,
                results,
                passed,
                failedCount,
                !failed,
                input.Keep))
        {
            Error = failed
                ? new ProductError(
                    "dev.scenario-failed",
                    "One or more scenario steps failed.")
                : null,
        };
    }

    private static IReadOnlyList<DevScenarioSpec> ReadScript(string path)
    {
        if (!File.Exists(path))
            throw new InvalidDataException($"'{path}' does not exist.");
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        if (document.RootElement.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("The scenario root must be an array of steps.");
        var steps = new List<DevScenarioSpec>();
        foreach (var step in document.RootElement.EnumerateArray())
        {
            if (step.ValueKind == JsonValueKind.Array)
            {
                var arguments = ReadArguments(step);
                steps.Add(new DevScenarioSpec(
                    string.Join(' ', arguments), arguments, null, [], []));
                continue;
            }
            if (step.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Each scenario step must be an argument array or an object.");

            if (!step.TryGetProperty("args", out var argsNode) || argsNode.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("An object scenario step needs an args array.");
            var args = ReadArguments(argsNode);
            var name = ReadText(step, "name") ?? string.Join(' ', args);
            var expectedExit = ReadInteger(step, "exit");
            var contains = ReadStrings(step, "contains");
            var notContains = ReadStrings(step, "notContains");
            steps.Add(new DevScenarioSpec(name, args, expectedExit, contains, notContains));
        }
        return steps;
    }

    private static IReadOnlyList<string> ReadArguments(JsonElement element)
    {
        var arguments = new List<string>();
        foreach (var argument in element.EnumerateArray())
        {
            if (argument.ValueKind != JsonValueKind.String
                || argument.GetString() is not { Length: > 0 } value)
            {
                throw new InvalidDataException("Each scenario argument must be a non-empty string.");
            }
            if (value == "--profile" || value.StartsWith("--profile=", StringComparison.Ordinal))
            {
                throw new InvalidDataException(
                    "A scenario step cannot override --profile; the run owns its isolated profile.");
            }
            arguments.Add(value);
        }
        if (arguments.Count == 0)
            throw new InvalidDataException("A scenario step cannot be empty.");
        return arguments;
    }

    private static string? ReadText(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static int? ReadInteger(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value))
            return null;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var number))
            throw new InvalidDataException($"Scenario '{name}' must be an integer.");
        return number;
    }

    private static IReadOnlyList<string> ReadStrings(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value))
            return [];
        if (value.ValueKind == JsonValueKind.String)
        {
            var text = value.GetString();
            if (string.IsNullOrEmpty(text))
                throw new InvalidDataException($"Scenario '{name}' cannot contain an empty string.");
            return [text];
        }
        if (value.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException($"Scenario '{name}' must be a string or an array of strings.");
        var values = new List<string>();
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String
                || item.GetString() is not { Length: > 0 } text)
            {
                throw new InvalidDataException($"Scenario '{name}' must contain non-empty strings.");
            }
            values.Add(text);
        }
        return values;
    }

    private static string Tail(string value, int limit) =>
        value.Length <= limit ? value : value[^limit..];
}

/// <summary>One scenario step and the assertions applied to its result.</summary>
internal sealed record DevScenarioSpec(
    string Name,
    IReadOnlyList<string> Arguments,
    int? ExitCode,
    IReadOnlyList<string> Contains,
    IReadOnlyList<string> NotContains);

/// <summary>One nested command in a scenario run.</summary>
internal sealed record DevScenarioStep(
    int Index,
    string Name,
    string Command,
    int ExitCode,
    bool Succeeded,
    IReadOnlyList<string> Failures,
    string Output);

/// <summary>The typed result of a multi-command scenario run.</summary>
internal sealed record DevScenarioView(
    string Module,
    string Profile,
    string Root,
    bool Installed,
    int BundledModules,
    bool Fixtures,
    IReadOnlyList<DevScenarioStep> Steps,
    int Passed,
    int Failed,
    bool Succeeded,
    bool Kept)
{
    public int PayloadSchemaVersion { get; init; } = DevPayload.SchemaVersion;
}
