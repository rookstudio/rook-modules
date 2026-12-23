using System.Globalization;
using Re.Abi;
using Re.Platform;
using Microsoft.Extensions.Logging;
using Re.Module.Sdk;
using Re.Product.Api;
using Re.Vocab.Core;

namespace Re.Module.Discord;

/// <summary>The `discord` command surface. Status is a read; enable/disable persist an opt-in and
/// let the daemon's next observation publish or clear the activity.</summary>
internal interface IDiscordOperations : IProductOperations;

internal sealed record DiscordStatus(
    DiscordSettings Settings,
    DiscordStateRecord? State,
    bool DaemonRunning,
    bool Connected,
    string? Activity,
    string Updated,
    string? Error,
    string? GameId,
    string? GameMode,
    bool JoinEnabled = false,
    string? PendingJoin = null,
    string? PendingJoinError = null);

internal sealed class DiscordPresenceService : IDiscordOperations
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan StateFreshness = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(5);

    private readonly DiscordSettingsStore _settings;
    private readonly DiscordGameModeStore _gameModes;
    private readonly DiscordStateStore _states;
    private readonly IPlayStats? _stats;
    private readonly ModuleOptions _options;
    private readonly TimeProvider _time;
    private readonly Func<IDiscordIpc> _ipcFactory;
    private readonly DiscordPendingJoinStore? _pendingJoins;
    private readonly PartyInviteRegistry? _parties;

    private ILogger? _log;
    private string? _lastGameId;
    private CancellationTokenSource? _loopCts;
    private Task? _loop;
    private IDiscordIpc? _ipc;
    private string? _connectedClientId;
    private DiscordActivity? _lastActivity;

    internal DiscordPresenceService(
        DiscordSettingsStore settings,
        DiscordGameModeStore gameModes,
        DiscordStateStore states,
        IPlayStats? stats,
        ModuleOptions options,
        IPlatformEnvironment environment,
        TimeProvider time,
        Func<IDiscordIpc>? ipcFactory = null,
        DiscordPendingJoinStore? pendingJoins = null,
        PartyInviteRegistry? parties = null)
    {
        _settings = settings;
        _gameModes = gameModes;
        _states = states;
        _stats = stats;
        _options = options;
        _time = time;
        _ipcFactory = ipcFactory
            ?? (() => new DiscordIpcClient(() => new DiscordPipeTransport(environment)));
        _pendingJoins = pendingJoins;
        _parties = parties;
    }

    internal bool IsDaemon => _options.IsDaemon;

    internal Task StartAsync(ILogger log, CancellationToken lifetime)
    {
        if (!_options.IsDaemon || _loop is not null)
            return Task.CompletedTask;
        _log = log;
        _loopCts = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        _loop = Task.Run(() => LoopAsync(_loopCts.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    internal async Task StopAsync()
    {
        var cts = _loopCts;
        var loop = _loop;
        var hadLoop = cts is not null || loop is not null;
        _loopCts = null;
        _loop = null;
        if (cts is not null)
            cts.Cancel();
        if (loop is not null)
        {
            try
            {
                await loop.WaitAsync(StopTimeout).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is TimeoutException or OperationCanceledException)
            {
                _log?.LogWarning(exception, "Discord presence loop did not stop within the deadline.");
            }
        }
        cts?.Dispose();
        if (!hadLoop)
            return;
        await DisconnectAsync(clear: true, CancellationToken.None).ConfigureAwait(false);
        await WriteStateAsync(
            new DiscordStateRecord(
                false, false, null, null, null, null, _time.GetUtcNow(), null),
            CancellationToken.None).ConfigureAwait(false);
    }

    internal async Task TickAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var settings = await _settings.ReadAsync(ct).ConfigureAwait(false);
        var now = _time.GetUtcNow();
        if (!settings.Enabled || settings.ClientId is null)
        {
            await DisconnectAsync(clear: true, ct).ConfigureAwait(false);
            await WriteStateAsync(
                new DiscordStateRecord(
                    false, false, settings.ClientId, null, null, null, now, null),
                ct).ConfigureAwait(false);
            return;
        }

        if (_ipc is null
            || !_ipc.IsConnected
            || !string.Equals(_connectedClientId, settings.ClientId, StringComparison.Ordinal))
        {
            await DisconnectAsync(clear: true, ct).ConfigureAwait(false);
            var connecting = _ipcFactory();
            try
            {
                await connecting.ConnectAsync(settings.ClientId, ct).ConfigureAwait(false);
                connecting.JoinRequested += OnJoinRequested;
                _ipc = connecting;
                _connectedClientId = settings.ClientId;
            }
            catch (Exception exception) when (exception is not OperationCanceledException
                || !ct.IsCancellationRequested)
            {
                await SafeDisposeAsync(connecting).ConfigureAwait(false);
                await WriteStateAsync(
                    new DiscordStateRecord(
                        true, false, settings.ClientId, null, null, null, now,
                        Bound(exception.Message)),
                    ct).ConfigureAwait(false);
                return;
            }
        }

        PlaySession? current = null;
        try
        {
            if (_stats is not null)
                current = await _stats.CurrentAsync(null, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await WriteStateAsync(
                new DiscordStateRecord(
                    true, _ipc.IsConnected, settings.ClientId, _ipc.Endpoint, null, null, now,
                    "Play time is unavailable: " + Bound(exception.Message)),
                ct).ConfigureAwait(false);
            return;
        }

        var modes = await _gameModes.ReadAsync(ct).ConfigureAwait(false);
        var mode = current is null
            ? null
            : ResolveMode(current.GameId, settings.DefaultGameMode, modes);
        var publish = current is null || ShouldPublish(current, mode!);
        _lastGameId = current?.GameId;
        ActivePartyInvite? invite = null;
        if (current is not null && publish && settings.JoinEnabled && _parties is not null)
        {
            invite = await _parties.CurrentAsync(ct).ConfigureAwait(false);
            if (invite is not null
                && !DiscordActivityFactory.GameIdsMatch(invite.GameId, current.GameId))
            {
                invite = null;
            }
        }
        var activity = current is null || publish
            ? DiscordActivityFactory.Create(current, Environment.ProcessId, invite)
            : null;
        if (_lastActivity != activity)
        {
            try
            {
                await _ipc.SetActivityAsync(activity, ct).ConfigureAwait(false);
                _lastActivity = activity;
                if (_ipc.LastError is { Length: > 0 } error)
                {
                    _lastActivity = null;
                    await WriteStateAsync(
                        new DiscordStateRecord(
                            true, _ipc.IsConnected, settings.ClientId, _ipc.Endpoint,
                            activity?.Details, activity?.State, now, Bound(error),
                            current?.GameId, mode),
                        ct).ConfigureAwait(false);
                    return;
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException
                || !ct.IsCancellationRequested)
            {
                await DisconnectAsync(clear: false, CancellationToken.None).ConfigureAwait(false);
                await WriteStateAsync(
                    new DiscordStateRecord(
                        true, false, settings.ClientId, null, null, null, now,
                        Bound(exception.Message)),
                    ct).ConfigureAwait(false);
                return;
            }
        }

        await WriteStateAsync(
            new DiscordStateRecord(
                true,
                _ipc.IsConnected,
                settings.ClientId,
                _ipc.Endpoint,
                activity?.Details,
                activity?.State,
                now,
                _ipc.LastError is { Length: > 0 } pending ? Bound(pending) : null,
                current?.GameId,
                mode),
            ct).ConfigureAwait(false);
    }

    internal async Task<DiscordStatus> StatusAsync(CancellationToken ct)
    {
        var settings = await _settings.ReadAsync(ct).ConfigureAwait(false);
        var state = await _states.ReadAsync(ct).ConfigureAwait(false);
        var now = _time.GetUtcNow();
        var daemonRunning = _options.IsDaemon
            || (state is { Enabled: true } && now - state.UpdatedAt < StateFreshness);
        var connected = daemonRunning && state?.Connected == true;
        var pending = _pendingJoins is null
            ? null
            : await _pendingJoins.ReadAsync(ct).ConfigureAwait(false);
        var activity = state?.Details is { Length: > 0 } details
            ? string.IsNullOrWhiteSpace(state.State) ? details : details + " - " + state.State
            : null;
        var updated = state is null
            ? "never"
            : state.UpdatedAt.ToLocalTime().ToString(
                "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        return new DiscordStatus(
            settings, state, daemonRunning, connected, activity, updated, state?.Error,
            state?.GameId, state?.GameMode,
            settings.JoinEnabled,
            pending?.Code,
            pending?.Error);
    }

    internal async Task<ProductCommandResult> EnableAsync(
        string? clientId, CancellationToken ct)
    {
        var current = await _settings.ReadAsync(ct).ConfigureAwait(false);
        if (!DiscordSettingsStore.TryNormalizeClientId(clientId, out var normalized))
        {
            return ProductCommandResult.Refusal(
                "discord.client-id-invalid",
                "A Discord application id is 15 to 22 decimal digits.");
        }

        normalized ??= current.ClientId;
        if (normalized is null)
        {
            return ProductCommandResult.Failed(new ProductError(
                "discord.client-id-required",
                "Discord Rich Presence needs the public application id of a Discord "
                + "application. Create one in the Discord Developer Portal and pass its id.",
                "rl discord enable"));
        }

        await _settings.WriteAsync(true, normalized, current.JoinEnabled, ct)
            .ConfigureAwait(false);
        return new ProductCommandResult(
            true,
            [
                new ResultField("Enabled", "yes"),
                new ResultField("Client id", normalized),
                new ResultField("Next", "rl discord status"),
            ],
            new DiscordSettingsView(
                true,
                normalized,
                current.JoinEnabled,
                new NextAction("re.product/discord.status")));
    }

    internal async Task<ProductCommandResult> DisableAsync(CancellationToken ct)
    {
        var current = await _settings.ReadAsync(ct).ConfigureAwait(false);
        await _settings.WriteAsync(false, current.ClientId, current.JoinEnabled, ct)
            .ConfigureAwait(false);
        await DisconnectAsync(clear: true, ct).ConfigureAwait(false);
        await WriteStateAsync(
            new DiscordStateRecord(
                false, false, null, null, null, null, _time.GetUtcNow(), null),
            ct).ConfigureAwait(false);
        return new ProductCommandResult(
            true,
            [
                new ResultField("Enabled", "no"),
                new ResultField("Next", "rl discord enable"),
            ],
            new DiscordSettingsView(
                false,
                current.ClientId,
                current.JoinEnabled,
                new NextAction("re.product/discord.enable")));
    }

    internal async Task<ProductCommandResult> SetGameModeAsync(
        string gameId, string? mode, bool clear, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(gameId))
        {
            return ProductCommandResult.Refusal(
                "discord.game-id-required",
                "Pass the stable game id, for example example-game.");
        }

        gameId = gameId.Trim();
        if (clear)
        {
            await _gameModes.WriteAsync(gameId, null, ct).ConfigureAwait(false);
            return new ProductCommandResult(
                true,
                [
                    new ResultField("Game", gameId),
                    new ResultField("Mode", "default"),
                    new ResultField("Next", "rl discord games"),
                ],
                new DiscordGameModeView(
                    gameId,
                    "default",
                    new NextAction("re.product/discord.games")));
        }

        if (!DiscordGameModes.TryNormalize(mode, out var normalized))
        {
            return ProductCommandResult.Refusal(
                "discord.game-mode-invalid",
                "Use auto, rook, or native.");
        }

        await _gameModes.WriteAsync(gameId, normalized, ct).ConfigureAwait(false);
        return new ProductCommandResult(
            true,
            [
                new ResultField("Game", gameId),
                new ResultField("Mode", normalized),
                new ResultField("Next", "rl discord games"),
            ],
            new DiscordGameModeView(
                gameId,
                normalized,
                new NextAction("re.product/discord.games")));
    }

    internal async Task<ProductCommandResult> SetJoinEnabledAsync(
        bool enabled, CancellationToken ct)
    {
        var current = await _settings.ReadAsync(ct).ConfigureAwait(false);
        await _settings.WriteAsync(current.Enabled, current.ClientId, enabled, ct)
            .ConfigureAwait(false);
        return new ProductCommandResult(
            true,
            [
                new ResultField("Join enabled", enabled ? "yes" : "no"),
                new ResultField("Next", enabled
                    ? "rl discord join"
                    : "rl discord status"),
            ],
            new DiscordSettingsView(
                current.Enabled,
                current.ClientId,
                enabled,
                new NextAction(
                    enabled ? "re.product/discord.join" : "re.product/discord.status")));
    }

    internal async Task<ProductCommandResult> JoinAsync(
        DiscordJoinInput input, IExecutionContext context, CancellationToken ct)
    {
        if (input.Enable && input.Disable)
        {
            return ProductCommandResult.Refusal(
                "discord.join-invalid", "Use --enable or --disable, not both.");
        }
        if (input.Enable)
            return await SetJoinEnabledAsync(true, ct).ConfigureAwait(false);
        if (input.Disable)
            return await SetJoinEnabledAsync(false, ct).ConfigureAwait(false);

        var settings = await _settings.ReadAsync(ct).ConfigureAwait(false);
        if (!settings.Enabled || !settings.JoinEnabled)
        {
            return ProductCommandResult.Failed(new ProductError(
                "discord.join-disabled",
                "Discord join is off. Enable Rich Presence and the join opt-in first.",
                "rl discord join --enable"));
        }
        var pending = _pendingJoins is null
            ? null
            : await _pendingJoins.ReadAsync(ct).ConfigureAwait(false);
        var code = string.IsNullOrWhiteSpace(input.Code) ? pending?.Code : input.Code.Trim();
        if (string.IsNullOrWhiteSpace(code))
        {
            return ProductCommandResult.Refusal(
                "discord.join-none",
                pending?.Error is { Length: > 0 } error
                    ? error
                    : "Discord has not delivered a join invite. Click Join in a friend's "
                        + "Discord activity, or pass the RLPARTY1 code explicitly.");
        }
        if (!code.StartsWith("RLPARTY1:", StringComparison.Ordinal))
        {
            return ProductCommandResult.Refusal(
                "discord.join-invalid",
                "A Discord join secret must be an RLPARTY1 invite. Refusing to start netplay "
                + "with anything else.");
        }
        if (!input.Yes)
        {
            return ProductCommandResult.Failed(new ProductError(
                "discord.join-consent",
                "Joining starts the netplay sidecar and connects to the host. Re-run with --yes "
                + "after checking the invite.",
                "rl discord join --yes"));
        }
        if (_parties is null)
        {
            return ProductCommandResult.Refusal(
                "discord.join-unavailable",
                "No party provider is installed; install the netplay module.");
        }

        var result = await _parties.JoinAsync(
            code, true, null, true, context, ct).ConfigureAwait(false);
        if (result.Succeeded && _pendingJoins is not null)
            await _pendingJoins.ClearAsync(ct).ConfigureAwait(false);
        return result;
    }

    internal async Task<ProductCommandResult> ListGameModesAsync(CancellationToken ct)
    {
        var settings = await _settings.ReadAsync(ct).ConfigureAwait(false);
        var modes = await _gameModes.ReadAsync(ct).ConfigureAwait(false);
        var fields = new List<ResultField>
        {
            new("Default game mode", settings.DefaultGameMode),
        };
        if (modes.Count == 0)
        {
            fields.Add(new ResultField("Overrides", "none"));
        }
        else
        {
            foreach (var (gameId, mode) in modes
                .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
            {
                fields.Add(new ResultField(gameId, mode));
            }
        }

        return new ProductCommandResult(
            true,
            fields,
            new DiscordGamesView(
                settings.DefaultGameMode,
                new Dictionary<string, string>(modes, StringComparer.Ordinal),
                null));
    }

    private static string ResolveMode(
        string gameId,
        string defaultMode,
        IReadOnlyDictionary<string, string> overrides) =>
        overrides.TryGetValue(gameId, out var mode) ? mode : defaultMode;

    private static bool ShouldPublish(PlaySession session, string mode) => mode switch
    {
        DiscordGameModes.Rook => true,
        DiscordGameModes.Native => false,
        _ => !session.NativeRichPresence,
    };

    /// <inheritdoc />
    public async Task<ProductCommandResult> ExecuteAsync(
        string operation, object input, IExecutionContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        return operation switch
        {
            "discord.status" => await StatusResultAsync(ct).ConfigureAwait(false),
            "discord.enable" => await EnableAsync(((DiscordEnableInput)input).ClientId, ct)
                .ConfigureAwait(false),
            "discord.disable" => await DisableAsync(ct).ConfigureAwait(false),
            "discord.game" => await SetGameModeAsync(
                ((DiscordGameInput)input).GameId,
                ((DiscordGameInput)input).Mode,
                ((DiscordGameInput)input).Clear,
                ct).ConfigureAwait(false),
            "discord.games" => await ListGameModesAsync(ct).ConfigureAwait(false),
            "discord.join" => await JoinAsync(
                ((DiscordJoinInput)input), context, ct).ConfigureAwait(false),
            _ => ProductCommandResult.Refusal(
                "discord.unknown-operation", $"Unknown Discord operation '{operation}'."),
        };
    }

    private async Task<ProductCommandResult> StatusResultAsync(CancellationToken ct)
    {
        var status = await StatusAsync(ct).ConfigureAwait(false);
        var fields = new List<ResultField>
        {
            new("Enabled", status.Settings.Enabled ? "yes" : "no"),
            new("Client id", status.Settings.ClientId ?? "not configured"),
            new("Daemon", status.DaemonRunning ? "running" : "not running"),
            new("Connected", status.Connected ? "yes" : "no"),
            new("Activity", status.Activity ?? "none"),
            new("Default game mode", status.Settings.DefaultGameMode),
            new("Join enabled", status.JoinEnabled ? "yes" : "no"),
            new("Updated", status.Updated),
        };
        if (status.PendingJoin is { Length: > 0 } pending)
            fields.Add(new ResultField("Pending join", pending));
        if (status.PendingJoinError is { Length: > 0 } pendingError)
            fields.Add(new ResultField("Pending join error", pendingError));
        if (status.GameId is { Length: > 0 })
            fields.Add(new ResultField("Game", status.GameId));
        if (status.GameMode is { Length: > 0 })
            fields.Add(new ResultField("Game mode", status.GameMode));
        if (!string.IsNullOrWhiteSpace(status.State?.Endpoint))
            fields.Add(new ResultField("Endpoint", status.State.Endpoint));
        if (!string.IsNullOrWhiteSpace(status.Error))
            fields.Add(new ResultField("Error", status.Error));
        var next = NextCommand(status);
        if (next is not null)
            fields.Add(new ResultField("Next", next));
        return new ProductCommandResult(
            true,
            fields,
            new DiscordStatusView(
                status.Settings.Enabled,
                status.Settings.ClientId,
                status.DaemonRunning,
                status.Connected,
                status.Activity,
                status.Settings.DefaultGameMode,
                status.JoinEnabled,
                status.Updated,
                status.PendingJoin,
                status.PendingJoinError,
                status.GameId,
                status.GameMode,
                status.State?.Endpoint,
                status.Error,
                NextStep(status)));
    }

    private static string? NextCommand(DiscordStatus status)
    {
        if (status.Settings.ClientId is null)
            return "rl discord enable";
        if (!status.Settings.Enabled)
            return "rl discord enable";
        if (!status.DaemonRunning)
            return "rl daemon start";
        if (!status.Connected)
            return "rl discord status";
        return null;
    }

    private static NextAction? NextStep(DiscordStatus status)
    {
        if (status.Settings.ClientId is null || !status.Settings.Enabled)
            return new NextAction("re.product/discord.enable");
        if (!status.DaemonRunning)
            return new NextAction("re.daemon/daemon.start");
        if (!status.Connected)
            return new NextAction("re.product/discord.status");
        return null;
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await TickAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                _log?.LogWarning(exception, "Discord presence update failed.");
            }

            try
            {
                await Task.Delay(Interval, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private void OnJoinRequested(DiscordJoinRequest request)
    {
        if (_pendingJoins is null)
            return;
        _ = PersistJoinRequestAsync(request);
    }

    private async Task PersistJoinRequestAsync(DiscordJoinRequest request)
    {
        var code = request.Secret?.Trim();
        var error = request.Request
            ? "Discord delivered a join request without a secret; ask the host for the RLPARTY1 "
                + "code and run 'rl discord join <code> --yes'."
            : string.IsNullOrWhiteSpace(code)
                ? "Discord delivered an empty join secret."
                : code.StartsWith("RLPARTY1:", StringComparison.Ordinal)
                    ? null
                    : "Discord delivered a secret that is not an RLPARTY1 invite.";
        try
        {
            await _pendingJoins!.WriteAsync(
                new DiscordPendingJoinRecord(
                    code, _lastGameId, _time.GetUtcNow(), error),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _log?.LogWarning(exception, "Discord join request could not be stored.");
        }
    }

    private async Task DisconnectAsync(bool clear, CancellationToken ct)
    {
        var ipc = _ipc;
        if (ipc is not null)
            ipc.JoinRequested -= OnJoinRequested;
        _ipc = null;
        _connectedClientId = null;
        _lastActivity = null;
        if (ipc is null)
            return;
        if (clear)
        {
            try
            {
                if (ipc.IsConnected)
                    await ipc.SetActivityAsync(null, ct).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException
                || !ct.IsCancellationRequested)
            {
                // Disposal below is still required; the next tick can reconnect.
            }
        }
        await SafeDisposeAsync(ipc).ConfigureAwait(false);
    }

    private async Task WriteStateAsync(DiscordStateRecord state, CancellationToken ct)
    {
        try
        {
            // An enabled service needs a fresh observation for status clients. An idle,
            // disabled service only needs to record the transition into that state.
            if (!state.Enabled && await _states.ReadAsync(ct).ConfigureAwait(false) is { } previous &&
                (previous with { UpdatedAt = state.UpdatedAt }) == state)
                return;
            await _states.WriteAsync(state, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _log?.LogWarning(exception, "Discord presence state could not be stored.");
        }
    }

    private static async Task SafeDisposeAsync(IDiscordIpc ipc)
    {
        try
        {
            await ipc.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
            // A broken pipe has no further cleanup contract.
        }
    }

    private static string Bound(string value) =>
        value.Length <= 512 ? value : value[..512] + "…";
}
