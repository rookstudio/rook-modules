using System.Globalization;
using System.Text;
using System.Text.Json;
using Re.Vocab.Core;

namespace Re.Module.Dev;

internal enum DevAuditTier
{
    Draft,
    Preview,
    Publish,
}

internal sealed partial class DevOperations
{
    private static readonly JsonSerializerOptions AuditReportJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    private async Task<ProductCommandResult> AuditAsync(DevAuditInput input, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(input.Project))
            return ProductCommandResult.Failure("dev audit needs a module directory.");
        var source = Path.GetFullPath(input.Project);
        if (!Directory.Exists(source))
            return ProductCommandResult.Failure($"'{source}' is not a module directory.");
        if (!TryTier(input, out var tier, out var tierError))
            return ProductCommandResult.Failure(tierError!);
        if (tier != DevAuditTier.Draft && input.NoTests)
        {
            return ProductCommandResult.Failure(
                $"--tier {TierName(tier)} requires the module tests; remove --no-tests.");
        }
        var publishSignMissing = tier == DevAuditTier.Publish
            && string.IsNullOrWhiteSpace(input.Sign);
        var publishTrustMissing = tier == DevAuditTier.Publish
            && string.IsNullOrWhiteSpace(input.TrustKey);
        if (!string.IsNullOrWhiteSpace(input.Sign) && !File.Exists(input.Sign))
            return ProductCommandResult.Failure($"Signing key '{input.Sign}' does not exist.");
        if (!string.IsNullOrWhiteSpace(input.TrustKey) && !File.Exists(input.TrustKey))
            return ProductCommandResult.Failure($"Trust key '{input.TrustKey}' does not exist.");

        using var workspace = DevWorkspace.Create(input.Keep);
        var policy = DevAuditPolicy.Evaluate(
            source,
            publish: tier == DevAuditTier.Publish,
            requireHostJourney: tier == DevAuditTier.Publish,
            signing: !string.IsNullOrWhiteSpace(input.Sign));
        var hard = policy.Hard.ToList();
        var warnings = policy.Warnings.ToList();
        if (publishSignMissing)
            hard.Add("publish: --sign KEY is required for a signed package");
        if (publishTrustMissing)
            hard.Add("publish: --trust-key PEM is required for the matching public key");
        var checks = new List<DevAuditCheck>
        {
            new("policy", policy.Hard.Count == 0 ? "passed" : "failed",
                $"{policy.Hard.Count} hard, {policy.Warnings.Count} warning(s)"),
        };
        var transcript = new StringBuilder();
        var environment = ChildEnvironment(workspace.Empty);
        var publishWarningsApplied = false;

        void Capture(string label, DevProcessResult result)
        {
            transcript.AppendLine($"[{label}] exit {result.ExitCode.ToString(CultureInfo.InvariantCulture)}");
            if (result.Output.Length > 0)
                transcript.AppendLine(result.Output.TrimEnd());
        }

        void ApplyPublishWarnings()
        {
            if (tier != DevAuditTier.Publish || publishWarningsApplied)
                return;
            publishWarningsApplied = true;
            foreach (var warning in warnings)
                hard.Add($"publish: {warning}");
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
        checks.Add(new DevAuditCheck(
            "source", check.Succeeded ? "passed" : "failed",
            check.Succeeded ? "rl module check passed" : "rl module check failed"));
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
            checks.Add(new DevAuditCheck("package", "failed", "rl module pack produced no archive"));
            checks.Add(new DevAuditCheck(
                "signature", "unknown", "no package archive to inspect"));
            ApplyPublishWarnings();
            checks.Add(new DevAuditCheck(
                "tier", "failed", $"{TierName(tier)}: {hard.Count} hard, {warnings.Count} warning(s)"));
            return AuditResult(
                source, tier, policy, checks, workspace, archive, null, "unknown",
                hard, warnings, transcript, input.Keep, input.Report);
        }

