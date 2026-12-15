using Re.Product;

namespace Re.Module.Discord;

/// <summary>One Rich Presence update. It is deliberately smaller than Discord's activity object:
/// the launcher publishes what it knows from the play ledger and never invents assets, buttons or
/// party secrets it has not configured.</summary>
internal sealed record DiscordActivity(
    string Details,
    string? State,
    long? StartedAtUnix,
    int ProcessId,
    string? PartyId = null,
    int? PartySize = null,
    int? PartyMax = null,
    string? JoinSecret = null);

/// <summary>Maps a live play session to the generic activity fields. Game names come from the
/// session; no game-specific branch lives here.</summary>
internal static class DiscordActivityFactory
{
    internal const int MaximumFieldLength = 128;

    internal static DiscordActivity Create(
        PlaySession? session,
        int fallbackProcessId,
        ActivePartyInvite? invite = null)
    {
        if (session is null)
            return new("In Rook", "Browsing the library", null, fallbackProcessId);

        var details = Truncate("Playing " + session.GameName);
        var state = string.IsNullOrWhiteSpace(session.InstanceName)
            ? "In game"
            : Truncate("Instance: " + session.InstanceName);
        var publish = invite is not null
            && GameIdsMatch(invite.GameId, session.GameId)
            && invite.ExpiresAt > DateTimeOffset.UtcNow;
        return new(
            details,
            state,
            session.StartedAt.ToUnixTimeSeconds(),
            fallbackProcessId,
            publish ? invite!.SessionId : null,
            publish && invite!.PartySize is > 0 && invite.PartyMax is > 0
                ? invite.PartySize
                : null,
            publish && invite!.PartySize is > 0 && invite.PartyMax is > 0
                ? invite.PartyMax
                : null,
            publish ? invite!.Code : null);
    }

    /// <summary>Matches game ids with the shared alias rules: exact id first, then the documented
    /// short/qualified alias.</summary>
    internal static bool GameIdsMatch(string? left, string? right) =>
        Re.Product.GameIdAliases.Matches(left, right);

    private static string Truncate(string value) =>
        value.Length <= MaximumFieldLength
            ? value
            : value[..(MaximumFieldLength - 1)] + "…";
}
