using System.Globalization;
using Re.Abi;
using Re.Kernel.Contracts;
using Re.Steam;
using Re.Vocab.Core;

namespace Re.Module.Steam;

/// <summary>Describes and hands a Steam store card's launch to the discovered Steam client. Steam
/// owns the install, the compatibility tool and the actual game process; the approved request
/// starts the client and returns without supervising the game.</summary>
internal sealed class SteamDirectLaunch(SteamCatalog catalog) : ILaunchable
{
    /// <summary>The subject kind registered for a direct Steam app launch.</summary>
    internal const string Kind = "steam:app";

    private readonly SteamCatalog _catalog =
        catalog ?? throw new ArgumentNullException(nameof(catalog));

    /// <inheritdoc />
    public Task<LaunchDescription> DescribeAsync(
        EntityRef subject,
        LaunchRequest request,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var resolved = Resolve(subject, request, ct);
        var id = resolved.AppId.ToString(CultureInfo.InvariantCulture);
        return Task.FromResult(new LaunchDescription(
            resolved.Invocation.Command.Program,
            resolved.Invocation.Command.Arguments,
            resolved.Invocation.WorkingArea,
            new Dictionary<string, string>(StringComparer.Ordinal),
            new Dictionary<string, SecretRef>(StringComparer.Ordinal),
            ProcessOwnership.Handoff,
            Caveat: "Steam owns the game process, its compatibility tool and its exit; Rook hands "
                + "the launch to the Steam client and does not supervise the game.",
            Play: new PlayDescriptor(
                SteamGameStatus.IdPrefix + id,
                resolved.Status.AppName ?? $"Steam app {id}",
                InstanceId: "install",
                InstanceName: resolved.Status.AppName,
                Version: resolved.Status.BuildId,
                Tracking: PlayTracking.External)));
    }

    /// <inheritdoc />
    public Task<ProcessOutcome> StartAsync(
        EntityRef subject,
        LaunchRequest request,
        LaunchDescription approved,
        IProcessStarter starter,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(approved);
        ArgumentNullException.ThrowIfNull(starter);
        Resolved resolved;
        try
        {
            resolved = Resolve(subject, request, ct);
        }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException)
        {
            return Task.FromResult(Refused(exception.Message));
        }

        if (!string.Equals(
                approved.Executable,
                resolved.Invocation.Command.Program,
                StringComparison.Ordinal)
            || !approved.Arguments.SequenceEqual(
                resolved.Invocation.Command.Arguments,
                StringComparer.Ordinal)
            || !string.Equals(
                approved.WorkingArea,
                resolved.Invocation.WorkingArea,
                StringComparison.Ordinal)
            || approved.Ownership != ProcessOwnership.Handoff)
        {
            return Task.FromResult(Refused(
                "The approved Steam launch description does not match the current client "
                + "command. Preview and approve the launch again."));
        }

