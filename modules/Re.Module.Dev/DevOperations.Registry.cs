using System.Globalization;
using Re.Vocab.Core;

namespace Re.Module.Dev;

internal sealed partial class DevOperations
{
    private async Task<ProductCommandResult> RegistryCheckAsync(
        DevRegistryCheckInput input,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(input.Directory))
            return ProductCommandResult.Failure("dev registry check needs a registry directory.");
        var directory = Path.GetFullPath(input.Directory);
        if (!Directory.Exists(directory))
            return ProductCommandResult.Failure($"'{directory}' is not a registry directory.");
        if (!string.IsNullOrWhiteSpace(input.TrustKey) && !File.Exists(input.TrustKey))
            return ProductCommandResult.Failure($"Trust key '{input.TrustKey}' does not exist.");

        using var workspace = DevWorkspace.Create(keep: false);
        var arguments = new List<string>
        {
            "--profile", workspace.Profile, "--no-color", "module", "registry", "check", directory,
        };
        if (!string.IsNullOrWhiteSpace(input.TrustKey))
        {
            arguments.Add("--trust-key");
            arguments.Add(input.TrustKey);
        }
        else if (input.AllowUnsigned)
        {
            arguments.Add("--allow-unsigned");
        }

        var run = await DevProcess.RunAsync(
            info.Executable,
            arguments,
            directory,
            ChildEnvironment(workspace.Empty),
            TimeSpan.FromMinutes(5),
            ct).ConfigureAwait(false);
        var fields = new List<ResultField>
        {
            new("Registry", directory),
            new("Trust key", string.IsNullOrWhiteSpace(input.TrustKey) ? "(none)" : input.TrustKey),
            new("Unsigned", input.AllowUnsigned ? "allowed" : "refused"),
            new("Exit", run.ExitCode.ToString(CultureInfo.InvariantCulture)),
        };
        if (run.Output.Length > 0)
            fields.Add(new ResultField("Output", run.Output));
        if (!run.Succeeded)
            fields.Add(new ResultField("Error", "The native registry gate did not pass."));
        return new ProductCommandResult(
            run.Succeeded,
            fields,
            new DevRegistryView(
                directory,
                input.TrustKey,
                input.AllowUnsigned,
                run.ExitCode,
                run.Output))
        {
            Error = run.Succeeded
                ? null
                : new ProductError(
                    "dev.registry-check-failed",
                    "The native registry gate did not pass."),
        };
    }
}

internal sealed record DevRegistryView(
    string Registry,
    string? TrustKey,
    bool AllowUnsigned,
    int ExitCode,
    string Output)
{
    public int PayloadSchemaVersion { get; init; } = DevPayload.SchemaVersion;
}
