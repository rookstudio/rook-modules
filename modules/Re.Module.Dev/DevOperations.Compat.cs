using System.Globalization;
using System.Text.Json;
using Re.Module.Sdk;
using Re.Vocab.Core;

namespace Re.Module.Dev;

internal sealed partial class DevOperations
{
    private const int MaximumSchemaVersion = 4;
    private const string InProcessExecution = "in-process";
    private const string IsolatedExecution = "isolated";

    private static ProductCommandResult Compat(DevCompatInput input)
    {
        if (string.IsNullOrWhiteSpace(input.Project))
            return ProductCommandResult.Failure("dev compat needs a module directory or package.");
        try
        {
            var snapshot = DevSnapshots.Read(input.Project, hashFiles: false);
            var manifest = snapshot.Manifest;
            var hostApi = ModuleContract.Version;
            var platform = CurrentPlatform();
            var checks = new List<DevCompatCheck>
            {
                HostApiCheck(manifest, hostApi),
                SchemaCheck(manifest),
                ContractCheck(manifest),
                ExecutionCheck(manifest),
                PlatformCheck(manifest, platform),
            };
            if (manifest.Issues.Count > 0)
            {
                checks.Add(new DevCompatCheck(
                    "manifest",
                    "warning",
                    string.Join("; ", manifest.Issues)));
            }

            var status = checks.Any(check => check.Status == "fail")
                ? "incompatible"
                : checks.Any(check => check.Status == "warning")
                    ? "warning"
                    : "compatible";
            var next = status switch
            {
                "incompatible" =>
                    $"Correct the failing manifest fields, then rerun `rl dev compat {snapshot.Source}`.",
                "warning" when snapshot.Package is null => $"rl module check \"{snapshot.Source}\"",
                "warning" => $"rl module verify \"{snapshot.Source}\"",
                _ when snapshot.Package is null => $"rl module pack \"{snapshot.Source}\"",
                _ => $"rl module verify \"{snapshot.Source}\"",
            };
            var fields = new List<ResultField>
            {
                new("Module", manifest.Module ?? "(missing)"),
                new("Version", manifest.Version ?? "(missing)"),
                new("Host API", hostApi.ToString(CultureInfo.InvariantCulture)),
                new("Module min API", manifest.MinHostApi?.ToString(CultureInfo.InvariantCulture) ?? "(missing)"),
                new("Schema", manifest.SchemaVersion.ToString(CultureInfo.InvariantCulture)),
                new("Contract", manifest.ContractVersion?.ToString(CultureInfo.InvariantCulture) ?? "(not declared)"),
                new("Platform", platform),
                new("Status", status),
                new("Next", next),
            };
            foreach (var check in checks)
                fields.Add(new ResultField("Check", $"{check.Name}: {check.Status} - {check.Detail}"));
            var compatible = status != "incompatible";
            return new ProductCommandResult(
                compatible,
                fields,
                new DevCompatView(
                    manifest.Module,
                    manifest.Version,
                    hostApi,
                    manifest.MinHostApi,
                    manifest.SchemaVersion,
                    manifest.ContractVersion,
                    hostApi,
                    string.IsNullOrWhiteSpace(manifest.Execution) ? InProcessExecution : manifest.Execution,
                    platform,
                    status,
                    next,
                    checks))
            {
                Error = compatible
                    ? null
                    : new ProductError(
                        "dev.incompatible",
                        "The module manifest is not compatible with this host."),
            };
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or InvalidDataException
                or JsonException)
        {
            return ProductCommandResult.Failure($"Could not check the module: {exception.Message}");
        }
    }

