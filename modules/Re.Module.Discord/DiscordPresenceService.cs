using System.Globalization;
using Re.Abi;
using Re.Platform;
using Microsoft.Extensions.Logging;
using Re.Module.Sdk;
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
    string? GameMode);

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

    private ILogger? _log;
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
        Func<IDiscordIpc>? ipcFactory = null)
    {
        _settings = settings;
        _gameModes = gameModes;
        _states = states;
        _stats = stats;
        _options = options;
        _time = time;
        _ipcFactory = ipcFactory
            ?? (() => new DiscordIpcClient(() => new DiscordPipeTransport(environment)));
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
        var activity = current is null || publish
            ? DiscordActivityFactory.Create(current, Environment.ProcessId)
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
        var activity = state?.Details is { Length: > 0 } details
            ? string.IsNullOrWhiteSpace(state.State) ? details : details + " - " + state.State
            : null;
        var updated = state is null
            ? "never"
            : state.UpdatedAt.ToLocalTime().ToString(
                "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        return new DiscordStatus(
            settings, state, daemonRunning, connected, activity, updated, state?.Error,
            state?.GameId, state?.GameMode);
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

        await _settings.WriteAsync(true, normalized, ct).ConfigureAwait(false);
        return new ProductCommandResult(
            true,
            [
                new ResultField("Enabled", "yes"),
                new ResultField("Client id", normalized),
                new ResultField("Next", "rl discord status"),
            ]);
    }

    internal async Task<ProductCommandResult> DisableAsync(CancellationToken ct)
    {
        var current = await _settings.ReadAsync(ct).ConfigureAwait(false);
        await _settings.WriteAsync(false, current.ClientId, ct).ConfigureAwait(false);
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
            ]);
    }

    internal async Task<ProductCommandResult> SetGameModeAsync(
        string gameId, string? mode, bool clear, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(gameId))
        {
            return ProductCommandResult.Refusal(
                "discord.game-id-required",
                "Pass the stable game id, for example eco:example.");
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
                ]);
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
            ]);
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

        return new ProductCommandResult(true, fields);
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
            new("Updated", status.Updated),
        };
        if (status.GameId is { Length: > 0 })
            fields.Add(new ResultField("Game", status.GameId));
        if (status.GameMode is { Length: > 0 })
            fields.Add(new ResultField("Game mode", status.GameMode));
        if (!string.IsNullOrWhiteSpace(status.State?.Endpoint))
            fields.Add(new ResultField("Endpoint", status.State.Endpoint));
        if (!string.IsNullOrWhiteSpace(status.Error))
            fields.Add(new ResultField("Error", status.Error));
        var next = NextAction(status);
        if (next is not null)
            fields.Add(new ResultField("Next", next));
        return new ProductCommandResult(true, fields);
    }

    private static string? NextAction(DiscordStatus status)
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

    private async Task DisconnectAsync(bool clear, CancellationToken ct)
    {
        var ipc = _ipc;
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
