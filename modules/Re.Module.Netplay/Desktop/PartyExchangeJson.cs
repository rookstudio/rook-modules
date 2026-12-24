using System.Globalization;
using System.Text.Json;

namespace Re.Module.Netplay.Desktop;

internal sealed record PartyInvitePreview(
    string SessionId,
    string GameId,
    string? GameName,
    string? HostName,
    int? Port,
    int? UdpPort,
    string? Protocol,
    string? ExpiresAt);

internal sealed record PartySessionInfo(
    string SessionId,
    string GameId,
    string Role,
    string State,
    bool Live,
    int? Players,
    int? LatencyMs,
    string? Address,
    int? Port,
    int? UdpPort,
    string? StopItemId,
    string? HostName,
    string? ExpiresAt);

internal sealed record PartyGameInfo(string GameId, string DisplayName, string? HostItemId);

/// <summary>Parses the bounded JSON payloads returned by the netplay surface exchange. Output is
/// untrusted display data: every field is length checked and stripped of control characters;
/// invite codes, tokens and endpoint tickets are never part of these payloads.</summary>
internal static class PartyExchangeJson
{
    private const int MaxOutputChars = 256 * 1024;
    private const int MaxSessions = 64;
    private const int MaxIdLength = 128;
    private const int MaxTextLength = 256;

    public static bool TryParsePreview(
        string? output,
        out PartyInvitePreview preview,
        out string error)
    {
        preview = null!;
        error = string.Empty;
        if (!TryRoot(output, out var document))
        {
            error = "The invitation preview was not readable.";
            return false;
        }
        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "The invitation preview was not readable.";
                return false;
            }
            if (TryProperty(root, "preview", out var nested))
            {
                if (nested.ValueKind != JsonValueKind.Object)
                {
                    error = "The invitation preview was not readable.";
                    return false;
                }
                root = nested;
            }
            var gameId = ReadToken(root, "gameId", 128);
            if (gameId.Length == 0)
            {
                error = "The invitation has no valid game id.";
                return false;
            }
            preview = new PartyInvitePreview(
                ReadToken(root, "sessionId", 64),
                gameId,
                ReadText(root, "gameName", 128),
                ReadText(root, "hostName", 128),
                ReadInt(root, "port", 1, 65535),
                ReadInt(root, "udpPort", 1, 65535),
                ReadText(root, "protocol", 16),
                ReadText(root, "expiresAt", 64));
            return true;
        }
    }

    public static IReadOnlyList<PartySessionInfo> ParseSessions(string? output)
    {
        if (!TryRoot(output, out var document))
            return [];
        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object && TryProperty(root, "sessions", out var nested))
                root = nested;
            if (root.ValueKind != JsonValueKind.Array)
                return [];
            var rows = new List<PartySessionInfo>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in root.EnumerateArray())
            {
                if (rows.Count >= MaxSessions)
                    break;
                if (item.ValueKind != JsonValueKind.Object)
                    continue;
                var sessionId = ReadToken(item, "sessionId", 64);
                if (sessionId.Length == 0 || !seen.Add(sessionId))
                    continue;
                var state = ReadToken(item, "state", 32);
                if (state.Length == 0)
                    state = ReadToken(item, "status", 32);
                state = state.ToLowerInvariant();
                if (state.Length == 0)
                    state = "unknown";
                var live = ReadBool(item, "live") ?? string.Equals(state, "running", StringComparison.Ordinal);
                var gameId = ReadToken(item, "gameId", 128);
                var role = ReadToken(item, "role", 16).ToLowerInvariant();
                rows.Add(new PartySessionInfo(
                    sessionId,
                    gameId,
                    role,
                    state,
                    live,
                    ReadCount(item, "players"),
                    ReadInt(item, "latencyMs", 0, 600_000) ?? ReadInt(item, "latency", 0, 600_000),
                    ReadText(item, "address", MaxTextLength),
                    ReadInt(item, "port", 1, 65535),
                    ReadInt(item, "udpPort", 1, 65535),
                    ReadToken(item, "stopItemId", MaxIdLength),
                    ReadText(item, "hostName", 128),
                    ReadText(item, "expiresAt", 64)));
            }
            return rows;
        }
    }

    public static IReadOnlyList<PartyGameInfo> ParseGames(string? output)
    {
        if (!TryRoot(output, out var document))
            return [];
        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object && TryProperty(root, "games", out var nested))
                root = nested;
            if (root.ValueKind != JsonValueKind.Array)
                return [];
            var rows = new List<PartyGameInfo>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in root.EnumerateArray())
            {
                if (rows.Count >= MaxSessions)
                    break;
                if (item.ValueKind != JsonValueKind.Object)
                    continue;
                var gameId = ReadToken(item, "gameId", 128);
                if (gameId.Length == 0 || !seen.Add(PartyGameIds.Normalize(gameId)))
                    continue;
                var displayName = ReadText(item, "displayName", 128) ?? string.Empty;
                rows.Add(new PartyGameInfo(gameId, displayName, ReadToken(item, "hostItemId", MaxIdLength) is { Length: > 0 } hostId ? hostId : null));
            }
            return rows;
        }
    }

    private static bool TryRoot(string? output, out JsonDocument document)
    {
        document = null!;
        if (string.IsNullOrWhiteSpace(output) || output.Length > MaxOutputChars)
            return false;
        try
        {
            document = JsonDocument.Parse(output, new JsonDocumentOptions { MaxDepth = 16 });
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryProperty(JsonElement obj, string name, out JsonElement value)
    {
        foreach (var property in obj.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private static string ReadToken(JsonElement obj, string name, int maxLength)
    {
        if (!TryProperty(obj, name, out var property) || property.ValueKind != JsonValueKind.String)
            return string.Empty;
        var text = property.GetString();
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;
        var value = text.Trim();
        if (value.Length > maxLength || ContainsControl(value))
            return string.Empty;
        return value;
    }

    private static string? ReadText(JsonElement obj, string name, int maxLength)
    {
        var value = ReadToken(obj, name, maxLength);
        return value.Length == 0 ? null : value;
    }

    private static int? ReadInt(JsonElement obj, string name, int minimum, int maximum)
    {
        if (!TryProperty(obj, name, out var property))
            return null;
        var value = 0;
        if (property.ValueKind == JsonValueKind.Number)
        {
            if (!property.TryGetInt32(out value))
                return null;
        }
        else if (property.ValueKind == JsonValueKind.String
            && int.TryParse(property.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
        {
            value = parsed;
        }
        else
        {
            return null;
        }
        return value >= minimum && value <= maximum ? value : null;
    }

    private static bool? ReadBool(JsonElement obj, string name)
    {
        if (!TryProperty(obj, name, out var property))
            return null;
        return property.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null,
        };
    }

    private static int? ReadCount(JsonElement obj, string name)
    {
        if (!TryProperty(obj, name, out var property))
            return null;
        if (property.ValueKind == JsonValueKind.Number
            && property.TryGetInt32(out var count) && count is >= 0 and <= 10_000)
        {
            return count;
        }
        if (property.ValueKind == JsonValueKind.Array)
            return Math.Min(property.GetArrayLength(), 10_000);
        if (property.ValueKind == JsonValueKind.Object
            && TryProperty(property, "count", out var inner)
            && inner.ValueKind == JsonValueKind.Number
            && inner.TryGetInt32(out var nested) && nested is >= 0 and <= 10_000)
        {
            return nested;
        }
        return null;
    }

    private static bool ContainsControl(string value)
    {
        foreach (var character in value)
        {
            if (char.IsControl(character))
                return true;
        }
        return false;
    }
}