    private static DevCompatCheck HostApiCheck(DevManifestFacts manifest, int hostApi)
    {
        if (manifest.MinHostApi is not { } minimum)
            return new DevCompatCheck(
                "hostApi", "warning", "minHostApi is missing; the host requires a positive integer.");
        if (minimum < 1)
            return new DevCompatCheck(
                "hostApi", "warning", $"minHostApi {minimum} is below the minimum host API 1.");
        return minimum > hostApi
            ? new DevCompatCheck(
                "hostApi", "fail", $"requires host API {minimum}; this host provides {hostApi}.")
            : new DevCompatCheck("hostApi", "pass", $"requires host API {minimum}; host provides {hostApi}.");
    }

    private static DevCompatCheck SchemaCheck(DevManifestFacts manifest) =>
        manifest.SchemaVersion switch
        {
            > MaximumSchemaVersion => new DevCompatCheck(
                "schema",
                "fail",
                $"declares manifest schema {manifest.SchemaVersion}; this host supports 1 through {MaximumSchemaVersion}."),
            < 1 => new DevCompatCheck(
                "schema", "warning", $"declares manifest schema {manifest.SchemaVersion}; the minimum is 1."),
            _ => new DevCompatCheck(
                "schema", "pass", $"schema {manifest.SchemaVersion} of 1 through {MaximumSchemaVersion}."),
        };

    private static DevCompatCheck ContractCheck(DevManifestFacts manifest)
    {
        if (manifest.ContractVersion is not { } declared)
            return new DevCompatCheck(
                "contract",
                "pass",
                "contractVersion is not declared; the assembly reference is authoritative.");
        return declared == ModuleContract.Version
            ? new DevCompatCheck("contract", "pass", $"declares module contract {declared}.")
            : new DevCompatCheck(
                "contract",
                "warning",
                $"declares module contract {declared}; this host speaks {ModuleContract.Version}. "
                + "The assembly reference is authoritative.");
    }

    private static DevCompatCheck ExecutionCheck(DevManifestFacts manifest)
    {
        var execution = string.IsNullOrWhiteSpace(manifest.Execution)
            ? InProcessExecution
            : manifest.Execution.Trim().ToLowerInvariant();
        return execution is InProcessExecution or IsolatedExecution
            ? new DevCompatCheck("execution", "pass", $"{execution}.")
            : new DevCompatCheck(
                "execution",
                "fail",
                $"declares '{manifest.Execution}'; supported values are '{InProcessExecution}' and '{IsolatedExecution}'.");
    }

    private static DevCompatCheck PlatformCheck(DevManifestFacts manifest, string platform)
    {
        if (manifest.Platforms.Count == 0)
            return new DevCompatCheck("platform", "pass", $"{platform}; the module supports every platform.");
        var supported = manifest.Platforms.Contains(platform, StringComparer.OrdinalIgnoreCase);
        return supported
            ? new DevCompatCheck("platform", "pass", $"{platform} is declared.")
            : new DevCompatCheck(
                "platform",
                "fail",
                $"declares {string.Join(", ", manifest.Platforms)}; this host is {platform}.");
    }

    private static string CurrentPlatform() =>
        OperatingSystem.IsLinux() ? "linux"
        : OperatingSystem.IsWindows() ? "windows"
        : OperatingSystem.IsMacOS() ? "macos"
        : OperatingSystem.IsFreeBSD() ? "freebsd"
        : OperatingSystem.IsAndroid() ? "android"
        : OperatingSystem.IsIOS() ? "ios"
        : "unknown";
}

/// <summary>One static compatibility check against the running host.</summary>
internal sealed record DevCompatCheck(string Name, string Status, string Detail);

/// <summary>The typed result of a static module/host compatibility check.</summary>
internal sealed record DevCompatView(
    string? Module,
    string? Version,
    int HostApi,
    int? ModuleMinApi,
    int SchemaVersion,
    int? ContractVersion,
    int HostContractVersion,
    string Execution,
    string Platform,
    string Status,
    string Next,
    IReadOnlyList<DevCompatCheck> Checks)
{
    public int PayloadSchemaVersion { get; init; } = DevPayload.SchemaVersion;
}