        // The approved description is what the platform previewed and consented to. Start it
        // verbatim through the supplied boundary; the Steam client, not Rook, owns the game.
        var spec = new ProcessSpec(
            approved.Executable,
            approved.Arguments,
            approved.WorkingArea,
            approved.Areas,
            approved.Environment,
            approved.Secrets,
            WaitForExit: false,
            new Dictionary<string, string>(StringComparer.Ordinal),
            ProcessOwnership.Handoff);
        return starter.StartAsync(spec, ct);
    }

    internal static bool TryParseSubject(string subject, out uint appId)
    {
        appId = 0;
        if (string.IsNullOrWhiteSpace(subject))
            return false;
        if (!uint.TryParse(subject, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
            || parsed == 0)
            return false;
        if (!string.Equals(
                subject,
                parsed.ToString(CultureInfo.InvariantCulture),
                StringComparison.Ordinal))
            return false;
        appId = parsed;
        return true;
    }

    private Resolved Resolve(EntityRef subject, LaunchRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!string.Equals(subject.Kind, Kind, StringComparison.Ordinal))
            throw new ArgumentException("The subject is not a Steam app launch.", nameof(subject));
        RejectUnsupported(request);
        if (!TryParseSubject(subject.Id, out var appId))
            throw new InvalidOperationException($"'{subject.Id}' is not an exact Steam app id.");
        if (!_catalog.ClientAvailable || string.IsNullOrWhiteSpace(_catalog.Root))
        {
            throw new InvalidOperationException(
                "The Steam client was not found. Install Steam, then run: rl steam list");
        }
        var game = _catalog.Games.FirstOrDefault(item => item.AppId == appId);
        if (game is null)
        {
            throw new InvalidOperationException(
                $"Steam app {appId.ToString(CultureInfo.InvariantCulture)} is not an installed "
                + "Steam game. Run 'rl steam list'.");
        }
        var status = _catalog.Status(appId, game);
        if (status.InstallState == SteamInstallState.FilesCorrupt)
        {
            throw new InvalidOperationException(
                $"Steam reports missing or corrupt files for app "
                + $"{appId.ToString(CultureInfo.InvariantCulture)}. Verify the install in Steam, "
                + $"then run 'rl steam status {appId.ToString(CultureInfo.InvariantCulture)}'.");
        }
        if (!SteamInstallState.IsLaunchable(status.InstallState))
        {
            throw new InvalidOperationException(
                $"Steam app {appId.ToString(CultureInfo.InvariantCulture)} is "
                + $"{status.InstallState}; wait for Steam to finish, then run "
                + $"'rl steam status {appId.ToString(CultureInfo.InvariantCulture)}'.");
        }
        if (status.Launch.CompatToolInstalled == false)
        {
            var fix = status.Launch.CompatToolIsGlobal
                ? "Install it in Steam, or change Steam's global compatibility default."
                : "Install that compatibility tool in Steam, or remove the per-app mapping.";
            throw new InvalidOperationException(
                status.Launch.CompatToolIsGlobal
                    ? $"Steam's global compatibility tool '{status.Launch.CompatTool}' is not "
                        + "installed. " + fix
                    : $"Steam maps app {appId.ToString(CultureInfo.InvariantCulture)} to "
                        + $"'{status.Launch.CompatTool}', which is not installed. " + fix);
        }
        var invocation = _catalog.LaunchInvocation(appId)
            ?? throw new InvalidOperationException(
                "The Steam client was not found. Install Steam, then run: rl steam list");
        return new Resolved(appId, status, invocation);
    }

    private static void RejectUnsupported(LaunchRequest request)
    {
        if (request.ExecutableTarget is not null)
        {
            throw new InvalidOperationException(
                "The Steam direct launch uses the discovered Steam client and does not accept "
                + "an executable override.");
        }
        if (request.Arguments is { Count: > 0 })
        {
            throw new InvalidOperationException(
                "The Steam direct launch does not accept extra launch arguments; configure them "
                + "in Steam's own launch options.");
        }
        if (request.Offline)
        {
            throw new InvalidOperationException(
                "The Steam direct launch does not support an offline request; Steam owns the "
                + "account and session.");
        }
        if (!string.IsNullOrWhiteSpace(request.ServerAddress) || request.ServerPort is not null)
        {
            throw new InvalidOperationException(
                "The Steam direct launch does not support a server address or port.");
        }
        if (request.Identity is { } identity
            && (identity.Mode != LaunchIdentityMode.Default || identity.Id is not null))
        {
            throw new InvalidOperationException(
                "The Steam direct launch uses Steam's selected account and does not accept an "
                + "identity override.");
        }
    }

    private static ProcessOutcome Refused(string error) => new(
        Started: false,
        Successful: false,
        ExitCode: null,
        StandardOutput: null,
        StandardError: null,
        Error: error,
        TimeSpan.Zero);

    private sealed record Resolved(
        uint AppId,
        SteamAppStatus Status,
        SteamLaunchInvocation Invocation);
}

/// <summary>Declares the exact Steam client working area a handed-off launch may read. Rook writes
/// no Steam or game file during this launch, so the root is borrowed and never claimed as owned.</summary>
internal sealed class SteamLaunchStorage(SteamCatalog catalog) : IStorageBoundaryProvider
{
    private readonly SteamCatalog _catalog =
        catalog ?? throw new ArgumentNullException(nameof(catalog));

    /// <inheritdoc />
    public Task<StorageBoundaryDeclaration> DescribeAsync(
        EntityRef subject,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!string.Equals(subject.Kind, SteamDirectLaunch.Kind, StringComparison.Ordinal))
            throw new ArgumentException("The subject is not a Steam app launch.", nameof(subject));
        if (!SteamDirectLaunch.TryParseSubject(subject.Id, out var appId))
            return Task.FromResult(new StorageBoundaryDeclaration([], []));
        if (!_catalog.Games.Any(game => game.AppId == appId))
            return Task.FromResult(new StorageBoundaryDeclaration([], []));
        var root = _catalog.Root;
        if (string.IsNullOrWhiteSpace(root))
            return Task.FromResult(new StorageBoundaryDeclaration([], []));
        return Task.FromResult(new StorageBoundaryDeclaration(
            [new WritableRootDeclaration("fs", Path.GetFullPath(root), Custody.Borrowed)],
            []));
    }
}
