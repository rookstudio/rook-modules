using Re.Abi;
using Re.Module.Sdk;

namespace Re.Module.Discord;

internal static class DiscordDefaults
{
    /// <summary>The public Discord application id of Rook. It is not a secret, so a person does
    /// not have to paste it before turning presence on.</summary>
    internal const string ClientId = "1579237517352239224";

    internal const string GameMode = DiscordGameModes.Auto;
}

internal static class DiscordGameModes
{
    internal const string Auto = "auto";
    internal const string Rook = "rook";
    internal const string Native = "native";

    internal static bool TryNormalize(string? value, out string normalized)
    {
        normalized = value?.Trim().ToLowerInvariant() ?? Auto;
        return normalized is Auto or Rook or Native;
    }

    internal static bool IsKnown(string? value) =>
        TryNormalize(value, out _);
}

/// <summary>Persisted opt-in. The client id is a public Discord application id, not a secret; the
/// component exists so a one-shot command can configure the daemon without relaunching it.</summary>
[Component(DiscordSettingsRecord.Kind, 1)]
internal sealed record DiscordSettingsRecord(
    bool Enabled,
    string? ClientId,
    bool JoinEnabled = false)
{
    internal const string Kind = "discord.settings";
}

/// <summary>Per-game overrides for the game-activity policy. An absent entry means the global
/// default; a present entry wins for that game id.</summary>
[Component(DiscordGameModesRecord.Kind, 1)]
internal sealed record DiscordGameModesRecord(Dictionary<string, string> Modes)
{
    internal const string Kind = "discord.games";
}

/// <summary>The last observation made by the daemon. A one-shot `rl discord status` reads this
/// instead of opening a second Rich Presence connection.</summary>
[Component(DiscordStateRecord.Kind, 1)]
internal sealed record DiscordStateRecord(
    bool Enabled,
    bool Connected,
    string? ClientId,
    string? Endpoint,
    string? Details,
    string? State,
    DateTimeOffset UpdatedAt,
    string? Error,
    string? GameId = null,
    string? GameMode = null)
{
    internal const string Kind = "discord.state";
}

internal sealed record DiscordSettings(
    bool Enabled,
    string? ClientId,
    string DefaultGameMode,
    bool JoinEnabled = false);

/// <summary>A join invitation Discord delivered while the launcher was publishing presence. It is
/// stored until a person explicitly accepts it; the presence loop never joins on its own.</summary>
[Component(DiscordPendingJoinRecord.Kind, 1)]
internal sealed record DiscordPendingJoinRecord(
    string? Code,
    string? GameId,
    DateTimeOffset ReceivedAt,
    string? Error)
{
    internal const string Kind = "discord.pending-join";
}

internal sealed class DiscordSettingsStore(IStore store, ModuleOptions options)
{
    private static readonly EntityRef Entity = new(DiscordSettingsRecord.Kind, "default");

    internal async Task<DiscordSettings> ReadAsync(CancellationToken ct)
    {
        var record = await store.GetAsync<DiscordSettingsRecord>(Entity, ct).ConfigureAwait(false);
        if (!TryNormalizeClientId(record?.ClientId, out var storedId))
            storedId = null;

        var environmentId = options.Setting("RL_DISCORD_CLIENT_ID")
            ?? options.Setting("RELIB_DISCORD_CLIENT_ID");
        if (!TryNormalizeClientId(environmentId, out var envId))
            envId = null;

        var clientId = storedId ?? envId ?? DiscordDefaults.ClientId;
        var enabled = record?.Enabled ?? false;
        if (TryParseEnabled(options.Setting("RL_DISCORD_ENABLED")) is { } overridden)
            enabled = overridden;

        var gameMode = DiscordGameModes.TryNormalize(
            options.Setting("RL_DISCORD_GAME_ACTIVITY"), out var normalizedMode)
            ? normalizedMode
            : DiscordDefaults.GameMode;
        var joinEnabled = TryParseEnabled(options.Setting("RL_DISCORD_JOIN"))
            ?? record?.JoinEnabled
            ?? false;

        return new DiscordSettings(enabled, clientId, gameMode, joinEnabled);
    }

