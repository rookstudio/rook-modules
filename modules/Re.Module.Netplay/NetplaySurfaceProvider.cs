using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Re.Module.Sdk;
using Re.Platform;
using Re.Product;
using Re.Vocab.Core;

namespace Re.Module.Netplay;

/// <summary>The netplay screen: remembered local party sessions and installed game adapters. A
/// read only inspects local session records and process state; it never starts a sidecar, touches
/// the network or exposes invite codes and control tokens. Reviewed actions stop a chosen session
/// or start a background host for a supported game through the same operations the CLI uses.
/// The private exchange previews and joins one explicit invite, copies an active host invitation
/// and lists real session summaries for the desktop; secrets only travel in the direct invite
/// reply and never in the snapshot or session list.</summary>
internal sealed class NetplaySurfaceProvider : ISurfaceFormProvider, ISurfaceExchangeProvider
{
    internal const string SurfaceId = "netplay.status";
    internal const string OverviewSectionId = "netplay.overview";
    internal const string GamesSectionId = "netplay.games";
    internal const string HostSubmit = "Host party";
    internal const string StopSubmit = "Stop session";
    internal const string ClearSubmit = "Clear record";
    internal const string PortField = "port";
    internal const string UdpField = "udp";
    internal const string LifetimeField = "lifetime";
    internal const string PreviewInviteAction = "previewInvite";
    internal const string JoinAction = "join";
    internal const string SessionsAction = "sessions";
    internal const string InviteAction = "invite";
    internal const string GamesAction = "games";

    private const int MaxGames = 32;
    private const int MaxSessions = 64;
    private const int MaxTitleLength = 256;
    private const int MaxSubtitleLength = 512;
    private const int MaxGameIdLength = 128;
    private const int DefaultLifetimeMinutes = 120;
    private const int MaximumLifetimeMinutes = 1440;

    private static readonly SurfaceGlyph RadioGlyph = new("Radio");

    private static readonly SurfaceMount SidebarMount = new("netplay.sidebar", SurfaceSlots.Sidebar)
    {
        Title = "Netplay",
        Glyph = RadioGlyph,
        Order = 410,
    };

    private static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> DeclaredExchanges =
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
        {
            [PreviewInviteAction] = Array.Empty<string>(),
            [SessionsAction] = Array.Empty<string>(),
            [InviteAction] = Array.Empty<string>(),
            [GamesAction] = Array.Empty<string>(),
            [JoinAction] = new[]
            {
                SurfaceFormEffects.Network,
                SurfaceFormEffects.Process,
                SurfaceFormEffects.Write,
            },
        };

    private readonly NetplayGameRegistry _games;
    private readonly PartySessionStore? _sessions;
    private readonly IProcessSessions? _processes;
    private readonly NetplayOperations? _operations;
    private readonly IGameStatusRegistry? _gameStatuses;

    internal NetplaySurfaceProvider(
        NetplayGameRegistry games,
        PartySessionStore? sessions,
        IProcessSessions? processes,
        NetplayOperations? operations = null,
        IGameStatusRegistry? gameStatuses = null)
    {
        _games = games ?? throw new ArgumentNullException(nameof(games));
        _sessions = sessions;
        _processes = processes;
        _operations = operations;
        _gameStatuses = gameStatuses;
    }

    /// <inheritdoc />
    public IReadOnlyDictionary<string, IReadOnlyList<string>> Exchanges => DeclaredExchanges;

    /// <inheritdoc />
    public async Task<ModuleSurface> ReadAsync(CancellationToken ct = default)
    {
        var model = await BuildModelAsync(strict: false, ct).ConfigureAwait(false);
        return new ModuleSurface(
            SurfaceId,
            "Netplay",
            [
                new SurfaceSection(OverviewSectionId, "Netplay", model.Overview),
                new SurfaceSection(GamesSectionId, "Games", model.Games),
            ])
        {
            Mounts = BuildMounts(model.HostTargets),
        };
    }

    private static IReadOnlyList<SurfaceMount> BuildMounts(
        IReadOnlyList<NetplayHostTarget> hostTargets)
    {
        var mounts = new List<SurfaceMount>(2) { SidebarMount };
        if (hostTargets.Count == 0)
            return mounts;
        mounts.Add(new SurfaceMount("netplay.game-menu", SurfaceSlots.GameMenu)
        {
            Title = "Host session…",
            SectionId = GamesSectionId,
            Glyph = RadioGlyph,
            Order = 410,
        });
        return mounts;
    }

    /// <inheritdoc />
    public Task<ModuleSurface> EditAsync(SurfaceEdit edit, CancellationToken ct = default) =>
        throw new NotSupportedException("The netplay surface is form-driven and read-only for catalog edits.");

