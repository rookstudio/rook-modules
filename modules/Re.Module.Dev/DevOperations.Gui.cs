using Re.Vocab.Core;
using System.Globalization;

namespace Re.Module.Dev;

internal sealed partial class DevOperations
{
    private async Task<ProductCommandResult> GuiAsync(DevGuiInput input, CancellationToken ct)
    {
        if (info.ActiveRoot is not { } root)
        {
            return ProductCommandResult.Failure(
                "dev gui requires an isolated profile. Re-run with "
                + "`rl --profile <dir> dev gui`.");
        }

        var launcher = ResolveDesktopLauncher(input.Launcher);
        if (launcher is null)
        {
            return ProductCommandResult.Failure(
                "No desktop launcher found. Pass --launcher <run.sh|scripts/desktop.sh> or set "
                + "ROOK_DESKTOP_LAUNCHER. The source checkout path is scripts/desktop.sh; an "
                + "installed desktop bundle has run.sh beside rl.");
        }

        var portText = input.Port
            ?? environment.GetEnvironmentVariable("ROOKD_PORT")
            ?? "47654";
        if (!int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out var port)
            || port is < 1 or > 65535)
        {
            return ProductCommandResult.Failure($"'{portText}' is not a valid rookd port.");
        }

        var runEnvironment = new Dictionary<string, string?>
        {
            ["RL_PROFILE"] = root,
            ["ROOKD_PORT"] = port.ToString(CultureInfo.InvariantCulture),
            ["ROOK_RL"] = info.Executable,
        };

        if (input.DryRun)
        {
            return new ProductCommandResult(
                true,
                [
                    new ResultField("Launcher", launcher),
                    new ResultField("Profile", root),
                    new ResultField("Port", port.ToString(CultureInfo.InvariantCulture)),
                    new ResultField("ROOK_RL", info.Executable),
                    new ResultField("Run", "dry run; no process started"),
                ],
                new DevGuiView(launcher, root, port, "dry-run", 0, string.Empty));
        }

        var run = await DevProcess.RunAsync(
            launcher,
            [],
            Path.GetDirectoryName(launcher),
            runEnvironment,
            TimeSpan.FromHours(12),
            ct).ConfigureAwait(false);
        var fields = new List<ResultField>
        {
            new("Launcher", launcher),
            new("Profile", root),
            new("Port", port.ToString(CultureInfo.InvariantCulture)),
            new("Exit", run.ExitCode.ToString(CultureInfo.InvariantCulture)),
        };
        if (run.Output.Length > 0)
            fields.Add(new ResultField("Output", run.Output));
        if (!run.Succeeded)
            fields.Add(new ResultField("Error", "The desktop launcher did not exit successfully."));
        return new ProductCommandResult(
            run.Succeeded,
            fields,
            new DevGuiView(launcher, root, port, "run", run.ExitCode, run.Output))
        {
            Error = run.Succeeded
                ? null
                : new ProductError(
                    "dev.gui-failed",
                    "The desktop launcher did not exit successfully."),
        };
    }

    private string? ResolveDesktopLauncher(string? explicitPath)
    {
        var requested = string.IsNullOrWhiteSpace(explicitPath)
            ? environment.GetEnvironmentVariable("ROOK_DESKTOP_LAUNCHER")
            : explicitPath;
        if (!string.IsNullOrWhiteSpace(requested))
        {
            var full = Path.GetFullPath(requested);
            if (Directory.Exists(full))
            {
                var nested = Path.Combine(full, "run.sh");
                if (File.Exists(nested))
                    return nested;
                nested = Path.Combine(full, "scripts", "desktop.sh");
                if (File.Exists(nested))
                    return nested;
            }
            return File.Exists(full) ? full : null;
        }

        var besideLauncher = Path.Combine(info.BaseDirectory, "run.sh");
        if (File.Exists(besideLauncher))
            return besideLauncher;

        var current = new DirectoryInfo(info.BaseDirectory);
        for (var depth = 0; current is not null && depth < 8; depth++, current = current.Parent)
        {
            var script = Path.Combine(current.FullName, "scripts", "desktop.sh");
            if (File.Exists(script))
                return script;
        }

        var data = environment.GetEnvironmentVariable("XDG_DATA_HOME");
        if (string.IsNullOrWhiteSpace(data))
        {
            var home = environment.GetEnvironmentVariable("HOME");
            if (!string.IsNullOrWhiteSpace(home))
                data = Path.Combine(home, ".local", "share");
        }
        if (!string.IsNullOrWhiteSpace(data))
        {
            var installed = Path.Combine(data, "rook", "app", "run.sh");
            if (File.Exists(installed))
                return installed;
        }
        return null;
    }
}

/// <summary>The typed result of a desktop development launch.</summary>
internal sealed record DevGuiView(
    string Launcher,
    string Profile,
    int Port,
    string Mode,
    int ExitCode,
    string Output)
{
    public int PayloadSchemaVersion { get; init; } = DevPayload.SchemaVersion;
}