    internal Task WriteAsync(bool enabled, string? clientId, CancellationToken ct) =>
        WriteAsync(enabled, clientId, false, ct);

    internal async Task WriteAsync(
        bool enabled,
        string? clientId,
        bool joinEnabled,
        CancellationToken ct)
    {
        if (!TryNormalizeClientId(clientId, out var normalized))
            throw new ArgumentException("The Discord client id is not valid.", nameof(clientId));
        await store.SetAsync(
                Entity, new DiscordSettingsRecord(enabled, normalized, joinEnabled), ct)
            .ConfigureAwait(false);
    }

    internal static bool TryNormalizeClientId(string? value, out string? normalized)
    {
        normalized = null;
        if (string.IsNullOrWhiteSpace(value))
            return true;
        var trimmed = value.Trim();
        if (trimmed.Length is < 15 or > 22 || !trimmed.All(char.IsAsciiDigit))
            return false;
        normalized = trimmed;
        return true;
    }

    private static bool? TryParseEnabled(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        return value.Trim().ToLowerInvariant() switch
        {
            "1" or "true" or "yes" or "on" => true,
            "0" or "false" or "no" or "off" => false,
            _ => null,
        };
    }
}

internal sealed class DiscordGameModeStore(IStore store)
{
    private static readonly EntityRef Entity = new(DiscordGameModesRecord.Kind, "default");

    internal async Task<Dictionary<string, string>> ReadAsync(CancellationToken ct)
    {
        var record = await store.GetAsync<DiscordGameModesRecord>(Entity, ct)
            .ConfigureAwait(false);
        var modes = new Dictionary<string, string>(StringComparer.Ordinal);
        if (record is null)
            return modes;
        foreach (var (gameId, mode) in record.Modes)
        {
            if (!string.IsNullOrWhiteSpace(gameId)
                && DiscordGameModes.TryNormalize(mode, out var normalized))
            {
                modes[gameId.Trim()] = normalized;
            }
        }

        return modes;
    }

    internal async Task WriteAsync(string gameId, string? mode, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameId);
        gameId = gameId.Trim();
        var modes = await ReadAsync(ct).ConfigureAwait(false);
        if (mode is null)
            modes.Remove(gameId);
        else
            modes[gameId] = DiscordGameModes.TryNormalize(mode, out var normalized)
                ? normalized
                : throw new ArgumentException("The Discord game mode is not known.", nameof(mode));
        await store.SetAsync(Entity, new DiscordGameModesRecord(modes), ct)
            .ConfigureAwait(false);
    }
}

internal sealed class DiscordPendingJoinStore(IStore store)
{
    private static readonly EntityRef Entity =
        new(DiscordPendingJoinRecord.Kind, "default");

    internal Task<DiscordPendingJoinRecord?> ReadAsync(CancellationToken ct) =>
        store.GetAsync<DiscordPendingJoinRecord>(Entity, ct);

    internal Task WriteAsync(DiscordPendingJoinRecord record, CancellationToken ct) =>
        store.SetAsync(Entity, record, ct);

    internal Task ClearAsync(CancellationToken ct) =>
        store.DeleteAsync<DiscordPendingJoinRecord>(Entity, ct);
}

internal sealed class DiscordStateStore(IStore store)
{
    private static readonly EntityRef Entity = new(DiscordStateRecord.Kind, "default");

    internal Task<DiscordStateRecord?> ReadAsync(CancellationToken ct) =>
        store.GetAsync<DiscordStateRecord>(Entity, ct);

    internal Task WriteAsync(DiscordStateRecord state, CancellationToken ct) =>
        store.SetAsync(Entity, state, ct);
}