    /// <inheritdoc />
    public async Task SubmitAsync(SurfaceFormRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();
        if (!string.Equals(request.SurfaceId, SurfaceId, StringComparison.Ordinal))
        {
            throw new SurfaceEditException(
                SurfaceErrorCodes.SurfaceNotFound,
                "The form does not belong to this surface.");
        }

        NetplayModel model;
        try
        {
            model = await BuildModelAsync(strict: true, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            throw new SurfaceEditException(
                "netplay.action-failed",
                "The netplay state could not be read before the action.");
        }

        if (request.Values is null || !model.Actions.TryGetValue(request.ItemId, out var action))
        {
            throw new SurfaceEditException(
                "surface.item-not-found",
                "This action is no longer available. Refresh and review it again.");
        }
        if (!string.Equals(request.Revision, action.Revision, StringComparison.Ordinal))
        {
            throw new SurfaceEditException(
                "surface.stale-revision",
                "The reviewed state changed. Refresh and review the action again.");
        }

        var port = 0;
        var udp = false;
        var lifetime = DefaultLifetimeMinutes;
        if (action.Kind == ActionKinds.HostGame)
        {
            if (request.Values.Count != 3
                || !request.Values.TryGetValue(PortField, out var portValue)
                || !request.Values.TryGetValue(UdpField, out var udpValue)
                || !request.Values.TryGetValue(LifetimeField, out var lifetimeValue)
                || !TryInt(portValue, out port) || port is < 0 or > 65535
                || udpValue is not ("true" or "false")
                || !TryInt(lifetimeValue, out lifetime)
                || lifetime is < 1 or > MaximumLifetimeMinutes)
            {
                throw InvalidValues();
            }
            udp = string.Equals(udpValue, "true", StringComparison.Ordinal);
        }
        else if (request.Values.Count != 0)
        {
            throw InvalidValues();
        }

        var operations = _operations;
        if (operations is null)
        {
            throw new SurfaceEditException(
                "surface.item-not-found",
                "This action is no longer available. Refresh and review it again.");
        }

        try
        {
            ProductCommandResult result;
            if (action.Kind == ActionKinds.HostGame)
            {
                if (action.GameId is null || _games.Find(action.GameId) is null)
                {
                    throw new SurfaceEditException(
                        "surface.item-not-found",
                        "This action is no longer available. Refresh and review it again.");
                }
                result = await operations.HostAsync(
                        new PartyHostInput(
                            Port: port,
                            Game: action.GameId,
                            TtlSeconds: lifetime * 60,
                            Udp: udp,
                            Background: true,
                            Yes: true,
                            Admission: false),
                        ct)
                    .ConfigureAwait(false);
            }
            else
            {
                result = await operations.LeaveAsync(
                        new PartyLeaveInput(Session: action.SessionId),
                        ct)
                    .ConfigureAwait(false);
            }
            if (!result.Succeeded)
            {
                var error = result.Error;
                throw new SurfaceEditException(
                    NormalizeCode(
                        error?.Code,
                        action.Kind == ActionKinds.HostGame
                            ? "netplay.host-failed"
                            : "netplay.stop-failed"),
                    error?.Message ?? "The netplay action could not be completed.");
            }
        }
        catch (SurfaceEditException)
        {
            throw;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            throw new SurfaceEditException(
                "netplay.action-failed",
                "The netplay action could not be completed.");
        }
    }

    /// <inheritdoc />
    public async Task<SurfaceExchangeResult> ExchangeAsync(
        SurfaceExchangeRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();
        if (!string.Equals(request.SurfaceId, SurfaceId, StringComparison.Ordinal))
        {
            throw new SurfaceEditException(
                SurfaceErrorCodes.SurfaceNotFound,
                "The exchange does not belong to this surface.");
        }

        return request.Action switch
        {
            PreviewInviteAction => await PreviewInviteAsync(request.Input, ct).ConfigureAwait(false),
            JoinAction => await JoinExchangeAsync(request, ct).ConfigureAwait(false),
            SessionsAction => await ListSessionsAsync(request, ct).ConfigureAwait(false),
            InviteAction => ReadInvite(request.Input),
            GamesAction => await ListGamesAsync(ct).ConfigureAwait(false),
            _ => throw new SurfaceEditException(
                "surface.exchange-unsupported",
                "This netplay action is not supported."),
        };
    }

    private async Task<SurfaceExchangeResult> PreviewInviteAsync(
        string? code,
        CancellationToken ct)
    {
        var trimmed = NormalizeCode(code);
        if (!PartyCodec.TryDecode(trimmed, DateTimeOffset.UtcNow, out var invite, out var error))
            throw InviteRefusal(error);

        var gameName = await ResolveDisplayNameAsync(invite.GameId, ct).ConfigureAwait(false);
        var payload = new NetplayInvitePreviewOutput(
            invite.SessionId,
            invite.GameId,
            gameName,
            OptionalSafeText(invite.HostName, MaxGameIdLength),
            invite.Port,
            invite.UdpPort,
            invite.Protocol,
            invite.ExpiresAt.ToString("O", CultureInfo.InvariantCulture));
        var json = JsonSerializer.Serialize(
            payload, NetplayJsonContext.Default.NetplayInvitePreviewOutput);
        return new SurfaceExchangeResult(json, Revision: InvitationRevision(trimmed));
    }

    private async Task<SurfaceExchangeResult> JoinExchangeAsync(
        SurfaceExchangeRequest request,
        CancellationToken ct)
    {
        ValidateJoinOptions(request.Options);
        var code = NormalizeCode(request.Input);
        if (string.IsNullOrEmpty(request.Revision)
            || !string.Equals(request.Revision, InvitationRevision(code), StringComparison.Ordinal))
        {
            throw new SurfaceEditException(
                "surface.stale-revision",
                "The invitation preview is out of date. Preview the code again before joining.");
        }
        if (!PartyCodec.TryDecode(code, DateTimeOffset.UtcNow, out _, out var error))
            throw InviteRefusal(error);

        var operations = _operations;
        if (operations is null || _sessions is null)
        {
            throw new SurfaceEditException(
                "netplay.unavailable",
                "Netplay sessions are unavailable for this profile.");
        }

        ProductCommandResult result;
        try
        {
            result = await operations
                .JoinAsync(
                    new PartyJoinInput(code, Background: true, Yes: true),
                    context: null,
                    ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            throw new SurfaceEditException(
                "netplay.join-failed",
                "The party could not be joined.");
        }
        if (!result.Succeeded)
        {
            throw MapCommandRefusal(
                result, "netplay.join-failed", "The party could not be joined.");
        }
        if (result.Payload is not NetplayJoinView view)
        {
            throw new SurfaceEditException(
                "netplay.join-failed",
                "The party could not be joined.");
        }

        var payload = new NetplayJoinOutput(
            view.SessionId,
            view.GameId,
            view.Role,
            view.Address,
            view.Port,
            view.UdpPort,
            view.Status,
            view.ExpiresAt);
        return new SurfaceExchangeResult(
            JsonSerializer.Serialize(payload, NetplayJsonContext.Default.NetplayJoinOutput));
    }

    private static void ValidateJoinOptions(IReadOnlyDictionary<string, string>? options)
    {
        if (options is null || options.Count == 0)
            return;
        if (options.Count != 1)
            throw InvalidOptions();
        foreach (var pair in options)
        {
            if (!string.Equals(pair.Key, "launch", StringComparison.OrdinalIgnoreCase))
                throw InvalidOptions();
            if (string.Equals(pair.Value, "false", StringComparison.OrdinalIgnoreCase))
                return;
            if (string.Equals(pair.Value, "true", StringComparison.OrdinalIgnoreCase))
            {
                throw new SurfaceEditException(
                    "netplay.launch-unsupported",
                    "Joining here starts the tunnel only. Launch the game from its page after joining.");
            }
            throw InvalidOptions();
        }
    }

    private static SurfaceEditException InvalidOptions() =>
        new("netplay.invalid-options", "The join options are not valid.");

    private SurfaceExchangeResult ReadInvite(string? sessionId)
    {
        var store = _sessions;
        if (store is null)
        {
            throw new SurfaceEditException(
                "netplay.unavailable",
                "Netplay session history is unavailable for this profile.");
        }
        var id = sessionId?.Trim() ?? string.Empty;
        if (id.Length == 0 || !store.IsValidId(id))
        {
            throw new SurfaceEditException(
                "netplay.session-not-found", "The netplay session was not found.");
        }

        PartySessionRecord? record;
        try
        {
            record = store.Read(id);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            throw new SurfaceEditException(
                "netplay.unavailable", "Netplay session history could not be read.");
        }
        if (record is null)
        {
            throw new SurfaceEditException(
                "netplay.session-not-found", "The netplay session was not found.");
        }
        var code = record.Code;
        if (!string.Equals(record.Role, "host", StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(code))
        {
            throw new SurfaceEditException(
                "netplay.invite-unavailable", "This session has no active invitation.");
        }
        if (!string.Equals(StatusOf(record), "running", StringComparison.Ordinal))
        {
            throw new SurfaceEditException(
                "netplay.session-not-running",
                "The host session is not running. Start hosting again to create a new invitation.");
        }

        var now = DateTimeOffset.UtcNow;
        if (record.ExpiresAt <= now)
        {
            throw new SurfaceEditException(
                "netplay.invite-expired", "The invitation has expired.");
        }
        if (!PartyCodec.TryDecode(code, now, out _, out var error))
        {
            if (string.Equals(error, PartyCodec.ExpiredError, StringComparison.Ordinal))
            {
                throw new SurfaceEditException(
                    "netplay.invite-expired", "The invitation has expired.");
            }
            throw new SurfaceEditException(
                "netplay.invite-unavailable", "The stored invitation is no longer valid.");
        }
        return new SurfaceExchangeResult(code.Trim());
    }

    private async Task<SurfaceExchangeResult> ListSessionsAsync(
        SurfaceExchangeRequest request,
        CancellationToken ct)
    {
        var filter = ReadSessionGameFilter(request.Options);
        if (_sessions is null)
        {
            return new SurfaceExchangeResult(
                JsonSerializer.Serialize(
                    Array.Empty<NetplaySessionExchangeRow>(),
                    NetplayJsonContext.Default.NetplaySessionExchangeRowArray));
        }

        NetplayModel model;
        try
        {
            model = await BuildModelAsync(strict: false, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            throw new SurfaceEditException(
                "netplay.unavailable", "Netplay sessions could not be read.");
        }

        IReadOnlyList<PartySessionRecord> records;
        try
        {
            records = _sessions.List();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            throw new SurfaceEditException(
                "netplay.unavailable", "Netplay sessions could not be read.");
        }

        var stopItems = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in model.Actions)
        {
            if (pair.Value.Kind == ActionKinds.StopSession
                && pair.Value.SessionId is { Length: > 0 } sessionId)
            {
                stopItems[sessionId] = pair.Key;
            }
        }

        var ordered = records
            .Where(record => filter is null || GameIdAliases.Matches(record.GameId, filter))
            .Select(record => (Record: record, Status: StatusOf(record)))
            .OrderByDescending(entry => string.Equals(
                entry.Status, "running", StringComparison.Ordinal))
            .ThenByDescending(entry => entry.Record.StartedAt)
            .Take(MaxSessions)
            .ToArray();

        var rows = new NetplaySessionExchangeRow[ordered.Length];
        for (var index = 0; index < ordered.Length; index++)
        {
            var (record, status) = ordered[index];
            var live = string.Equals(status, "running", StringComparison.Ordinal);
            NetplayTelemetry? telemetry = null;
            IReadOnlyList<NetplayPeerView>? peers = null;
            if (_operations is not null)
            {
                try
                {
                    telemetry = await _operations
                        .ReadTelemetryAsync(record, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    // Telemetry is an optional hint; the summary still reflects the session.
                }
                if (live && string.Equals(record.Role, "host", StringComparison.Ordinal))
                {
                    try
                    {
                        peers = await _operations
                            .ReadPeersAsync(record, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception exception) when (exception is not OutOfMemoryException)
                    {
                        // An unreachable control socket leaves the peer count unknown.
                    }
                }
            }

            int? players = null;
            if (string.Equals(record.Role, "host", StringComparison.Ordinal))
            {
                if (peers is not null)
                {
                    players = peers.Count(peer =>
                        peer.Connected
                        && !string.Equals(peer.State, "denied", StringComparison.OrdinalIgnoreCase));
                }
                else if (telemetry?.Connections is { } connections)
                {
                    players = Math.Clamp(connections, 0, 10_000);
                }
            }

            rows[index] = new NetplaySessionExchangeRow(
                record.SessionId,
                SafeText(record.GameId, "unknown", MaxGameIdLength),
                SafeText(record.Role, "unknown", 16),
                status,
                live,
                players,
                telemetry?.RttMs,
                string.Equals(record.Role, "join", StringComparison.Ordinal)
                    && IsLoopbackAddress(record.Address)
                        ? record.Address
                        : null,
                record.Port is >= 1 and <= 65535 ? record.Port : null,
                record.UdpPort is >= 1 and <= 65535 ? record.UdpPort : null,
                stopItems.GetValueOrDefault(record.SessionId),
                null,
                record.ExpiresAt.ToString("O", CultureInfo.InvariantCulture));
        }

        return new SurfaceExchangeResult(
            JsonSerializer.Serialize(
                rows, NetplayJsonContext.Default.NetplaySessionExchangeRowArray));
    }

    private static string? ReadSessionGameFilter(IReadOnlyDictionary<string, string>? options)
    {
        if (options is null || options.Count == 0)
            return null;
        if (options.Count != 1)
            throw InvalidOptions();
        foreach (var pair in options)
        {
            if (!string.Equals(pair.Key, "gameId", StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(pair.Value)
                || pair.Value.Length > MaxGameIdLength
                || pair.Value.Any(char.IsControl))
            {
                throw InvalidOptions();
            }
            return pair.Value.Trim();
        }
        return null;
    }

    private async Task<SurfaceExchangeResult> ListGamesAsync(CancellationToken ct)
    {
        NetplayModel model;
        try
        {
            model = await BuildModelAsync(strict: false, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            throw new SurfaceEditException(
                "netplay.unavailable", "Netplay games could not be read.");
        }

        var rows = model.HostTargets
            .Select(target => new NetplayGameExchangeRow(
                target.GameId,
                target.DisplayName,
                target.HostItemId,
                target.HostRevision))
            .ToArray();
        return new SurfaceExchangeResult(
            JsonSerializer.Serialize(
                rows, NetplayJsonContext.Default.NetplayGameExchangeRowArray));
    }

    internal static string InvitationRevision(string? code) =>
        Digest("netplay.join", NormalizeCode(code));

    private static string NormalizeCode(string? code) => code?.Trim() ?? string.Empty;

    private static SurfaceEditException InviteRefusal(string error) =>
        string.Equals(error, PartyCodec.ExpiredError, StringComparison.Ordinal)
            ? new SurfaceEditException("netplay.invite-expired", "The invitation has expired.")
            : new SurfaceEditException(
                "netplay.invalid-invite", "The invitation code is not valid.");

    private static SurfaceEditException MapCommandRefusal(
        ProductCommandResult result,
        string fallbackCode,
        string fallbackMessage)
    {
        var error = result.Error;
        var candidate = error?.Code;
        var code = candidate is { Length: > 0 }
            && candidate.StartsWith("netplay.", StringComparison.Ordinal)
            ? NormalizeCode(candidate, fallbackCode)
            : fallbackCode;
        var message = string.Equals(code, fallbackCode, StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(error?.Message)
                ? fallbackMessage
                : OptionalSafeText(error.Message, 512) ?? fallbackMessage;
        return new SurfaceEditException(code, message);
    }

    private async Task<NetplayModel> BuildModelAsync(bool strict, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        IReadOnlyList<PartySessionRecord> records = [];
        var sessionReadFailed = false;
        if (_sessions is null)
        {
            records = [];
        }
        else
        {
            try
            {
                records = _sessions.List();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException && !strict)
            {
                sessionReadFailed = true;
                records = [];
            }
        }

        var statuses = await ReadGameStatusesAsync(ct).ConfigureAwait(false);
        var rows = records
            .Select(record =>
            {
                var status = StatusOf(record);
                return new SessionRow(record, status, status == "running");
            })
            .ToArray();

        var groups = new Dictionary<string, NetplayGroup>(StringComparer.OrdinalIgnoreCase);
        var adapterCount = 0;
        foreach (var game in _games.Games)
        {
            if (string.IsNullOrWhiteSpace(game.GameId))
                continue;
            adapterCount++;
            var group = EnsureGroup(groups, AliasKey(game.GameId), game.GameId);
            group.HasAdapter = true;
            group.AdapterGameId ??= game.GameId;
        }
        foreach (var row in rows)
        {
            var gameId = string.IsNullOrWhiteSpace(row.Record.GameId)
                ? "unknown"
                : row.Record.GameId;
            EnsureGroup(groups, AliasKey(gameId), gameId).Sessions.Add(row);
        }

        foreach (var group in groups.Values)
            ResolveGroup(group, statuses);

        var ordered = groups.Values
            .OrderBy(group => group.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(group => group.GameId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(group => group.Key, StringComparer.Ordinal)
            .ToArray();

        var overview = BuildOverview(rows, adapterCount, sessionReadFailed);
        var games = new List<SurfaceItem>();
        var actions = new Dictionary<string, NetplayAction>(StringComparer.Ordinal);
        var hostTargets = new List<NetplayHostTarget>();
        var gamesShown = 0;
        var sessionsShown = 0;

        foreach (var group in ordered)
        {
            if (gamesShown >= MaxGames)
                break;
            gamesShown++;

            var gameId = IsCanonicalGameId(group.GameId) ? group.GameId : null;
            var canHost = group.HasAdapter
                && _operations is not null
                && _sessions is not null
                && gameId is not null;
            games.Add(GroupSummaryItem(group, gameId, canHost));

            if (canHost)
            {
                var hostId = ItemId("netplay.host", group.GameId);
                var revision = Digest("netplay.host", group.GameId, "background");
                actions[hostId] = new NetplayAction(
                    ActionKinds.HostGame,
                    revision,
                    SessionId: null,
                    GameId: group.GameId);
                hostTargets.Add(new NetplayHostTarget(
                    group.GameId,
                    group.DisplayName,
                    hostId,
                    revision));
                var fields = new SettingField[]
                {
                    new(
                        PortField,
                        "int",
                        "Local game port (0 detects a running world)",
                        "0",
                        null,
                        false),
                    new(
                        UdpField,
                        "bool",
                        "Also forward UDP on the same port",
                        "false",
                        null,
                        false),
                    new(
                        LifetimeField,
                        "int",
                        "Session lifetime in minutes",
                        DefaultLifetimeMinutes.ToString(CultureInfo.InvariantCulture),
                        null,
                        false),
                };
                games.Add(new SurfaceItem(
                    hostId,
                    SafeText($"Host {group.DisplayName}", "Host party", MaxTitleLength),
                    "Start a background tunnel for this game. No game client is launched.",
                    gameId)
                {
                    Form = new SurfaceForm(
                        fields,
                        Submit: HostSubmit,
                        Revision: revision,
                        Effects: new[] { "network", "process", "write" }),
                });
            }

            foreach (var row in group.Sessions)
            {
                if (sessionsShown >= MaxSessions)
                    break;
                sessionsShown++;
                games.Add(new SurfaceItem(
                    ItemId("netplay.session", row.Record.SessionId),
                    SessionTitle(row),
                    SessionSubtitle(row),
                    gameId));

                if (_operations is null)
                    continue;
                var stopId = ItemId("netplay.stop", row.Record.SessionId);
                var stopRevision = SessionDigest(row);
                var submit = row.Live ? StopSubmit : ClearSubmit;
                var effects = row.Live || row.Status == "unknown"
                    ? new[] { "delete", "process" }
                    : new[] { "delete" };
                actions[stopId] = new NetplayAction(
                    ActionKinds.StopSession,
                    stopRevision,
                    SessionId: row.Record.SessionId,
                    GameId: null);
                games.Add(new SurfaceItem(
                    stopId,
                    row.Live ? "Stop session" : "Clear session record",
                    row.Live
                        ? "Stops the background sidecar and removes the local session record."
                        : "Removes the stale local session record.",
                    gameId)
                {
                    Form = new SurfaceForm(
                        Array.Empty<SettingField>(),
                        Submit: submit,
                        Revision: stopRevision,
                        Effects: effects),
                });
            }
        }

        if (ordered.Length == 0)
        {
            games.Add(new SurfaceItem(
                "netplay.games.empty",
                "No netplay games",
                "Install or enable a game module with a netplay adapter to host it here."));
        }
        else if (ordered.Length > MaxGames || rows.Length > MaxSessions)
        {
            games.Add(new SurfaceItem(
                "netplay.games.more",
                "Some entries are not shown",
                SafeText(
                    $"Showing {gamesShown} of {ordered.Length} games and {sessionsShown} of "
                    + $"{rows.Length} sessions.",
                    "Additional games or sessions are not shown.",
                    MaxSubtitleLength)));
        }

        return new NetplayModel(overview, games, actions, hostTargets);
    }

    private List<SurfaceItem> BuildOverview(
        IReadOnlyList<SessionRow> rows,
        int adapterCount,
        bool sessionReadFailed)
    {
        var overview = new List<SurfaceItem>(2);
        if (_sessions is null)
        {
            overview.Add(new SurfaceItem(
                "netplay.overview.no-store",
                "Session history unavailable",
                "No writable netplay session store is available for this profile."));
        }
        else if (sessionReadFailed)
        {
            overview.Add(new SurfaceItem(
                "netplay.overview.unreadable",
                "Netplay session records could not be read",
                "Stored session files are unavailable until the next successful read."));
        }
        else if (rows.Count == 0)
        {
            overview.Add(new SurfaceItem(
                "netplay.overview.empty",
                "No netplay sessions",
                adapterCount == 0
                    ? "No netplay adapters are installed. Add a game module that provides netplay to host or join."
                    : "Nothing is running or remembered. Host a supported game below to open a direct tunnel."));
        }
        else
        {
            var live = rows.Count(row => row.Live);
            overview.Add(new SurfaceItem(
                "netplay.overview.summary",
                "Netplay sessions",
                $"{live} running · {rows.Count} remembered"));
        }
        if (adapterCount == 0 && rows.Count > 0)
        {
            overview.Add(new SurfaceItem(
                "netplay.overview.no-adapters",
                "No netplay adapters",
                "Remembered sessions can still be stopped, but hosting a game needs an installed netplay adapter."));
        }
        return overview;
    }

    private static SurfaceItem GroupSummaryItem(
        NetplayGroup group,
        string? gameId,
        bool canHost)
    {
        var title = SafeText(group.DisplayName, "Unknown game", MaxTitleLength);
        var parts = new List<string>(3)
        {
            group.HasAdapter ? "Netplay adapter ready" : "No netplay adapter installed",
        };
        if (group.Sessions.Count > 0)
            parts.Add($"{group.Sessions.Count} remembered session(s)");
        if (group.HasAdapter)
        {
            parts.Add(canHost
                ? "hosting starts a background tunnel"
                : "hosting unavailable for this profile");
        }
        return new SurfaceItem(
            ItemId("netplay.game", group.GameId),
            title,
            SafeText(string.Join(" · ", parts), "Netplay game", MaxSubtitleLength),
            gameId);
    }

    private string StatusOf(PartySessionRecord record)
    {
        if (!string.IsNullOrWhiteSpace(record.Error))
            return "failed";
        if (_processes is not null && !string.IsNullOrWhiteSpace(record.ProcessSessionId))
        {
            try
            {
                var process = _processes.Find(record.ProcessSessionId);
                return process is { HasExited: false } ? "running" : "not-running";
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                return "unknown";
            }
        }
        if (_processes is null && string.Equals(record.Status, "running", StringComparison.Ordinal))
            return "unknown";
        return "not-running";
    }

    private static string SessionTitle(SessionRow row)
    {
        var role = row.Record.Role switch
        {
            "host" => "Host",
            "join" => "Join",
            _ => "Netplay",
        };
        var sessionId = row.Record.SessionId;
        var shortId = sessionId.Length <= 8 ? sessionId : sessionId[..8];
        return SafeText($"{role} session {shortId}", $"{role} session", MaxTitleLength);
    }

    private static string SessionSubtitle(SessionRow row)
    {
        var record = row.Record;
        var parts = new List<string>(4)
        {
            SafeText(record.GameId, "unknown game", 64),
            row.Status switch
            {
                "running" => "running",
                "failed" => "failed",
                "unknown" => "status unknown",
                _ => "not running",
            },
        };
        if (string.Equals(record.Role, "host", StringComparison.Ordinal))
        {
            if (record.Port is >= 1 and <= 65535)
                parts.Add($"port {record.Port.ToString(CultureInfo.InvariantCulture)}");
            if (record.UdpPort is >= 1 and <= 65535)
                parts.Add($"udp {record.UdpPort.Value.ToString(CultureInfo.InvariantCulture)}");
        }
        else if (IsLoopbackAddress(record.Address))
        {
            parts.Add(record.Address!);
        }
        else if (record.Port is >= 1 and <= 65535)
        {
            parts.Add($"port {record.Port.ToString(CultureInfo.InvariantCulture)}");
        }
        if (!string.IsNullOrWhiteSpace(record.Error))
            parts.Add("last error recorded");
        return SafeText(string.Join(" · ", parts), "Netplay session", MaxSubtitleLength);
    }

    private static string SessionDigest(SessionRow row)
    {
        var record = row.Record;
        return Digest(
            "netplay.stop",
            record.SessionId,
            record.Role,
            record.GameId,
            row.Status,
            row.Live ? "1" : "0",
            record.ProcessSessionId,
            record.ProcessId?.ToString(CultureInfo.InvariantCulture),
            record.StartedAt.UtcTicks.ToString(CultureInfo.InvariantCulture),
            record.ExpiresAt.UtcTicks.ToString(CultureInfo.InvariantCulture),
            record.Error is null ? "0" : "1");
    }

    private async Task<IReadOnlyList<IGameStatus>> ReadGameStatusesAsync(CancellationToken ct)
    {
        if (_gameStatuses is null)
            return [];
        try
        {
            return await _gameStatuses.ListAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return [];
        }
    }

    private async Task<string> ResolveDisplayNameAsync(string? gameId, CancellationToken ct)
    {
        var statuses = await ReadGameStatusesAsync(ct).ConfigureAwait(false);
        var status = FindStatus(statuses, gameId, gameId, AliasKey(gameId));
        if (status is not null && !string.IsNullOrWhiteSpace(status.DisplayName))
            return SafeText(status.DisplayName, SafeText(gameId, "Netplay game", MaxTitleLength), MaxTitleLength);
        return SafeText(gameId, "Netplay game", MaxTitleLength);
    }

    private static IGameStatus? FindStatus(
        IReadOnlyList<IGameStatus> statuses,
        string? adapterGameId,
        string? sessionGameId,
        string? key)
    {
        foreach (var status in statuses)
        {
            if (GameIdAliases.Matches(status.Id, adapterGameId)
                || GameIdAliases.Matches(status.Id, sessionGameId)
                || GameIdAliases.Matches(status.Id, key))
            {
                return status;
            }
        }
        return null;
    }

    private static void ResolveGroup(NetplayGroup group, IReadOnlyList<IGameStatus> statuses)
    {
        var status = FindStatus(
            statuses, group.AdapterGameId, group.FallbackGameId, group.Key);
        if (status is not null)
        {
            group.GameId = status.Id;
            group.DisplayName = status.DisplayName;
        }
        else if (!string.IsNullOrWhiteSpace(group.AdapterGameId))
        {
            group.GameId = group.AdapterGameId;
            group.DisplayName = group.AdapterGameId;
        }
        else
        {
            group.GameId = group.FallbackGameId ?? group.Key;
            group.DisplayName = group.GameId;
        }
        group.DisplayName = SafeText(
            group.DisplayName,
            SafeText(group.GameId, "Unknown game", MaxTitleLength),
            MaxTitleLength);
    }

    private static string AliasKey(string? gameId)
    {
        var trimmed = gameId?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
            return "unknown";
        return GameIdAliases.Short(trimmed) ?? trimmed;
    }

    private static bool IsLoopbackAddress(string? address)
    {
        const string prefix = "127.0.0.1:";
        if (address is null
            || !address.StartsWith(prefix, StringComparison.Ordinal)
            || address.Length <= prefix.Length
            || address.Length > prefix.Length + 5)
        {
            return false;
        }
        var port = address[prefix.Length..];
        return port.All(char.IsAsciiDigit)
            && int.TryParse(
                port,
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var parsed)
            && parsed is >= 1 and <= 65535;
    }

    private static bool TryInt(string? value, out int result)
    {
        result = 0;
        if (string.IsNullOrEmpty(value)
            || value.Length > 10
            || !value.All(char.IsAsciiDigit))
        {
            return false;
        }
        return int.TryParse(
            value,
            NumberStyles.None,
            CultureInfo.InvariantCulture,
            out result);
    }

    private static SurfaceEditException InvalidValues() =>
        new("surface.invalid-values", "The form values are not valid for this action.");

    private static string Digest(string domain, params string?[] parts)
    {
        var builder = new StringBuilder(domain);
        foreach (var part in parts)
            builder.Append('\u001f').Append(part ?? string.Empty);
        return Convert.ToHexStringLower(
            SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
    }

    private static string ItemId(string prefix, params string?[] parts) =>
        prefix + "." + Digest(prefix, parts)[..24];

    private static string NormalizeCode(string? code, string fallback)
    {
        if (code is { Length: > 0 and <= 64 }
            && char.IsAsciiLetter(code[0])
            && code.All(character =>
                char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-'))
        {
            return code;
        }
        return fallback;
    }

    private static NetplayGroup EnsureGroup(
        Dictionary<string, NetplayGroup> groups,
        string key,
        string candidate)
    {
        if (!groups.TryGetValue(key, out var group))
        {
            group = new NetplayGroup(key);
            groups[key] = group;
        }
        group.FallbackGameId ??= candidate;
        return group;
    }

    private static bool IsCanonicalGameId(string? value)
    {
        if (string.IsNullOrEmpty(value)
            || value.Length > MaxGameIdLength
            || !char.IsAsciiLetterOrDigit(value[0])
            || value.Contains("..", StringComparison.Ordinal)
            || value[^1] is ':' or '.')
        {
            return false;
        }
        return value.All(character =>
            char.IsAsciiLetterOrDigit(character) || character is '_' or '-' or ':' or '.');
    }

    private static string SafeText(string? value, string fallback, int maximumLength)
    {
        if (string.IsNullOrWhiteSpace(value))
            return fallback;
        var cleaned = new string(value.Where(character => !char.IsControl(character)).ToArray())
            .Trim();
        if (cleaned.Length == 0)
            return fallback;
        return cleaned.Length <= maximumLength ? cleaned : cleaned[..maximumLength].TrimEnd();
    }

    private static string? OptionalSafeText(string? value, int maximumLength)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var cleaned = new string(value.Where(character => !char.IsControl(character)).ToArray())
            .Trim();
        if (cleaned.Length == 0)
            return null;
        return cleaned.Length <= maximumLength ? cleaned : cleaned[..maximumLength].TrimEnd();
    }

    private enum ActionKinds
    {
        HostGame,
        StopSession,
    }

    private sealed record NetplayAction(
        ActionKinds Kind,
        string Revision,
        string? SessionId,
        string? GameId);

    private sealed record NetplayHostTarget(
        string GameId,
        string DisplayName,
        string HostItemId,
        string HostRevision);

    private sealed record NetplayModel(
        IReadOnlyList<SurfaceItem> Overview,
        IReadOnlyList<SurfaceItem> Games,
        IReadOnlyDictionary<string, NetplayAction> Actions,
        IReadOnlyList<NetplayHostTarget> HostTargets);

    private sealed record SessionRow(
        PartySessionRecord Record,
        string Status,
        bool Live);

    private sealed class NetplayGroup(string key)
    {
        public string Key { get; } = key;
        public bool HasAdapter { get; set; }
        public string? AdapterGameId { get; set; }
        public string? FallbackGameId { get; set; }
        public string GameId { get; set; } = key;
        public string DisplayName { get; set; } = key;
        public List<SessionRow> Sessions { get; } = [];
    }
}
