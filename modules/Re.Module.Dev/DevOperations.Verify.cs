using System.Globalization;
using Re.Vocab.Core;

namespace Re.Module.Dev;

internal sealed partial class DevOperations
{
    private async Task<ProductCommandResult> VerifyAsync(DevVerifyInput input, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(input.Project))
            return ProductCommandResult.Failure("dev verify needs a module directory or package.");
        var source = Path.GetFullPath(input.Project);
        if (!Directory.Exists(source) && !File.Exists(source))
            return ProductCommandResult.Failure($"'{source}' does not exist.");
        if (File.Exists(source)
            && !source.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase))
        {
            return ProductCommandResult.Failure(
                "dev verify accepts a module directory or a .tar.gz package.");
        }
        var trustKey = string.IsNullOrWhiteSpace(input.TrustKey)
            ? null
            : Path.GetFullPath(input.TrustKey);
        if (trustKey is not null && !File.Exists(trustKey))
            return ProductCommandResult.Failure($"Trust key '{trustKey}' does not exist.");

        using var workspace = DevWorkspace.Create(input.Keep);
        var arguments = new List<string>
        {
            "--profile", workspace.Profile, "--no-color", "module", "verify", source,
        };
        if (input.Load)
            arguments.Add("--load");
        if (trustKey is not null)
        {
            arguments.Add("--trust-key");
            arguments.Add(trustKey);
        }

        var workingDirectory = Directory.Exists(source)
            ? source
            : Path.GetDirectoryName(source) ?? info.BaseDirectory;
        var verify = await DevProcess.RunAsync(
            info.Executable,
            arguments,
            workingDirectory,
            ChildEnvironment(workspace.Empty),
            TimeSpan.FromMinutes(10),
            ct).ConfigureAwait(false);
        var signature = SignatureState(verify.Output) ?? "unknown";
        var fields = new List<ResultField>
        {
            new("Source", source),
            new("Trust key", trustKey ?? "(none)"),
            new("Load", input.Load ? "requested" : "not requested"),
            new("Signature", signature),
            new("Exit", verify.ExitCode.ToString(CultureInfo.InvariantCulture)),
        };
        if (verify.Output.Length > 0)
            fields.Add(new ResultField("Output", verify.Output));
        if (!verify.Succeeded)
            fields.Add(new ResultField("Error", "The native module verification did not pass."));
        return new ProductCommandResult(
            verify.Succeeded,
            fields,
            new DevVerifyView(
                source,
                trustKey,
                input.Load,
                signature,
                verify.ExitCode,
                verify.Output,
                workspace.Root,
                input.Keep))
        {
            Error = verify.Succeeded
                ? null
                : new ProductError(
                    "dev.verify-failed",
                    "The native module verification did not pass."),
        };
    }
}

/// <summary>The typed result of the native trust/ABI verification.</summary>
internal sealed record DevVerifyView(
    string Source,
    string? TrustKey,
    bool Load,
    string Signature,
    int ExitCode,
    string Output,
    string Root,
    bool Kept)
{
    public int PayloadSchemaVersion { get; init; } = DevPayload.SchemaVersion;
}
