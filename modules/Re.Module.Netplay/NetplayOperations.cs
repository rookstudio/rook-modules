using System.Text.Json;
using Re.Abi;
using Re.Module.Sdk;
using Re.Platform;
using Re.Vocab.Core;

namespace Re.Module.Netplay;

/// <summary>Maps the `party` command inputs to one sidecar session. It owns ticket validation,
/// consent, lifetime bounds, daemon submission and the result shape; the sidecar owns the tunnel.
/// A daemon-hosted child is an ordinary `rl party ... --background` command. Its sidecar is a
/// durable process session: the record names the session id and pid, so status and leave work
/// after the daemon operation (and the command child) is gone.</summary>
internal sealed class NetplayOperations(
    IRookNetProcess process,
    NetplayGameRegistry games,
    INetplayConsole console,
    PartySessionStore? sessions = null,
    INetplayDaemon? daemon = null,
    bool daemonHosted = false,
    IProcessSessions? processes = null,
    IPlatformEnvironment? environment = null,
    INetplayControlClient? control = null,
    INetplayRelayHttpTransport? relayTransport = null,
    TimeSpan? backgroundReadyTimeout = null) : IPartyOperations
{
    private const int MinimumTtlSeconds = 60;
    private const int MaximumTtlSeconds = 24 * 60 * 60;
    private static readonly TimeSpan NetplayDiscoveryTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan BackgroundReadyTimeout = TimeSpan.FromSeconds(25);
    private readonly TimeSpan _backgroundReadyTimeout =
        backgroundReadyTimeout ?? BackgroundReadyTimeout;

    /// <inheritdoc />
    public async Task<ProductCommandResult> ExecuteAsync(
        string operation, object input, IExecutionContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        return operation switch
        {
            "party.host" => await ExecuteHostAsync((PartyHostInput)input, ct).ConfigureAwait(false),
            "party.join" => await ExecuteJoinAsync(
                (PartyJoinInput)input, context, ct).ConfigureAwait(false),
            "party.status" => await StatusAsync(ct).ConfigureAwait(false),
            "party.leave" => await LeaveAsync((PartyLeaveInput)input, ct).ConfigureAwait(false),
            "party.approve" => await ControlPeerAsync(
                "approve", "Approved", (PartyPeerInput)input, ct).ConfigureAwait(false),
            "party.deny" => await ControlPeerAsync(
                "deny", "Denied", (PartyPeerInput)input, ct).ConfigureAwait(false),
            "party.kick" => await ControlPeerAsync(
                "kick", "Kicked", (PartyPeerInput)input, ct).ConfigureAwait(false),
            _ => ProductCommandResult.Refusal(
                "netplay.unknown-operation", $"Unknown netplay operation '{operation}'."),
        };
    }

    private async Task<ProductCommandResult> ExecuteHostAsync(
        PartyHostInput input, CancellationToken ct)
    {
        if (input.Background && !daemonHosted)
            return await SubmitHostAsync(input, ct).ConfigureAwait(false);
        if (input.Background)
            return await RunHostedAsync(input, ct).ConfigureAwait(false);
        return await HostAsync(input, ct).ConfigureAwait(false);
    }

    private async Task<ProductCommandResult> ExecuteJoinAsync(
        PartyJoinInput input, IExecutionContext context, CancellationToken ct)
    {
        if (input.Background && !daemonHosted)
            return await SubmitJoinAsync(input, ct).ConfigureAwait(false);
        if (input.Background)
            return await RunHostedAsync(input, context, ct).ConfigureAwait(false);
        return await JoinAsync(input, context, ct).ConfigureAwait(false);
    }

    private async Task<ProductCommandResult> RunHostedAsync(
        PartyHostInput input, CancellationToken ct)
    {
        var sessionId = input.SessionId ?? PartyCodec.NewSessionId();
        return await WriteHostedErrorsAsync(
            sessionId,
            "host",
            input.Game,
            () => HostAsync(input with { SessionId = sessionId }, ct)).ConfigureAwait(false);
    }

    private async Task<ProductCommandResult> RunHostedAsync(
        PartyJoinInput input, IExecutionContext context, CancellationToken ct)
    {
        var sessionId = input.SessionId ?? PartyCodec.NewSessionId();
        return await WriteHostedErrorsAsync(
            sessionId,
            "join",
            "invite",
            () => JoinAsync(input with { SessionId = sessionId }, context, ct)).ConfigureAwait(false);
    }

    private async Task<ProductCommandResult> WriteHostedErrorsAsync(
        string sessionId,
        string role,
        string gameId,
        Func<Task<ProductCommandResult>> work)
    {
        try
        {
            var result = await work().ConfigureAwait(false);
            if (!result.Succeeded)
                WriteError(sessionId, role, gameId, result.Error?.Message ?? result.Error?.Code);
            return result;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            WriteError(sessionId, role, gameId, exception.Message);
            throw;
        }
    }

    private void WriteError(string sessionId, string role, string gameId, string? error)
    {
        if (sessions is null || !sessions.IsValidId(sessionId))
            return;
        sessions.Write(new PartySessionRecord(
            sessionId,
            role,
            "party:" + sessionId,
            gameId,
            Code: null,
            Address: null,
            Port: 0,
            UdpPort: null,
            StartedAt: DateTimeOffset.UtcNow,
            ExpiresAt: DateTimeOffset.UtcNow,
            Status: "failed",
            Error: Bound(error ?? "The netplay session failed before it became ready.")));
    }

    private async Task<ProductCommandResult> SubmitHostAsync(
        PartyHostInput input, CancellationToken ct)
    {
        if (daemon is not { IsConfigured: true } || sessions is null)
            return ProductCommandResult.Failure(
                "Background netplay requires the launcher daemon and a writable session store.");
        if (!input.Yes)
            return ProductCommandResult.Failed(new ProductError(
                "netplay.consent-required",
                "Hosting opens a network listener and starts the rook-net sidecar. Re-run with --yes.",
                "rl party host --background --yes"));

        var sessionId = input.SessionId ?? PartyCodec.NewSessionId();
        if (!sessions.IsValidId(sessionId))
            return ProductCommandResult.Refusal(
                "netplay.invalid-session", "The session id is not safe.");

        var argv = new List<string>
        {
            "party", "host",
            "--game", input.Game,
            "--ttl", input.TtlSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--background",
            "--session-id", sessionId,
            "--yes",
        };
        if (input.Port > 0)
            argv.Insert(2, input.Port.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (input.UdpPort > 0)
        {
            argv.Add("--udp-port");
            argv.Add(input.UdpPort.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        if (input.Udp)
            argv.Add("--udp");
        if (input.Relay is { Length: > 0 } hostRelay)
        {
            argv.Add("--relay");
            argv.Add(hostRelay);
        }
        if (input.Admission)
            argv.Add("--admission");

        return await SubmitAndWaitAsync(
            sessionId,
            "host",
            input.Game,
            argv,
            input.TtlSeconds,
            ct).ConfigureAwait(false);
    }

    private async Task<ProductCommandResult> SubmitJoinAsync(
        PartyJoinInput input, CancellationToken ct)
    {
        if (daemon is not { IsConfigured: true } || sessions is null)
            return ProductCommandResult.Failure(
                "Background netplay requires the launcher daemon and a writable session store.");
        if (!input.Yes)
            return ProductCommandResult.Failed(new ProductError(
                "netplay.consent-required",
                "Joining starts the rook-net sidecar and connects to the host. Re-run with --yes.",
                "rl party join <code> --background --yes"));

        var sessionId = input.SessionId ?? PartyCodec.NewSessionId();
        if (!sessions.IsValidId(sessionId))
            return ProductCommandResult.Refusal(
                "netplay.invalid-session", "The session id is not safe.");

        var argv = new List<string>
        {
            "party", "join", input.Code,
            "--local-port", input.LocalPort.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--udp-local-port", input.UdpLocalPort.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--ttl", input.TtlSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--background",
            "--session-id", sessionId,
            "--yes",
        };
        if (input.Instance is { Length: > 0 } instance)
        {
            argv.Add("--instance");
            argv.Add(instance);
        }
        if (input.Launch)
            argv.Add("--launch");
        if (input.Relay is { Length: > 0 } joinRelay)
        {
            argv.Add("--relay");
            argv.Add(joinRelay);
        }
        if (input.NoReconnect)
            argv.Add("--no-reconnect");

        return await SubmitAndWaitAsync(
            sessionId,
            "join",
            "invite",
            argv,
            input.TtlSeconds,
            ct).ConfigureAwait(false);
    }

    private async Task<ProductCommandResult> SubmitAndWaitAsync(
        string sessionId,
        string role,
        string gameId,
        IReadOnlyList<string> argv,
        int ttlSeconds,
        CancellationToken ct)
    {
        var operationId = "party:" + sessionId;
        if (sessions!.Read(sessionId) is { } existing)
        {
            if (IsLiveRecord(existing))
            {
                return ProductCommandResult.Failed(new ProductError(
                    "netplay.session-exists",
                    $"A netplay session with id '{sessionId}' is already running.",
                    $"rl party leave {sessionId}"));
            }
            // A reused session id left by an exited sidecar or a crashed daemon must not be
            // mistaken for the new session's ready record.
            sessions.Remove(sessionId);
        }
        try
        {
            await daemon!
                .SubmitCommandAsync(
                    argv,
                    operationId,
                    TimeSpan.FromSeconds(
                        Math.Clamp(ttlSeconds + 120, 180, MaximumTtlSeconds + 120)),
                    ct)
                .ConfigureAwait(false);
            var record = await WaitForRecordAsync(sessionId, ct).ConfigureAwait(false);
            if (record.Status == "failed")
            {
                sessions.Remove(sessionId);
                return ProductCommandResult.Failed(new ProductError(
                    "netplay.background-failed",
                    record.Error ?? "The daemon did not start the netplay session.",
                    $"rl attach {operationId}"));
            }
            var fields = new List<ResultField>
            {
                new("Session", sessionId),
                new("Operation", operationId),
                new("Role", role),
                new("Game", record.GameId),
                new("Status", "running"),
                new("Expires", record.ExpiresAt.ToString("O")),
            };
            if (record.Code is { Length: > 0 } code)
                fields.Add(new ResultField("Code", code));
            if (record.Address is { Length: > 0 } address)
                fields.Add(new ResultField("Address", address));
            if (record.Port > 0)
                fields.Add(new ResultField("Port", record.Port.ToString()));
            if (record.UdpPort is { } udp)
                fields.Add(new ResultField("UdpPort", udp.ToString()));
            var expires = record.ExpiresAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
            object payload = string.Equals(role, "join", StringComparison.Ordinal)
                ? new NetplayJoinView(
                    sessionId,
                    role,
                    record.GameId,
                    operationId,
                    record.Address ?? string.Empty,
                    record.Port,
                    record.UdpPort,
                    "iroh",
                    expires,
                    "running")
                : new NetplayHostView(
                    sessionId,
                    role,
                    record.GameId,
                    operationId,
                    record.Code,
                    record.Address,
                    record.Port,
                    record.UdpPort,
                    "iroh",
                    expires,
                    "running");
            return new ProductCommandResult(true, fields, payload);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            if (exception is TimeoutException)
            {
                try
                {
                    await daemon!.CancelAsync(operationId, CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // Best effort: the timeout failure is the actionable result.
                }
            }
            sessions.Remove(sessionId);
            return ProductCommandResult.Failed(new ProductError(
                "netplay.background-submit-failed",
                exception.Message + $" (operation {operationId})",
                $"rl daemon status"));
        }
    }

    private bool IsLiveRecord(PartySessionRecord record)
    {
        if (!string.Equals(record.Status, "running", StringComparison.Ordinal))
            return false;
        if (string.IsNullOrWhiteSpace(record.ProcessSessionId))
            return false;
        if (processes is null)
            return true;
        return processes.Find(record.ProcessSessionId) is { HasExited: false };
    }

    private async Task<PartySessionRecord> WaitForRecordAsync(
        string sessionId, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow + _backgroundReadyTimeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (sessions!.Read(sessionId) is { } record)
                return record;
            await Task.Delay(50, ct).ConfigureAwait(false);
        }
        throw new TimeoutException(
            $"The daemon did not report a ready netplay session within "
            + $"{_backgroundReadyTimeout.TotalSeconds:0} seconds.");
    }

    private Task<NetplayRelayResolution> ResolveRelaysAsync(
        string? explicitRelay,
        IReadOnlyList<string>? hints,
        CancellationToken ct) =>
        NetplayRelayResolver.ResolveAsync(
            explicitRelay,
            environment?.GetEnvironmentVariable(NetplayRelays.EnvironmentVariable),
            environment?.GetEnvironmentVariable(NetplayRelayDirectory.EnvironmentVariable),
            environment?.GetEnvironmentVariable(NetplayRelayDirectory.KeyEnvironmentVariable),
            string.Equals(
                environment?.GetEnvironmentVariable(
                    NetplayRelayDirectory.AllowUnsignedEnvironmentVariable),
                "1",
                StringComparison.Ordinal),
            hints,
            DateTimeOffset.UtcNow,
            ct,
            environment?.GetEnvironmentVariable(NetplayRelayFetcher.EnvironmentVariable),
            environment?.GetEnvironmentVariable(NetplayRelayFetcher.CacheEnvironmentVariable),
            relayTransport,
            environment,
            environment?.GetEnvironmentVariable(NetplayRelayRevocations.EnvironmentVariable),
            environment?.GetEnvironmentVariable(NetplayRelayRevocations.KeyEnvironmentVariable),
            environment?.GetEnvironmentVariable(NetplayRelayRevocations.UrlEnvironmentVariable),
            environment?.GetEnvironmentVariable(NetplayRelayRevocations.CacheEnvironmentVariable));

    private async Task<ProductCommandResult> HostAsync(
        PartyHostInput input, CancellationToken ct)
    {
        if (input.Port is < 0 or > 65535)
            return ProductCommandResult.Refusal(
                "netplay.invalid-port", "The game port must be between 1 and 65535, or 0 to discover it.");
        if (input.UdpPort is < 0 or > 65535)
            return ProductCommandResult.Refusal(
                "netplay.invalid-udp-port", "The UDP port must be between 1 and 65535, or 0 for none.");
        if (string.IsNullOrWhiteSpace(input.Game) || input.Game.Length > 64)
            return ProductCommandResult.Refusal(
                "netplay.invalid-game", "The game id must be a non-empty token of at most 64 characters.");
        if (!input.Yes)
            return ProductCommandResult.Failed(new ProductError(
                "netplay.consent-required",
                "Hosting opens a network listener and starts the rook-net sidecar. Re-run with --yes.",
                $"rl party host {input.Port} --game {input.Game} --yes"));

        var relayResolution = await ResolveRelaysAsync(input.Relay, null, ct).ConfigureAwait(false);
        if (relayResolution.ErrorCode is { } relayErrorCode)
            return ProductCommandResult.Refusal(relayErrorCode, relayResolution.Error!);
        var relays = relayResolution.Relays;

        var port = input.Port;
        var udpPort = input.UdpPort;
        if (input.Udp && udpPort == 0 && port > 0)
            udpPort = port;
        if (port == 0 && udpPort == 0)
        {
            if (games.Find(input.Game) is not { } game)
            {
                return ProductCommandResult.Failed(new ProductError(
                    "netplay.no-game-adapter",
                    $"No netplay adapter is installed for game '{input.Game}'.",
                    "Pass the game's TCP or UDP port explicitly, or install the game module that "
                    + "owns the adapter."));
            }

            console.WriteLine($"Waiting for {input.Game} to open a LAN world...");
            NetplayHostEndpoint? endpoint;
            using (var discovery = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                discovery.CancelAfter(NetplayDiscoveryTimeout);
                try
                {
                    endpoint = await game.DiscoverHostAsync(discovery.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    endpoint = null;
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    return ProductCommandResult.Failure(exception.Message);
                }
            }
            if (endpoint is null)
            {
                return ProductCommandResult.Failed(new ProductError(
                    "netplay.no-host-world",
                    $"{input.Game} did not publish a joinable local world within "
                    + $"{NetplayDiscoveryTimeout.TotalSeconds:0} seconds.",
                    "Open the world to LAN in the game, then retry; or pass the port shown in "
                    + "the game chat explicitly."));
            }
            if (endpoint.Port is < 1 or > 65535)
            {
                return ProductCommandResult.Failed(new ProductError(
                    "netplay.invalid-host-port",
                    $"The '{input.Game}' adapter reported an invalid game port ({endpoint.Port}).",
                    "Pass the port shown in the game chat explicitly."));
            }
            port = endpoint.Port;
            udpPort = input.Udp ? endpoint.Port : udpPort;
        }
        if (port == 0 && udpPort == 0)
            return ProductCommandResult.Refusal(
                "netplay.no-port", "Pass a TCP port, a UDP port, or both.");
        if (input.Udp && udpPort == 0)
            udpPort = port;

        var lifetime = Lifetime(input.TtlSeconds);
        var token = PartyCodec.NewToken();
        var controlToken = PartyCodec.NewToken();
        var sessionId = input.SessionId ?? PartyCodec.NewSessionId();
        if (sessions is not null && !sessions.IsValidId(sessionId))
            return ProductCommandResult.Refusal(
                "netplay.invalid-session", "The session id is not safe.");
        var expires = DateTimeOffset.UtcNow + lifetime;

        IProcessSession session;
        SidecarReady ready;
        try
        {
            (session, ready) = await process
                .HostAsync(
                    port > 0 ? port : null,
                    udpPort > 0 ? udpPort : null,
                    token,
                    relays,
                    controlToken,
                    input.Admission,
                    lifetime,
                    watchParent: !daemonHosted,
                    ct)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return ProductCommandResult.Failure(exception.Message);
        }

        var protocol = port > 0 && udpPort > 0
            ? "tcp+udp"
            : udpPort > 0 ? "udp" : "tcp";
        var effectiveRelays = ready.Relays is { Count: > 0 } reported
            ? reported
            : relays.Count > 0 ? relays : null;
        // The invite codec bounds relay hints at MaxRelays; the sidecar still receives the full
        // measured list. Measured order puts the best candidates first.
        if (effectiveRelays is { Count: > NetplayRelays.MaxRelays })
            effectiveRelays = effectiveRelays.Take(NetplayRelays.MaxRelays).ToArray();
        var invite = new PartyInvite(
            Version: udpPort > 0 ? 2 : 1,
            SessionId: sessionId,
            GameId: input.Game,
            Port: port > 0 ? port : udpPort,
            EndpointTicket: ready.EndpointTicket!,
            Token: token,
            ExpiresAt: expires,
            Transport: "iroh",
            UdpPort: udpPort > 0 ? udpPort : null,
            Protocol: protocol,
            Relays: effectiveRelays);
        var code = PartyCodec.Encode(invite);
        console.WriteLine($"Invite: {code}");
        console.WriteLine(
            $"Transport: iroh; game {input.Game}; "
            + $"tcp {port.ToString(System.Globalization.CultureInfo.InvariantCulture)}; "
            + $"udp {udpPort.ToString(System.Globalization.CultureInfo.InvariantCulture)}; "
            + $"expires {expires:u}");
        console.WriteLine("Press Ctrl+C to stop hosting.");
        if (sessions is not null)
        {
            sessions.Write(new PartySessionRecord(
                sessionId,
                "host",
                "party:" + sessionId,
                input.Game,
                code,
                null,
                port > 0 ? port : udpPort,
                udpPort > 0 ? udpPort : null,
                DateTimeOffset.UtcNow,
                expires,
                "running",
                null,
                session.Id,
                session.ProcessId,
                input.Admission,
                ready.ControlPort,
                controlToken));
        }

        await using var sessionLease = daemonHosted ? null : session;
        try
        {
            var expiresText = expires.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
            return await FinishAsync(
                session, ct, daemonHosted,
                [
                    new ResultField("Session", sessionId),
                    new ResultField("Game", input.Game),
                    new ResultField("Port", invite.Port.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                    new ResultField("UdpPort", udpPort.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                    new ResultField("Transport", "iroh"),
                    new ResultField("Expires", expiresText),
                    new ResultField("Code", code),
                ],
                status => new NetplayHostView(
                    sessionId,
                    "host",
                    input.Game,
                    "party:" + sessionId,
                    code,
                    null,
                    invite.Port,
                    udpPort > 0 ? udpPort : null,
                    "iroh",
                    expiresText,
                    status)).ConfigureAwait(false);
        }
        finally
        {
            if (!daemonHosted && sessions is not null)
                sessions.Remove(sessionId);
        }
    }

    private async Task<ProductCommandResult> JoinAsync(
        PartyJoinInput input,
        IExecutionContext context,
        CancellationToken ct)
    {
        if (input.LocalPort is < 0 or > 65535)
            return ProductCommandResult.Refusal(
                "netplay.invalid-local-port", "The local port must be between 0 and 65535.");
        if (input.UdpLocalPort is < 0 or > 65535)
            return ProductCommandResult.Refusal(
                "netplay.invalid-udp-local-port", "The local UDP port must be between 0 and 65535.");
        if (input.Instance is not null && !input.Launch)
            return ProductCommandResult.Refusal(
                "netplay.instance-without-launch",
                "--instance only selects a client to launch; add --launch or omit --instance.");
        if (!input.Yes)
            return ProductCommandResult.Failed(new ProductError(
                "netplay.consent-required",
                "Joining starts the rook-net sidecar and connects to the host. Re-run with --yes.",
                "rl party join <code> --yes"));
        if (!PartyCodec.TryDecode(input.Code, DateTimeOffset.UtcNow, out var invite, out var error))
            return ProductCommandResult.Refusal("netplay.invalid-invite", error);
        var sessionId = input.SessionId ?? PartyCodec.NewSessionId();
        if (sessions is not null && !sessions.IsValidId(sessionId))
            return ProductCommandResult.Refusal(
                "netplay.invalid-session", "The session id is not safe.");

        var relayResolution = await ResolveRelaysAsync(input.Relay, invite.Relays, ct)
            .ConfigureAwait(false);
        if (relayResolution.ErrorCode is { } relayErrorCode)
            return ProductCommandResult.Refusal(relayErrorCode, relayResolution.Error!);
        var relays = relayResolution.Relays;

        var udp = invite.UdpPort is not null;
        var game = input.Launch ? games.Find(invite.GameId) : null;
        if (input.Launch && game is null)
        {
            return ProductCommandResult.Failed(new ProductError(
                "netplay.no-game-adapter",
                $"No netplay adapter is installed for game '{invite.GameId}'.",
                "Join without --launch and enter the printed address in the game."));
        }

        var remaining = invite.ExpiresAt - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero)
            return ProductCommandResult.Refusal("netplay.invite-expired", "The invite has expired.");
        var lifetime = remaining < Lifetime(input.TtlSeconds)
            ? remaining
            : Lifetime(input.TtlSeconds);

        IProcessSession session;
        SidecarReady ready;
        try
        {
            (session, ready) = await process
                .JoinAsync(
                    invite.EndpointTicket,
                    invite.Token,
                    relays,
                    !input.NoReconnect,
                    (ushort)input.LocalPort,
                    udp ? input.UdpLocalPort : null,
                    lifetime,
                    watchParent: !daemonHosted,
                    ct)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return ProductCommandResult.Failure(exception.Message);
        }

        await using var sessionLease = daemonHosted ? null : session;
        var tcpPort = ready.LocalPort;
        var udpPort = ready.UdpLocalPort;
        var needsTcp = invite.Protocol != "udp";
        var needsUdp = udp;
        if ((needsTcp && tcpPort is not (>= 1 and <= 65535))
            || (needsUdp && udpPort is not (>= 1 and <= 65535)))
        {
            const string portError = "rook-net reported an invalid local proxy port.";
            // Even a daemon-hosted child owns this sidecar; refusing the session must not leak it.
            await StopQuietlyAsync(session).ConfigureAwait(false);
            if (daemonHosted)
                WriteError(sessionId, "join", invite.GameId, portError);
            return ProductCommandResult.Failed(new ProductError(
                "netplay.invalid-local-port",
                $"rook-net reported an invalid local proxy port ({tcpPort?.ToString() ?? "none"}/"
                + $"{udpPort?.ToString() ?? "none"}).",
                "Retry with --local-port 0 to let the sidecar choose another port."));
        }
        var localPort = invite.Protocol == "udp" ? udpPort!.Value : tcpPort!.Value;
        var address = $"127.0.0.1:{localPort}";
        console.WriteLine($"Local server: {address}");
        if (udpPort is { } localUdp)
            console.WriteLine($"Local UDP server: 127.0.0.1:{localUdp}");
        console.WriteLine(
            $"Game: {invite.GameId}; transport: iroh; expires {invite.ExpiresAt:u}");
        if (input.Launch)
        {
            console.WriteLine($"Launching {invite.GameId}...");
            NetplayJoinResult launched;
            try
            {
                launched = await game!.LaunchJoinAsync(
                    input.Instance,
                    "127.0.0.1",
                    localPort,
                    context,
                    ct).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                await StopQuietlyAsync(session).ConfigureAwait(false);
                if (daemonHosted)
                    WriteError(sessionId, "join", invite.GameId, exception.Message);
                return ProductCommandResult.Failure(exception.Message);
            }
            if (!launched.Started)
            {
                await StopQuietlyAsync(session).ConfigureAwait(false);
                var launchError = launched.Error ?? "The game adapter did not start the client.";
                if (daemonHosted)
                    WriteError(sessionId, "join", invite.GameId, launchError);
                return ProductCommandResult.Failed(new ProductError(
                    "netplay.launch-failed",
                    launchError,
                    launched.Next));
            }
        }
        else
        {
            console.WriteLine("Enter this address in the game. Press Ctrl+C to stop.");
        }

        if (sessions is not null)
        {
            sessions.Write(new PartySessionRecord(
                sessionId,
                "join",
                "party:" + sessionId,
                invite.GameId,
                null,
                address,
                localPort,
                udpPort,
                DateTimeOffset.UtcNow,
                invite.ExpiresAt,
                "running",
                null,
                session.Id,
                session.ProcessId));
        }
        try
        {
            var expiresText = invite.ExpiresAt.ToString(
                "O", System.Globalization.CultureInfo.InvariantCulture);
            return await FinishAsync(
                session, ct, daemonHosted,
                [
                    new ResultField("Session", sessionId),
                    new ResultField("Address", address),
                    new ResultField("LocalPort", localPort.ToString(
                        System.Globalization.CultureInfo.InvariantCulture)),
                    new ResultField("UdpLocalPort", udpPort?.ToString(
                        System.Globalization.CultureInfo.InvariantCulture) ?? "none"),
                    new ResultField("Game", invite.GameId),
                    new ResultField("Transport", "iroh"),
                    new ResultField("Expires", expiresText),
                ],
                status => new NetplayJoinView(
                    sessionId,
                    "join",
                    invite.GameId,
                    "party:" + sessionId,
                    address,
                    localPort,
                    udpPort,
                    "iroh",
                    expiresText,
                    status)).ConfigureAwait(false);
        }
        finally
        {
            if (!daemonHosted && sessions is not null)
                sessions.Remove(sessionId);
        }
    }

    private static async Task StopQuietlyAsync(IProcessSession session)
    {
        try
        {
            await session.StopAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Preserve the failure that caused the cleanup.
        }
    }

    private string ResolveStatus(
        PartySessionRecord record,
        IReadOnlyDictionary<string, string> daemonStatuses)
    {
        if (record.Error is { Length: > 0 })
            return "failed";
        if (processes is not null && !string.IsNullOrWhiteSpace(record.ProcessSessionId))
        {
            // The durable sidecar wins over a missing daemon operation.
            var process = processes.Find(record.ProcessSessionId);
            return process is { HasExited: false } ? "running" : "not-running";
        }

        return daemonStatuses.TryGetValue(record.OperationId, out var status)
            ? status.ToLowerInvariant()
            : "not-running";
    }

    private async Task<ProductCommandResult> StatusAsync(CancellationToken ct)
    {
        if (sessions is null)
            return new ProductCommandResult(
                true,
                [new ResultField("Sessions", "none")],
                new NetplaySessionsView([]));
        var records = sessions.List();
        var statuses = daemon is { IsConfigured: true }
            ? await daemon.StatusesAsync(
                records.Select(record => record.OperationId).ToArray(), ct).ConfigureAwait(false)
            : new Dictionary<string, string>();
        var views = new List<NetplaySessionView>(records.Count);
        foreach (var record in records)
        {
            var telemetry = await ReadTelemetryAsync(record, ct).ConfigureAwait(false);
            var peers = await ReadPeersAsync(record, ct).ConfigureAwait(false);
            views.Add(new NetplaySessionView(
                record.SessionId,
                record.Role,
                record.GameId,
                record.OperationId,
                record.Code,
                record.Address,
                record.Port,
                record.UdpPort,
                record.ExpiresAt.ToString("O"),
                ResolveStatus(record, statuses),
                record.Error,
                telemetry?.RttMs,
                telemetry?.Path,
                telemetry?.Relay,
                telemetry?.SentBytes,
                telemetry?.ReceivedBytes,
                telemetry?.LostPackets,
                telemetry?.Connections,
                telemetry?.At,
                peers,
                telemetry?.State,
                telemetry?.Reconnects));
        }
        var fields = new List<ResultField>
        {
            new("Sessions", views.Count == 0 ? "none" : views.Count.ToString(
                System.Globalization.CultureInfo.InvariantCulture)),
        };
        foreach (var view in views)
        {
            var line = $"{view.Role} {view.GameId} {view.Status}"
                + (view.Code is { Length: > 0 } ? " (invite)" : string.Empty)
                + (view.Address is { Length: > 0 } ? $" {view.Address}" : string.Empty)
                + (view.Path is { Length: > 0 } ? $" {view.Path}" : string.Empty)
                + (view.Connections is > 1 ? $" {view.Connections} peers" : string.Empty)
                + (view.RttMs is { } rtt ? $" {rtt}ms" : string.Empty)
                + (view.SentBytes is { } sent && view.ReceivedBytes is { } received
                    ? $" {sent}/{received} B"
                    : string.Empty);
            fields.Add(new ResultField(view.SessionId, line));
        }
        return new ProductCommandResult(
            true, fields, new NetplaySessionsView(views.ToArray()));
    }

    /// <summary>Reads the durable sidecar log and keeps the last stats event. An unreadable log is
    /// an operational hint, never a reason for `party status` to fail.</summary>
    private async Task<NetplayTelemetry?> ReadTelemetryAsync(
        PartySessionRecord record, CancellationToken ct)
    {
        if (processes is null || string.IsNullOrWhiteSpace(record.ProcessSessionId))
            return null;
        try
        {
            var process = processes.Find(record.ProcessSessionId);
            if (process is null)
                return null;
            var output = await process.ReadOutputAsync(64 * 1024, ct).ConfigureAwait(false);
            return NetplayTelemetry.FindLast(output);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or ObjectDisposedException or InvalidOperationException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Queries the host's loopback control socket for its peers. A record without control
    /// fields, or an unreadable socket, is a hint-only `null`: `party status` still succeeds.</summary>
    private async Task<IReadOnlyList<NetplayPeerView>?> ReadPeersAsync(
        PartySessionRecord record, CancellationToken ct)
    {
        if (control is null
            || !string.Equals(record.Role, "host", StringComparison.Ordinal)
            || record.ControlPort is not (>= 1 and <= 65535)
            || string.IsNullOrEmpty(record.ControlToken))
        {
            return null;
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(1));
        try
        {
            var list = await control
                .ListAsync(record.ControlPort.Value, record.ControlToken, timeout.Token)
                .ConfigureAwait(false);
            return list?.Peers;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private async Task<ProductCommandResult> ControlPeerAsync(
        string command, string field, PartyPeerInput input, CancellationToken ct)
    {
        if (sessions is null)
            return ProductCommandResult.Failure("No netplay sessions are remembered.");
        var guest = input.Guest?.Trim();
        if (string.IsNullOrEmpty(guest))
            return ProductCommandResult.Refusal(
                "netplay.guest-required", "Name the guest endpoint id or a unique prefix.");
        var record = sessions.List().FirstOrDefault(candidate =>
            string.Equals(candidate.SessionId, input.Session, StringComparison.Ordinal)
            || string.Equals(candidate.OperationId, input.Session, StringComparison.Ordinal));
        if (record is null)
            return ProductCommandResult.Failure(
                $"No netplay session matches '{input.Session}'.");
        if (!string.Equals(record.Role, "host", StringComparison.Ordinal)
            || record.ControlPort is not (>= 1 and <= 65535)
            || string.IsNullOrEmpty(record.ControlToken))
        {
            return ProductCommandResult.Failure(
                "This session is not a host with an open control socket.");
        }
        if (control is null)
            return ProductCommandResult.Failure(
                "The netplay control client is not available.");
        NetplayControlResponse response;
        try
        {
            response = await control
                .CommandAsync(record.ControlPort.Value, record.ControlToken, command, guest, ct)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return ProductCommandResult.Failure(
                "The netplay control socket is unreachable: " + exception.Message);
        }
        if (!response.Ok)
            return ProductCommandResult.Failure(
                response.Error ?? "The host refused the control command.");
        return new ProductCommandResult(
            true,
            [
                new ResultField(field, guest),
                new ResultField("Guest", guest),
            ],
            new NetplayPeerActionView(command, field, record.SessionId, guest));
    }

    private async Task<ProductCommandResult> LeaveAsync(
        PartyLeaveInput input, CancellationToken ct)
    {
        if (sessions is null)
            return new ProductCommandResult(
                true,
                [new ResultField("Sessions", "none")],
                new NetplayLeaveView(0));
        var records = sessions.List();
        if (!input.All && string.IsNullOrWhiteSpace(input.Session))
            return ProductCommandResult.Refusal(
                "netplay.session-required",
                "Name a session id, or pass --all to stop every remembered session.");
        var selected = input.All
            ? records
            : records.Where(record => string.Equals(
                record.SessionId, input.Session, StringComparison.Ordinal)
                || string.Equals(record.OperationId, input.Session, StringComparison.Ordinal))
                .ToArray();
        if (selected.Count == 0)
            return ProductCommandResult.Failure(
                input.All
                    ? "No netplay sessions are remembered."
                    : $"No netplay session matches '{input.Session}'.");

        var stopped = 0;
        var cleared = 0;
        foreach (var record in selected)
        {
            var stoppedProcess = false;
            if (!string.IsNullOrWhiteSpace(record.ProcessSessionId) && processes is not null)
            {
                try
                {
                    var process = processes.Find(record.ProcessSessionId);
                    if (process is { HasExited: false })
                    {
                        await process.StopAsync(CancellationToken.None).ConfigureAwait(false);
                        stoppedProcess = true;
                    }
                }
                catch (Exception)
                {
                    // Best effort: a failed stop must not keep the record or block the daemon cancel.
                }
            }

            var canceled = false;
            if (daemon is { IsConfigured: true })
            {
                try
                {
                    canceled = await daemon.CancelAsync(record.OperationId, ct)
                        .ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // A missing or failing daemon must not keep the local record or block other
                    // remembered sessions from being stopped.
                }
            }
            sessions.Remove(record.SessionId);
            if (stoppedProcess || canceled || record.Status != "running")
                stopped++;
            else
                cleared++;
        }
        var fields = new List<ResultField>
        {
            new("Stopped", stopped.ToString(System.Globalization.CultureInfo.InvariantCulture)),
        };
        if (cleared > 0)
            fields.Add(new ResultField(
                "Cleared",
                cleared.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        return new ProductCommandResult(true, fields, new NetplayLeaveView(stopped, cleared));
    }

    private static async Task<ProductCommandResult> FinishAsync(
        IProcessSession session,
        CancellationToken ct,
        bool keepRunning,
        IReadOnlyList<ResultField> fields,
        Func<string, object>? payloadForStatus = null)
    {
        try
        {
            var outcome = await session.WaitAsync(ct).ConfigureAwait(false);
            if (!outcome.Successful)
            {
                return ProductCommandResult.Failure(
                    outcome.Error ?? $"rook-net exited with code {outcome.ExitCode?.ToString() ?? "unknown"}.");
            }
            return new ProductCommandResult(
                true,
                [.. fields, new ResultField("Status", "stopped")],
                payloadForStatus?.Invoke("stopped"));
        }
        catch (OperationCanceledException)
        {
            // A daemon-hosted sidecar is a durable session; its command child going away must not
            // stop it. A foreground sidecar still stops with Ctrl+C.
            if (!keepRunning)
                await session.StopAsync(CancellationToken.None).ConfigureAwait(false);
            var status = keepRunning ? "running" : "stopped";
            return new ProductCommandResult(
                true,
                [.. fields, new ResultField("Status", status)],
                payloadForStatus?.Invoke(status));
        }
    }

    private static TimeSpan Lifetime(int seconds) =>
        TimeSpan.FromSeconds(Math.Clamp(seconds, MinimumTtlSeconds, MaximumTtlSeconds));

    private static string Bound(string value) =>
        value.Length <= 512 ? value : value[..512];
}

/// <summary>One session row in the `party status` payload. The trailing fields are the last
/// sidecar statistics event, when the durable log carries one.</summary>
public sealed record NetplaySessionView(
    string SessionId,
    string Role,
    string GameId,
    string OperationId,
    string? Code,
    string? Address,
    int Port,
    int? UdpPort,
    string ExpiresAt,
    string Status,
    string? Error,
    int? RttMs = null,
    string? Path = null,
    string? Relay = null,
    long? SentBytes = null,
    long? ReceivedBytes = null,
    long? LostPackets = null,
    int? Connections = null,
    string? TelemetryAt = null,
    IReadOnlyList<NetplayPeerView>? Peers = null,
    string? ConnectionState = null,
    int? Reconnects = null);

/// <summary>The last `{"event":"stats"}` line a sidecar printed: a bounded snapshot of the live
/// QUIC path, not a durable metric store.</summary>
internal sealed record NetplayTelemetry(
    int? RttMs,
    string? Path,
    string? Relay,
    long? SentBytes,
    long? ReceivedBytes,
    long? LostPackets,
    int? Connections,
    string? At,
    string? State = null,
    int? Reconnects = null)
{
    internal static NetplayTelemetry? FindLast(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
            return null;
        NetplayTelemetry? last = null;
        foreach (var line in output.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0)
                continue;
            try
            {
                using var document = JsonDocument.Parse(trimmed);
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object
                    || !root.TryGetProperty("event", out var eventName)
                    || eventName.ValueKind != JsonValueKind.String
                    || eventName.GetString() != "stats")
                {
                    continue;
                }
                last = new NetplayTelemetry(
                    GetInt32(root, "rttMs", "rtt_ms", "rtt"),
                    GetString(root, "path"),
                    GetString(root, "relay"),
                    GetInt64(root, "sentBytes", "sent_bytes", "sent"),
                    GetInt64(root, "receivedBytes", "received_bytes", "received"),
                    GetInt64(root, "lostPackets", "lost_packets", "lost"),
                    GetInt32(root, "connections", "peers"),
                    GetTimestamp(root),
                    GetString(root, "state"),
                    GetInt32(root, "reconnects"));
            }
            catch (JsonException)
            {
                // A log line may be partial; keep scanning for the last complete stats event.
            }
        }
        return last;
    }

    private static string? GetString(JsonElement root, params string[] names)
    {
        foreach (var name in names)
        {
            if (root.TryGetProperty(name, out var value)
                && value.ValueKind == JsonValueKind.String
                && value.GetString() is { Length: > 0 } text)
            {
                return text;
            }
        }
        return null;
    }

    private static string? GetTimestamp(JsonElement root)
    {
        if (!root.TryGetProperty("updatedAt", out var value))
            return null;
        long millis;
        if (value.ValueKind == JsonValueKind.Number)
        {
            if (!value.TryGetInt64(out millis))
                return null;
        }
        else if (value.ValueKind == JsonValueKind.String
            && long.TryParse(
                value.GetString(),
                System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture,
                out var parsed))
        {
            millis = parsed;
        }
        else
        {
            return null;
        }
        if (millis is < -62135596800000 or > 253402300799999)
            return null;
        return DateTimeOffset.FromUnixTimeMilliseconds(millis)
            .ToString("O", System.Globalization.CultureInfo.InvariantCulture);
    }

    private static int? GetInt32(JsonElement root, params string[] names)
    {
        foreach (var name in names)
        {
            if (!root.TryGetProperty(name, out var value))
                continue;
            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number))
                return number;
            if (value.ValueKind == JsonValueKind.String
                && int.TryParse(
                    value.GetString(),
                    System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out var parsed))
            {
                return parsed;
            }
        }
        return null;
    }

    private static long? GetInt64(JsonElement root, params string[] names)
    {
        foreach (var name in names)
        {
            if (!root.TryGetProperty(name, out var value))
                continue;
            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number))
                return number;
            if (value.ValueKind == JsonValueKind.String
                && long.TryParse(
                    value.GetString(),
                    System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out var parsed))
            {
                return parsed;
            }
        }
        return null;
    }
}

/// <summary>The complete `party status` payload. A desktop surface decodes this raw map; it does
/// not need a new protobuf RPC for a module-owned view.</summary>
public sealed record NetplaySessionsView(IReadOnlyList<NetplaySessionView> Sessions);
