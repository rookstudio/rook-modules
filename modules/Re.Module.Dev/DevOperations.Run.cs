using Re.Vocab.Core;
using System.Globalization;

namespace Re.Module.Dev;

internal sealed partial class DevOperations
{
    private async Task<ProductCommandResult> RunAsync(DevRunInput input, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(input.Project))
            return ProductCommandResult.Failure("dev run needs a module directory or package.");
        if (info.ActiveRoot is not { } root)
        {
            return ProductCommandResult.Failure(
                "dev run requires an isolated profile. Re-run with "
                + "`rl --profile <dir> dev run <module>`.");
        }

        var source = Path.GetFullPath(input.Project);
        if (!Directory.Exists(source) && !File.Exists(source))
            return ProductCommandResult.Failure($"'{source}' does not exist.");
        if (File.Exists(source) && !source.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase))
        {
            return ProductCommandResult.Failure(
                "dev run accepts a module directory or a .tar.gz package.");
        }

        using var workspace = DevWorkspace.Create(input.Keep);
        var childProfile = input.Ephemeral || input.Install ? workspace.Profile : root;
        var environment = ChildEnvironment(input.Install ? null : workspace.Modules);
        if (Directory.Exists(source) && input.Tests)
        {
            var check = await DevProcess.RunAsync(
                info.Executable,
                ["--profile", childProfile, "--no-color", "module", "check", source, "--tests"],
                source,
                environment,
                TimeSpan.FromMinutes(20),
                ct).ConfigureAwait(false);
            if (!check.Succeeded)
                return Failed("The module tests failed.", check.Output);
        }

        string archive;
        if (Directory.Exists(source))
        {
            var pack = await DevProcess.RunAsync(
                info.Executable,
                ["--profile", childProfile, "--no-color", "module", "pack", source, "--output", workspace.Packages],
                source,
                environment,
                TimeSpan.FromMinutes(20),
                ct).ConfigureAwait(false);
            if (!pack.Succeeded)
                return Failed("rl module pack failed.", pack.Output);
            archive = Directory.EnumerateFiles(workspace.Packages, "*.tar.gz")
                .OrderBy(path => path, StringComparer.Ordinal)
                .FirstOrDefault()
                ?? string.Empty;
            if (archive.Length == 0)
                return Failed("rl module pack produced no archive.", pack.Output);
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
                return Failed("rl module install failed.", installed.Output);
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

        var nested = new List<string> { "--profile", childProfile, "--no-color" };
        if (input.Arguments is { Length: > 0 })
            nested.AddRange(input.Arguments);
        else
            nested.Add("commands");

        var run = await DevProcess.RunAsync(
            info.Executable,
            nested,
            Path.GetDirectoryName(source) ?? info.BaseDirectory,
            input.Install ? ChildEnvironment(null) : environment,
            TimeSpan.FromMinutes(30),
            ct).ConfigureAwait(false);

        var fields = new List<ResultField>
        {
            new("Module", moduleId),
            new("Profile", childProfile),
            new("Root", workspace.Root),
            new("Install", install),
            new("Bundled", bundled.ToString(CultureInfo.InvariantCulture)),
            new("Fixtures", fixtures ? DevFixtures.ModuleId : "none"),
            new("Exit", run.ExitCode.ToString(CultureInfo.InvariantCulture)),
            new("Command", string.Join(' ', nested)),
            new("Kept", input.Keep ? "yes" : "no"),
        };
        if (run.Output.Length > 0)
            fields.Add(new ResultField("Output", run.Output));
        if (!run.Succeeded)
            fields.Add(new ResultField("Error", "The nested launcher did not exit successfully."));
        return new ProductCommandResult(
            run.Succeeded,
            fields,
            new DevRunView(
                moduleId,
                childProfile,
                workspace.Root,
                input.Install,
                bundled,
                fixtures,
                run.ExitCode,
                run.Output,
                input.Keep))
        {
            Error = run.Succeeded
                ? null
                : new ProductError(
                    "dev.run-failed",
                    "The nested launcher did not exit successfully."),
        };
    }

    private Dictionary<string, string?> ChildEnvironment(string? moduleRoot) =>
        new()
        {
            ["RL_MODULES"] = moduleRoot,
            ["ROOK_RL"] = info.Executable,
            ["ROOKD_PORT"] = environment.GetEnvironmentVariable("ROOKD_PORT") ?? "47654",
            ["RL_MODULE_WORKER"] = null,
            ["ROOK_RL_DAEMON_SOCKET"] = null,
        };

    private async Task<DevProcessResult> InstallAsync(
        string archive,
        DevWorkspace workspace,
        CancellationToken ct) =>
        await DevProcess.RunAsync(
            info.Executable,
            [
                "--profile", workspace.Profile, "--no-color", "module", "install", archive,
                "--replace",
            ],
            Path.GetDirectoryName(archive) ?? info.BaseDirectory,
            ChildEnvironment(null),
            TimeSpan.FromMinutes(10),
            ct).ConfigureAwait(false);

    private static ProductCommandResult Failed(string error, string output) =>
        new(
            false,
            output.Length == 0
                ? [new ResultField("Error", error)]
                :
                [
                    new ResultField("Error", error),
                    new ResultField("Output", output),
                ])
        {
            Error = new ProductError("dev.run-failed", error),
        };
}

/// <summary>The typed result of a nested development run.</summary>
internal sealed record DevRunView(
    string Module,
    string Profile,
    string Root,
    bool Installed,
    int BundledModules,
    bool Fixtures,
    int ExitCode,
    string Output,
    bool Kept)
{
    public int PayloadSchemaVersion { get; init; } = DevPayload.SchemaVersion;
}
