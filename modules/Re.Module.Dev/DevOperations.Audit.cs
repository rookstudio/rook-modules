using Re.Vocab.Core;
using System.Globalization;
using System.Text;

namespace Re.Module.Dev;

internal sealed partial class DevOperations
{
    private async Task<ProductCommandResult> AuditAsync(DevAuditInput input, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(input.Project))
            return ProductCommandResult.Failure("dev audit needs a module directory.");
        var source = Path.GetFullPath(input.Project);
        if (!Directory.Exists(source))
            return ProductCommandResult.Failure($"'{source}' is not a module directory.");
        if (input.Publish && string.IsNullOrWhiteSpace(input.Sign))
            return ProductCommandResult.Failure("--publish requires --sign KEY for a signed package.");
        if (input.Publish && string.IsNullOrWhiteSpace(input.TrustKey))
            return ProductCommandResult.Failure("--publish requires --trust-key PEM for the matching public key.");
        if (!string.IsNullOrWhiteSpace(input.Sign) && !File.Exists(input.Sign))
            return ProductCommandResult.Failure($"Signing key '{input.Sign}' does not exist.");
        if (!string.IsNullOrWhiteSpace(input.TrustKey) && !File.Exists(input.TrustKey))
            return ProductCommandResult.Failure($"Trust key '{input.TrustKey}' does not exist.");

        using var workspace = DevWorkspace.Create(input.Keep);
        var policy = DevAuditPolicy.Evaluate(source, input.Publish);
        var hard = policy.Hard.ToList();
        var warnings = policy.Warnings.ToList();
        var transcript = new StringBuilder();
        var environment = ChildEnvironment(workspace.Empty);

        void Capture(string label, DevProcessResult result)
        {
            transcript.AppendLine($"[{label}] exit {result.ExitCode.ToString(CultureInfo.InvariantCulture)}");
            if (result.Output.Length > 0)
                transcript.AppendLine(result.Output.TrimEnd());
        }

        var checkArguments = new List<string>
        {
            "--profile", workspace.Profile, "--no-color", "module", "check", source,
        };
        if (!input.NoTests)
            checkArguments.Add("--tests");
        var check = await DevProcess.RunAsync(
            info.Executable, checkArguments, source, environment, TimeSpan.FromMinutes(20), ct)
            .ConfigureAwait(false);
        Capture("source", check);
        if (!check.Succeeded)
            hard.Add("source: rl module check failed");

        var packArguments = new List<string>
        {
            "--profile", workspace.Profile, "--no-color", "module", "pack", source,
            "--output", workspace.Packages,
        };
        if (!string.IsNullOrWhiteSpace(input.Sign))
        {
            packArguments.Add("--key");
            packArguments.Add(input.Sign);
        }
        var pack = await DevProcess.RunAsync(
            info.Executable, packArguments, source, environment, TimeSpan.FromMinutes(20), ct)
            .ConfigureAwait(false);
        Capture("package", pack);
        var archive = Directory.EnumerateFiles(workspace.Packages, "*.tar.gz")
            .OrderBy(path => path, StringComparer.Ordinal)
            .FirstOrDefault();
        if (!pack.Succeeded || archive is null)
        {
            hard.Add("package: rl module pack produced no archive");
            return AuditResult(
                source, policy, workspace, archive, null, hard, warnings, transcript, input.Keep);
        }

        string? moduleId = null;
        string? sha256 = null;
        try
        {
            moduleId = workspace.Extract(archive);
            sha256 = DevWorkspace.Sha256(archive);
            workspace.WriteRegistry(archive, moduleId);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or InvalidDataException
                or System.Text.Json.JsonException)
        {
            hard.Add($"package: {exception.Message}");
        }

        var verifyArguments = new List<string>
        {
            "--profile", workspace.Profile, "--no-color", "module", "verify", archive,
        };
        if (input.Load || input.Publish)
            verifyArguments.Add("--load");
        if (!string.IsNullOrWhiteSpace(input.TrustKey))
        {
            verifyArguments.Add("--trust-key");
            verifyArguments.Add(input.TrustKey);
        }
        var verify = await DevProcess.RunAsync(
            info.Executable, verifyArguments, source, environment, TimeSpan.FromMinutes(20), ct)
            .ConfigureAwait(false);
        Capture("verify", verify);
        if (!verify.Succeeded)
            hard.Add("package: rl module verify failed");

        if (moduleId is not null)
        {
            var registryArguments = new List<string>
            {
                "--profile", workspace.Profile, "--no-color", "module", "registry", "check",
                workspace.Registry,
            };
            if (!string.IsNullOrWhiteSpace(input.TrustKey))
            {
                registryArguments.Add("--trust-key");
                registryArguments.Add(input.TrustKey);
            }
            else
            {
                registryArguments.Add("--allow-unsigned");
            }
            var registry = await DevProcess.RunAsync(
                info.Executable, registryArguments, source, environment, TimeSpan.FromMinutes(5), ct)
                .ConfigureAwait(false);
            Capture("registry", registry);
            if (!registry.Succeeded)
                hard.Add("registry: rl module registry check failed");
        }

        return AuditResult(
            source, policy, workspace, archive, sha256, hard, warnings, transcript, input.Keep);
    }

    private ProductCommandResult AuditResult(
        string source,
        DevPolicyResult policy,
        DevWorkspace workspace,
        string? archive,
        string? sha256,
        IReadOnlyList<string> hard,
        IReadOnlyList<string> warnings,
        StringBuilder transcript,
        bool keep)
    {
        var succeeded = hard.Count == 0;
        var fields = new List<ResultField>
        {
            new("Module", policy.ModuleId ?? "(unknown)"),
            new("Version", policy.Version ?? "(unknown)"),
            new("Source", source),
            new("Package", archive ?? "(none)"),
            new("SHA256", sha256 ?? "(none)"),
            new("Policy", $"{hard.Count} hard, {warnings.Count} warning(s)"),
            new("Result", succeeded ? "passed" : "FAILED"),
            new("Root", workspace.Root),
            new("Kept", keep ? "yes" : "no"),
        };
        foreach (var problem in hard)
            fields.Add(new ResultField("Hard", problem));
        foreach (var warning in warnings)
            fields.Add(new ResultField("Warning", warning));
        if (transcript.Length > 0)
            fields.Add(new ResultField("Output", transcript.ToString().TrimEnd()));
        return new ProductCommandResult(
            succeeded,
            fields,
            new DevAuditView(
                policy.ModuleId,
                policy.Version,
                source,
                archive,
                sha256,
                succeeded,
                hard.ToArray(),
                warnings.ToArray(),
                transcript.ToString(),
                keep ? workspace.Root : null));
    }
}

/// <summary>The typed result of a module audit.</summary>
internal sealed record DevAuditView(
    string? Module,
    string? Version,
    string Source,
    string? Package,
    string? Sha256,
    bool Succeeded,
    IReadOnlyList<string> Hard,
    IReadOnlyList<string> Warnings,
    string Output,
    string? Root);
