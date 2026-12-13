using System.Globalization;
using Re.Vocab.Core;

namespace Re.Module.Dev;

internal sealed partial class DevOperations
{
    private async Task<ProductCommandResult> DoctorAsync(CancellationToken ct)
    {
        var portText = environment.GetEnvironmentVariable("ROOKD_PORT");
        var port = string.IsNullOrWhiteSpace(portText) ? "47654" : portText;
        var portValid = int.TryParse(
            port, NumberStyles.None, CultureInfo.InvariantCulture, out var portNumber)
            && portNumber is > 0 and <= 65535;
        var isolated = info.ActiveRoot is not null;
        var launcher = File.Exists(info.Executable);
        var bundle = Directory.Exists(info.BaseDirectory);
        var modules = Directory.Exists(Path.Combine(info.BaseDirectory, "modules"));
        var dotnet = await ToolAsync("dotnet", "--version", ct).ConfigureAwait(false);
        var tar = await ToolAsync("tar", "--version", ct).ConfigureAwait(false);
        var git = await ToolAsync("git", "--version", ct).ConfigureAwait(false);
        var signingKey = string.IsNullOrWhiteSpace(
            environment.GetEnvironmentVariable("RL_MODULE_SIGNING_KEY"))
            ? "not set"
            : "set";
        var required = isolated && launcher && bundle && modules && portValid
            && dotnet.StartsWith("available:", StringComparison.Ordinal)
            && tar.StartsWith("available:", StringComparison.Ordinal);
        var status = required ? "ok" : "warning";
        var next = isolated
            ? "rl --profile <root> dev environment"
            : "rl --profile <root> dev profile";
        return new ProductCommandResult(
            true,
            [
                new ResultField("Status", status),
                new ResultField("Profile isolated", isolated ? "yes" : "no"),
                new ResultField("Launcher", launcher ? info.Executable : $"{info.Executable} (missing)"),
                new ResultField("Bundle", bundle ? info.BaseDirectory : $"{info.BaseDirectory} (missing)"),
                new ResultField("Modules", modules ? "present" : "missing"),
                new ResultField("Port", portValid ? port : $"{port} (invalid)"),
                new ResultField("Daemon socket", info.DaemonSocket),
                new ResultField("dotnet", dotnet),
                new ResultField("tar", tar),
                new ResultField("git", git),
                new ResultField("Signing key", signingKey),
                new ResultField("Next", next),
            ],
            new DevDoctorView(
                status,
                isolated,
                launcher,
                bundle,
                modules,
                port,
                portValid,
                info.DaemonSocket,
                dotnet,
                tar,
                git,
                signingKey,
                next));
    }

    private static async Task<string> ToolAsync(
        string file, string versionArgument, CancellationToken ct)
    {
        var result = await DevProcess.RunAsync(
            file,
            [versionArgument],
            workingDirectory: null,
            environment: null,
            TimeSpan.FromSeconds(5),
            ct).ConfigureAwait(false);
        if (result.TimedOut)
            return "timed out";
        if (!result.Succeeded)
        {
            var detail = result.Output.Trim();
            return detail.Length == 0 ? "not found" : $"error: {detail}";
        }
        var line = result.Output
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(value => value.Trim())
            .FirstOrDefault(value => value.Length > 0)
            ?? "available";
        return $"available: {line}";
    }
}

/// <summary>The typed result of the developer environment doctor.</summary>
internal sealed record DevDoctorView(
    string Status,
    bool ProfileIsolated,
    bool Launcher,
    bool Bundle,
    bool Modules,
    string Port,
    bool PortValid,
    string DaemonSocket,
    string Dotnet,
    string Tar,
    string Git,
    string SigningKey,
    string Next)
{
    public int PayloadSchemaVersion { get; init; } = DevPayload.SchemaVersion;
}
