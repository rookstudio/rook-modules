using Re.Abi;
using Re.Module.Sdk;
using Re.Platform;
using Re.Vocab.Core;

namespace Re.Module.Netplay;

/// <summary>Maps the `party` command inputs to one foreground sidecar session. It owns ticket
/// validation, consent, lifetime bounds and the result shape; the sidecar owns the tunnel.</summary>
internal sealed class NetplayOperations(
    IRookNetProcess process,
    NetplayGameRegistry games,
    INetplayConsole console) : IPartyOperations
{
    private const int MinimumTtlSeconds = 60;
    private const int MaximumTtlSeconds = 24 * 60 * 60;
    private static readonly TimeSpan NetplayDiscoveryTimeout = TimeSpan.FromSeconds(8);

    /// <inheritdoc />
    public async Task<ProductCommandResult> ExecuteAsync(
        string operation, object input, IExecutionContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        return operation switch
        {
            "party.host" => await HostAsync((PartyHostInput)input, ct).ConfigureAwait(false),
            "party.join" => await JoinAsync((PartyJoinInput)input, context, ct).ConfigureAwait(false),
            _ => ProductCommandResult.Refusal(
                "netplay.unknown-operation", $"Unknown netplay operation '{operation}'."),
        };
    }

    private async Task<ProductCommandResult> HostAsync(PartyHostInput input, CancellationToken ct)
    {
        if (input.Port is < 0 or > 65535)
            return ProductCommandResult.Refusal(
                "netplay.invalid-port", "The game port must be between 1 and 65535, or 0 to discover it.");
        if (string.IsNullOrWhiteSpace(input.Game) || input.Game.Length > 64)
            return ProductCommandResult.Refusal(
                "netplay.invalid-game", "The game id must be a non-empty token of at most 64 characters.");
        if (!input.Yes)
            return ProductCommandResult.Failed(new ProductError(
                "netplay.consent-required",
                "Hosting opens a network listener and starts the rook-net sidecar. Re-run with --yes.",
                $"rl party host {input.Port} --game {input.Game} --yes"));

        var port = input.Port;
        if (port == 0)
        {
            if (games.Find(input.Game) is not { } game)
            {
                return ProductCommandResult.Failed(new ProductError(
                    "netplay.no-game-adapter",
                    $"No netplay adapter is installed for game '{input.Game}'.",
                    "Pass the game's TCP port explicitly, or install the game module that owns "
                    + "the adapter."));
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
        }

        var lifetime = Lifetime(input.TtlSeconds);
        var token = PartyCodec.NewToken();
        var sessionId = PartyCodec.NewSessionId();
        var expires = DateTimeOffset.UtcNow + lifetime;

        IProcessSession session;
        SidecarReady ready;
        try
        {
            (session, ready) = await process
                .HostAsync(port, token, lifetime, ct)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return ProductCommandResult.Failure(exception.Message);
        }

        await using var sessionLease = session;
        var invite = new PartyInvite(
            Version: 1,
            SessionId: sessionId,
            GameId: input.Game,
            Port: port,
            EndpointTicket: ready.EndpointTicket!,
            Token: token,
            ExpiresAt: expires,
            Transport: "iroh");
        var code = PartyCodec.Encode(invite);
        console.WriteLine($"Invite: {code}");
        console.WriteLine(
            $"Transport: iroh; game {input.Game}; port {port}; expires {expires:u}");
        console.WriteLine("Press Ctrl+C to stop hosting.");

        return await FinishAsync(
            session, ct,
            [
                new ResultField("Session", sessionId),
                new ResultField("Game", input.Game),
                new ResultField("Port", port.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                new ResultField("Transport", "iroh"),
                new ResultField("Expires", expires.ToString("O", System.Globalization.CultureInfo.InvariantCulture)),
                new ResultField("Code", code),
            ]).ConfigureAwait(false);
    }

    private async Task<ProductCommandResult> JoinAsync(
        PartyJoinInput input,
        IExecutionContext context,
        CancellationToken ct)
    {
        if (input.LocalPort is < 0 or > 65535)
            return ProductCommandResult.Refusal(
                "netplay.invalid-local-port", "The local port must be between 0 and 65535.");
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
                    (ushort)input.LocalPort,
                    lifetime,
                    ct)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return ProductCommandResult.Failure(exception.Message);
        }

        await using var sessionLease = session;
        if (ready.LocalPort is not (>= 1 and <= 65535))
        {
            return ProductCommandResult.Failed(new ProductError(
                "netplay.invalid-local-port",
                $"rook-net reported an invalid local proxy port ({ready.LocalPort?.ToString() ?? "none"}).",
                "Retry with --local-port 0 to let the sidecar choose another port."));
        }
        var localPort = ready.LocalPort.Value;
        var address = $"127.0.0.1:{localPort}";
        console.WriteLine($"Local server: {address}");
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
                await session.StopAsync(CancellationToken.None).ConfigureAwait(false);
                return ProductCommandResult.Failure(exception.Message);
            }
            if (!launched.Started)
            {
                await session.StopAsync(CancellationToken.None).ConfigureAwait(false);
                return ProductCommandResult.Failed(new ProductError(
                    "netplay.launch-failed",
                    launched.Error ?? "The game adapter did not start the client.",
                    launched.Next));
            }
        }
        else
        {
            console.WriteLine("Enter this address in the game. Press Ctrl+C to stop.");
        }
        return await FinishAsync(
            session, ct,
            [
                new ResultField("Address", address),
                new ResultField("LocalPort", localPort.ToString(
                    System.Globalization.CultureInfo.InvariantCulture)),
                new ResultField("Game", invite.GameId),
                new ResultField("Transport", "iroh"),
                new ResultField("Expires", invite.ExpiresAt.ToString(
                    "O", System.Globalization.CultureInfo.InvariantCulture)),
            ]).ConfigureAwait(false);
    }

    private static async Task<ProductCommandResult> FinishAsync(
        IProcessSession session,
        CancellationToken ct,
        IReadOnlyList<ResultField> fields)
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
                true, [.. fields, new ResultField("Status", "stopped")]);
        }
        catch (OperationCanceledException)
        {
            await session.StopAsync(CancellationToken.None).ConfigureAwait(false);
            return new ProductCommandResult(
                true, [.. fields, new ResultField("Status", "stopped")]);
        }
    }

    private static TimeSpan Lifetime(int seconds) =>
        TimeSpan.FromSeconds(Math.Clamp(seconds, MinimumTtlSeconds, MaximumTtlSeconds));
}
