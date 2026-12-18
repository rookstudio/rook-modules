using System.Globalization;
using Re.Vocab.Core;

namespace Re.Module.Dev;

internal sealed partial class DevOperations
{
    private async Task<ProductCommandResult> TestAsync(DevTestInput input, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(input.Project))
            return ProductCommandResult.Failure("dev test needs a module directory.");
        var source = Path.GetFullPath(input.Project);
        if (!Directory.Exists(source))
            return ProductCommandResult.Failure($"'{source}' is not a module directory.");

        using var workspace = DevWorkspace.Create(input.Keep);
        var environment = ChildEnvironment(input.Install ? null : workspace.Empty);
        var checkArguments = new List<string>
        {
            "--profile", workspace.Profile, "--no-color", "module", "check", source, "--tests",
        };
        if (!input.NoLoad)
            checkArguments.Add("--load");
        var check = await DevProcess.RunAsync(
            info.Executable,
            checkArguments,
            source,
            environment,
            TimeSpan.FromMinutes(20),
            ct).ConfigureAwait(false);
        if (!check.Succeeded)
            return TestFailure(source, "source", check.Output, input.Keep, workspace);

        var pack = await DevProcess.RunAsync(
            info.Executable,
            [
                "--profile", workspace.Profile, "--no-color", "module", "pack", source,
                "--output", workspace.Packages,
            ],
            source,
            environment,
            TimeSpan.FromMinutes(20),
            ct).ConfigureAwait(false);
        if (!pack.Succeeded)
            return TestFailure(source, "package", pack.Output, input.Keep, workspace);
        var archive = Directory.EnumerateFiles(workspace.Packages, "*.tar.gz")
            .OrderBy(path => path, StringComparer.Ordinal)
            .FirstOrDefault();
        if (archive is null)
            return TestFailure(source, "package", "rl module pack produced no archive.", input.Keep, workspace);

        string moduleId;
        try
        {
            moduleId = workspace.Extract(archive);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return TestFailure(source, "package", exception.Message, input.Keep, workspace);
        }

        var bundled = 0;
        var fixtures = false;
        var install = "not requested";
        if (input.Install)
        {
            var installed = await InstallAsync(archive, workspace, ct).ConfigureAwait(false);
            if (!installed.Succeeded)
                return TestFailure(source, "install", installed.Output, input.Keep, workspace, input.Install);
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

        var smokeEnvironment = ChildEnvironment(input.Install ? null : workspace.Modules);
        var smoke = await DevProcess.RunAsync(
            info.Executable,
            ["--profile", workspace.Profile, "--no-color", "--json", "commands"],
            source,
            smokeEnvironment,
            TimeSpan.FromMinutes(10),
            ct).ConfigureAwait(false);
        if (!smoke.Succeeded || ContainsModuleFailure(smoke.Output))
            return TestFailure(source, "commands", smoke.Output, input.Keep, workspace);

        return new ProductCommandResult(
            true,
            [
                new ResultField("Module", moduleId),
                new ResultField("Source", source),
                new ResultField("Package", archive),
                new ResultField("Tests", "passed"),
                new ResultField("Install", install),
                new ResultField("Load", input.NoLoad ? "skipped" : "passed"),
                new ResultField("Commands", "passed"),
                new ResultField("Bundled", bundled.ToString(CultureInfo.InvariantCulture)),
                new ResultField("Fixtures", fixtures ? DevFixtures.ModuleId : "none"),
                new ResultField("Root", workspace.Root),
                new ResultField("Kept", input.Keep ? "yes" : "no"),
            ],
            new DevTestView(
                moduleId,
                source,
                archive,
                input.Install,
                !input.NoLoad,
                true,
                bundled,
                fixtures,
                workspace.Root,
                input.Keep,
                string.Empty));
    }

    private static bool ContainsModuleFailure(string output)
    {
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!line.StartsWith("module: Module '", StringComparison.Ordinal))
                continue;
            if (line.Contains("failed to load", StringComparison.Ordinal)
                || line.Contains("requires '", StringComparison.Ordinal)
                || line.Contains("ABI mismatch", StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    private static ProductCommandResult TestFailure(
        string source,
        string stage,
        string output,
        bool keep,
        DevWorkspace workspace,
        bool installed = false) =>
        new(
            false,
            [
                new ResultField("Source", source),
                new ResultField("Stage", stage),
                new ResultField("Root", workspace.Root),
                new ResultField("Kept", keep ? "yes" : "no"),
                new ResultField("Output", output),
                new ResultField("Error", "The module development test gate failed."),
            ],
            new DevTestView(
                null,
                source,
                null,
                installed,
                false,
                false,
                0,
                false,
                workspace.Root,
                keep,
                output))
        {
            Error = new ProductError(
                "dev.test-failed",
                "The module development test gate failed."),
        };
}

internal sealed record DevTestView(
    string? Module,
    string Source,
    string? Package,
    bool Installed,
    bool Loaded,
    bool CommandsPassed,
    int BundledModules,
    bool Fixtures,
    string Root,
    bool Kept,
    string Output)
{
    public int PayloadSchemaVersion { get; init; } = DevPayload.SchemaVersion;
}
