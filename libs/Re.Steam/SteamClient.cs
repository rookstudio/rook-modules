using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Re.Steam;

/// <summary>Runs one Steam command line. Injected so argument construction can be tested without a
/// Steam client, and so a future platform can replace the process boundary.</summary>
public interface ISteamCommandRunner
{
    /// <summary>Starts the command and waits for the client's short-lived front process.</summary>
    Task<SteamCommandResult> RunAsync(SteamCommandSpec spec, CancellationToken ct);
}

/// <summary>The Steam client boundary. It never asks for credentials and never waits for a game:
/// Steam owns the process tree once a launch or install is accepted. An argument-free launch uses
/// Valve's documented <c>steam://run/&lt;appid&gt;</c> URL; install and verify are user-initiated
/// browser-protocol deep links. The caller must require explicit consent.</summary>
public sealed class SteamClient(
    SteamEnvironment environment,
    ISteamCommandRunner? runner = null)
{
    private const string FlatpakId = "com.valvesoftware.Steam";
    private readonly ISteamCommandRunner _runner = runner ?? new ProcessSteamCommandRunner();

    /// <summary>The discovered Steam installation.</summary>
    public SteamEnvironment Environment { get; } = environment;

    /// <summary>Whether a client executable was found or can be resolved from PATH.</summary>
    public bool Available => !string.IsNullOrWhiteSpace(Environment.Executable);

    /// <summary>Builds the launch request. Without arguments it uses Valve's documented
    /// <c>steam://run/&lt;appid&gt;</c> URL. Explicit arguments stay on the client's
    /// <c>-applaunch</c> front end: Steam's URL command-line form is not reliable across current
    /// clients, while the argument-free URL is the path Valve documents for restarting a game
    /// through Steam.</summary>
    public SteamCommandSpec LaunchSpec(uint appId, IReadOnlyList<string>? arguments = null)
    {
        var args = Prefix();
        if (arguments is null or { Count: 0 })
        {
            args.Add($"steam://run/{appId.ToString(CultureInfo.InvariantCulture)}");
        }
        else
        {
            args.Add("-applaunch");
            args.Add(appId.ToString(CultureInfo.InvariantCulture));
            args.AddRange(arguments);
        }
        return new SteamCommandSpec(Environment.Executable, args) { WaitForExit = false };
    }

    /// <summary>Builds Steam's direct-install deep link. Valve uses this form in its Steamworks
    /// documentation for the SteamOS Devkit Client; the user must ask for it explicitly.</summary>
    public SteamCommandSpec InstallSpec(uint appId)
    {
        var args = Prefix();
        args.Add($"steam://install/{appId.ToString(CultureInfo.InvariantCulture)}");
        return new SteamCommandSpec(Environment.Executable, args) { WaitForExit = false };
    }

    /// <summary>Builds the Steam browser-protocol verify link. It is not a Steamworks SDK
    /// contract and needs explicit user consent, but it is a deep link rather than process or UI
    /// automation.</summary>
    public SteamCommandSpec ValidateSpec(uint appId)
    {
        var args = Prefix();
        args.Add($"steam://validate/{appId.ToString(CultureInfo.InvariantCulture)}");
        return new SteamCommandSpec(Environment.Executable, args) { WaitForExit = false };
    }

    /// <summary>Builds one Workshop download invocation for every id. Valve does not document this
    /// client command, it is not a subscription, and Steam will not auto-update the result. Callers
    /// must require explicit user consent and must not present it as a supported API.</summary>
    public SteamCommandSpec WorkshopDownloadSpec(uint appId, IReadOnlyList<ulong> itemIds)
    {
        ArgumentNullException.ThrowIfNull(itemIds);
        var args = Prefix();
        foreach (var itemId in itemIds.Distinct())
        {
            args.Add("+workshop_download_item");
            args.Add(appId.ToString(CultureInfo.InvariantCulture));
            args.Add(itemId.ToString(CultureInfo.InvariantCulture));
        }
        return new SteamCommandSpec(Environment.Executable, args) { WaitForExit = false };
    }

    /// <summary>Asks Steam to launch an installed app.</summary>
    public Task<SteamCommandResult> LaunchAsync(
        uint appId,
        IReadOnlyList<string>? arguments,
        CancellationToken ct) =>
        _runner.RunAsync(LaunchSpec(appId, arguments), ct);

    /// <summary>Asks Steam to install the app through its direct-install deep link.</summary>
    public Task<SteamCommandResult> InstallAsync(uint appId, CancellationToken ct) =>
        _runner.RunAsync(InstallSpec(appId), ct);

    /// <summary>Asks Steam to verify an installed app through its browser-protocol deep link.</summary>
    public Task<SteamCommandResult> ValidateAsync(uint appId, CancellationToken ct) =>
        _runner.RunAsync(ValidateSpec(appId), ct);

    /// <summary>Asks the running Steam client to download Workshop items.</summary>
    public Task<SteamCommandResult> DownloadWorkshopAsync(
        uint appId,
        IReadOnlyList<ulong> itemIds,
        CancellationToken ct) =>
        _runner.RunAsync(WorkshopDownloadSpec(appId, itemIds), ct);

    private List<string> Prefix()
    {
        var args = new List<string>();
        if (Environment.IsFlatpak)
        {
            args.Add("run");
            args.Add(FlatpakId);
        }
        return args;
    }
}

