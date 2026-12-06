using Re.Product;

namespace Re.Module.Discord;

/// <summary>One Rich Presence update. It is deliberately smaller than Discord's activity object:
/// the launcher publishes what it knows from the play ledger and never invents assets, buttons or
/// party secrets it has not configured.</summary>
internal sealed record DiscordActivity(
    string Details,
    string? State,
    long? StartedAtUnix,
    int ProcessId);

/// <summary>Maps a live play session to the generic activity fields. Game names come from the
/// session; no game-specific branch lives here.</summary>
internal static class DiscordActivityFactory
{
    internal const int MaximumFieldLength = 128;

    internal static DiscordActivity Create(PlaySession? session, int fallbackProcessId)
    {
        if (session is null)
            return new("In Rook", "Browsing the library", null, fallbackProcessId);

        var details = Truncate("Playing " + session.GameName);
        var state = string.IsNullOrWhiteSpace(session.InstanceName)
            ? "In game"
            : Truncate("Instance: " + session.InstanceName);
        return new(
            details,
            state,
            session.StartedAt.ToUnixTimeSeconds(),
            fallbackProcessId);
    }

    private static string Truncate(string value) =>
        value.Length <= MaximumFieldLength
            ? value
            : value[..(MaximumFieldLength - 1)] + "…";
}
