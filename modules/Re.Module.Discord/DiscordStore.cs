using Re.Abi;
using Re.Module.Sdk;

namespace Re.Module.Discord;

/// <summary>Persisted opt-in. The client id is a public Discord application id, not a secret; the
/// component exists so a one-shot command can configure the daemon without relaunching it.</summary>
[Component(DiscordSettingsRecord.Kind, 1)]
internal sealed record DiscordSettingsRecord(bool Enabled, string? ClientId)
{
    internal const string Kind = "discord.settings";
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
    string? Error)
{
    internal const string Kind = "discord.state";
}

internal sealed record DiscordSettings(bool Enabled, string? ClientId);

internal sealed class DiscordSettingsStore(IStore store, ModuleOptions options)
{
    private static readonly EntityRef Entity = new(DiscordSettingsRecord.Kind, "default");

    internal async Task<DiscordSettings> ReadAsync(CancellationToken ct)
    {
        var record = await store.GetAsync<DiscordSettingsRecord>(Entity, ct).ConfigureAwait(false);
        var configured = record?.ClientId;
        if (!TryNormalizeClientId(configured, out var storedId))
            storedId = null;

        var environmentId = options.Setting("RL_DISCORD_CLIENT_ID")
            ?? options.Setting("RELIB_DISCORD_CLIENT_ID");
        if (!TryNormalizeClientId(environmentId, out var envId))
            envId = null;

        var clientId = storedId ?? envId;
        var enabled = record?.Enabled ?? (clientId is not null);
        if (TryParseEnabled(options.Setting("RL_DISCORD_ENABLED")) is { } overridden)
            enabled = overridden;

        return new DiscordSettings(enabled && clientId is not null, clientId);
    }

    internal async Task WriteAsync(bool enabled, string? clientId, CancellationToken ct)
    {
        if (!TryNormalizeClientId(clientId, out var normalized))
            throw new ArgumentException("The Discord client id is not valid.", nameof(clientId));
        if (enabled && normalized is null)
            throw new ArgumentException("Enabling Discord presence needs a client id.", nameof(clientId));
        await store.SetAsync(Entity, new DiscordSettingsRecord(enabled, normalized), ct)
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

internal sealed class DiscordStateStore(IStore store)
{
    private static readonly EntityRef Entity = new(DiscordStateRecord.Kind, "default");

    internal Task<DiscordStateRecord?> ReadAsync(CancellationToken ct) =>
        store.GetAsync<DiscordStateRecord>(Entity, ct);

    internal Task WriteAsync(DiscordStateRecord state, CancellationToken ct) =>
        store.SetAsync(Entity, state, ct);
}