/// <summary>A bounded process runner for Steam's CLI front end. It caps captured output and never
/// kills Steam's tree: only the short-lived command process is this launcher's child.</summary>
internal sealed class ProcessSteamCommandRunner : ISteamCommandRunner
{
    private const int OutputLimit = 64 * 1024;
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

    public async Task<SteamCommandResult> RunAsync(SteamCommandSpec spec, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(spec);
        if (string.IsNullOrWhiteSpace(spec.Program))
            return new SteamCommandResult(false, null, string.Empty, "Steam executable is unavailable.");

        var handoff = !spec.WaitForExit;
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = spec.Program,
                UseShellExecute = false,
                // Even a handoff must not inherit the caller's stdout/stderr: Steam's
                // descendants keep those descriptors open and a piped `rl recipe play` then
                // waits for a game/Steam process that it never owns.
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            },
        };
        foreach (var argument in spec.Arguments)
            process.StartInfo.ArgumentList.Add(argument);

        try
        {
            if (!process.Start())
                return new SteamCommandResult(false, null, string.Empty, "Steam did not start.");
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception
            or InvalidOperationException)
        {
            return new SteamCommandResult(false, null, string.Empty, exception.Message);
        }

        if (handoff)
        {
            _ = DrainAsync(process.StandardOutput);
            _ = DrainAsync(process.StandardError);
            return new SteamCommandResult(true, null, string.Empty, string.Empty);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(DefaultTimeout);
        var stdout = ReadBoundedAsync(process.StandardOutput, timeout.Token);
        var stderr = ReadBoundedAsync(process.StandardError, timeout.Token);
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            TryKill(process);
            return new SteamCommandResult(
                true, null, await ReadAfterKillAsync(stdout).ConfigureAwait(false),
                "Steam did not finish the request within 30 seconds.");
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            throw;
        }

        return new SteamCommandResult(
            true,
            process.ExitCode,
            await stdout.ConfigureAwait(false),
            await stderr.ConfigureAwait(false));
    }

    private static async Task DrainAsync(StreamReader reader)
    {
        try
        {
            var buffer = new char[4096];
            while (await reader.ReadAsync(buffer).ConfigureAwait(false) > 0)
            {
            }
        }
        catch (Exception exception) when (exception is IOException
            or ObjectDisposedException
            or InvalidOperationException)
        {
            // The handoff process may exit or be disposed before its pipe drains.
        }
    }

    private static async Task<string> ReadAfterKillAsync(Task<string> read)
    {
        try
        {
            return await read.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return string.Empty;
        }
    }

    private static async Task<string> ReadBoundedAsync(
        StreamReader reader,
        CancellationToken ct)
    {
        var buffer = new char[4096];
        var value = new StringBuilder();
        while (value.Length < OutputLimit)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
            if (read == 0)
                break;
            var take = Math.Min(read, OutputLimit - value.Length);
            value.Append(buffer, 0, take);
        }
        return value.ToString();
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: false);
        }
        catch (Exception exception) when (exception is InvalidOperationException
            or System.ComponentModel.Win32Exception)
        {
            // The process exited between the check and the kill.
        }
    }
}