        string? moduleId = null;
        string? sha256 = null;
        try
        {
            moduleId = workspace.Extract(archive);
            sha256 = DevWorkspace.Sha256(archive);
            workspace.WriteRegistry(archive, moduleId);
            checks.Add(new DevAuditCheck("package", "passed", archive));
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or InvalidDataException
                or System.Text.Json.JsonException)
        {
            hard.Add($"package: {exception.Message}");
            checks.Add(new DevAuditCheck("package", "failed", exception.Message));
        }

        var verifyArguments = new List<string>
        {
            "--profile", workspace.Profile, "--no-color", "module", "verify", archive,
        };
        var load = input.Load || tier != DevAuditTier.Draft;
        if (load)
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
        var signature = SignatureState(verify.Output) ?? SignatureState(pack.Output) ?? "unknown";
        checks.Add(new DevAuditCheck(
            "verify", verify.Succeeded ? "passed" : "failed",
            verify.Succeeded ? "package verification passed" : "package verification failed"));
        checks.Add(new DevAuditCheck(
            "signature",
            signature == "signed" ? "passed" : tier == DevAuditTier.Publish ? "failed" : "warning",
            signature == "signed" ? "signed package" : "unsigned package"));
        if (!verify.Succeeded)
            hard.Add("package: rl module verify failed");
        if (tier == DevAuditTier.Publish && signature != "signed")
            hard.Add("signature: publish requires a signed package");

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
            checks.Add(new DevAuditCheck(
                "registry", registry.Succeeded ? "passed" : "failed",
                registry.Succeeded ? "native registry gate passed" : "native registry gate failed"));
            if (!registry.Succeeded)
                hard.Add("registry: rl module registry check failed");
        }
        else
        {
            checks.Add(new DevAuditCheck("registry", "failed", "package has no module id"));
            hard.Add("registry: package has no module id");
        }

        ApplyPublishWarnings();
        checks.Add(new DevAuditCheck(
            "tier",
            hard.Count == 0 ? "passed" : "failed",
            $"{TierName(tier)}: {hard.Count} hard, {warnings.Count} warning(s)"));
        return AuditResult(
            source, tier, policy, checks, workspace, archive, sha256, signature,
            hard, warnings, transcript, input.Keep, input.Report);
    }

    private static bool TryTier(DevAuditInput input, out DevAuditTier tier, out string? error)
    {
        error = null;
        var text = input.Tier?.Trim().ToLowerInvariant();
        if (input.Publish && text is not null && text != "publish")
        {
            tier = DevAuditTier.Publish;
            error = "--publish cannot be combined with a different --tier.";
            return false;
        }
        if (input.Publish || text == "publish")
        {
            tier = DevAuditTier.Publish;
            return true;
        }
        switch (text)
        {
            case null or "" or "draft":
                tier = DevAuditTier.Draft;
                return true;
            case "preview":
                tier = DevAuditTier.Preview;
                return true;
            default:
                tier = DevAuditTier.Draft;
                error = $"Unknown audit tier '{input.Tier}'. Use draft, preview or publish.";
                return false;
        }
    }

    private static string TierName(DevAuditTier tier) => tier switch
    {
        DevAuditTier.Draft => "draft",
        DevAuditTier.Preview => "preview",
        DevAuditTier.Publish => "publish",
        _ => "draft",
    };

    private static string? SignatureState(string output)
    {
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var text = string.Join(
                ' ',
                line.Split(' ', StringSplitOptions.RemoveEmptyEntries));
            if (text.EndsWith("Signature: signed", StringComparison.Ordinal)
                || text.EndsWith("Verification: signed", StringComparison.Ordinal))
            {
                return "signed";
            }
            if (text.EndsWith("Signature: unsigned", StringComparison.Ordinal)
                || text.EndsWith("Verification: unsigned", StringComparison.Ordinal))
            {
                return "unsigned";
            }
        }
        return null;
    }

    private ProductCommandResult AuditResult(
        string source,
        DevAuditTier tier,
        DevPolicyResult policy,
        IReadOnlyList<DevAuditCheck> checks,
        DevWorkspace workspace,
        string? archive,
        string? sha256,
        string signature,
        IReadOnlyList<string> hard,
        IReadOnlyList<string> warnings,
        StringBuilder transcript,
        bool keep,
        string? report)
    {
        var succeeded = hard.Count == 0;
        var reportPath = string.IsNullOrWhiteSpace(report)
            ? null
            : Path.GetFullPath(report);
        var fields = new List<ResultField>
        {
            new("Module", policy.ModuleId ?? "(unknown)"),
            new("Version", policy.Version ?? "(unknown)"),
            new("Tier", TierName(tier)),
            new("Source", source),
            new("Package", archive ?? "(none)"),
            new("SHA256", sha256 ?? "(none)"),
            new("Signature", signature),
            new("Policy", $"{policy.Hard.Count} hard, {policy.Warnings.Count} warning(s)"),
            new("Checks", $"{checks.Count(check => check.Status == "passed")} passed, "
                + $"{checks.Count(check => check.Status == "failed")} failed, "
                + $"{checks.Count(check => check.Status == "warning")} warning(s)"),
            new("Result", succeeded ? "passed" : "FAILED"),
            new("Root", workspace.Root),
            new("Kept", keep ? "yes" : "no"),
        };
        if (reportPath is not null)
            fields.Add(new ResultField("Report", reportPath));
        foreach (var check in checks)
            fields.Add(new ResultField("Check", $"{check.Name}: {check.Status} — {check.Detail}"));
        foreach (var problem in hard)
            fields.Add(new ResultField("Hard", problem));
        foreach (var warning in warnings)
            fields.Add(new ResultField("Warning", warning));
        if (transcript.Length > 0)
            fields.Add(new ResultField("Output", transcript.ToString().TrimEnd()));
        var view = new DevAuditView(
            policy.ModuleId,
            policy.Version,
            TierName(tier),
            source,
            archive,
            sha256,
            signature,
            succeeded,
            checks.ToArray(),
            hard.ToArray(),
            warnings.ToArray(),
            transcript.ToString(),
            keep ? workspace.Root : null,
            reportPath);
        var error = succeeded
            ? null
            : reportPath is not null && File.Exists(reportPath)
                ? new ProductError(
                    "dev.audit-failed",
                    "The module audit found blocking findings.")
                : new ProductError(
                    "dev.audit-failed",
                    "The module audit did not pass.");
        if (reportPath is not null)
        {
            try
            {
                var directory = Path.GetDirectoryName(reportPath);
                if (!string.IsNullOrWhiteSpace(directory))
                    Directory.CreateDirectory(directory);
                File.WriteAllText(reportPath, JsonSerializer.Serialize(view, AuditReportJson) + "\n");
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException or ArgumentException)
            {
                fields.Add(new ResultField("Error", $"Could not write the audit report: {exception.Message}"));
                succeeded = false;
                error = new ProductError(
                    "dev.audit-report-failed",
                    $"Could not write the audit report: {exception.Message}");
                view = view with { Succeeded = false };
            }
        }
        return new ProductCommandResult(succeeded, fields, view) { Error = error };
    }
}

/// <summary>One machine-readable audit check.</summary>
internal sealed record DevAuditCheck(string Name, string Status, string Detail);

/// <summary>The typed result of a module audit. Checks are the JSON scorecard.</summary>
internal sealed record DevAuditView(
    string? Module,
    string? Version,
    string Tier,
    string Source,
    string? Package,
    string? Sha256,
    string Signature,
    bool Succeeded,
    IReadOnlyList<DevAuditCheck> Checks,
    IReadOnlyList<string> Hard,
    IReadOnlyList<string> Warnings,
    string Output,
    string? Root,
    string? Report)
{
    public int PayloadSchemaVersion { get; init; } = DevPayload.SchemaVersion;
}
