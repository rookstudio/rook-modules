using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Re.Module.Netplay;

/// <summary>One self-contained netplay invite. The code is a discovery hint and a session
/// capability for the foreground tunnel; it carries no account credential.</summary>
internal sealed record PartyInvite(
    int Version,
    string SessionId,
    string GameId,
    int Port,
    string EndpointTicket,
    string Token,
    DateTimeOffset ExpiresAt,
    string Transport = "iroh",
    string? HostName = null,
    int? UdpPort = null,
    string Protocol = "tcp",
    IReadOnlyList<string>? Relays = null);

/// <summary>The `RLPARTY1:` envelope: base64url(gzip(JSON)). It is deliberately small and
/// bounded; a code is pasted into a chat, not stored as a profile.</summary>
internal static class PartyCodec
{
    internal const string Prefix = "RLPARTY1:";
    internal const string ExpiredError = "the invite has expired";
    internal const int MaxCodeChars = 64 * 1024;
    internal const int MaxDocumentBytes = 16 * 1024;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static string Encode(PartyInvite invite)
    {
        ArgumentNullException.ThrowIfNull(invite);
        var json = JsonSerializer.SerializeToUtf8Bytes(invite, Json);
        using var compressed = new MemoryStream();
        using (var gzip = new GZipStream(compressed, CompressionLevel.SmallestSize, leaveOpen: true))
            gzip.Write(json);
        return Prefix + Base64UrlEncode(compressed.ToArray());
    }

    internal static bool TryDecode(
        string? code,
        DateTimeOffset now,
        out PartyInvite invite,
        out string error)
    {
        invite = null!;
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(code))
        {
            error = "the invite code is empty";
            return false;
        }
        var text = code.Trim();
        if (!text.StartsWith(Prefix, StringComparison.Ordinal))
        {
            error = $"the invite code must start with {Prefix}";
            return false;
        }
        if (text.Length > MaxCodeChars)
        {
            error = "the invite code is too large";
            return false;
        }

        byte[] bytes;
        try
        {
            bytes = Base64UrlDecode(text[Prefix.Length..]);
        }
        catch (FormatException)
        {
            error = "the invite code is not valid base64url";
            return false;
        }
        if (bytes.Length > MaxCodeChars)
        {
            error = "the invite code is too large";
            return false;
        }

        byte[] json;
        try
        {
            using var input = new MemoryStream(bytes);
            using var gzip = new GZipStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            var buffer = new byte[4096];
            var total = 0;
            while (true)
            {
                var read = gzip.Read(buffer, 0, buffer.Length);
                if (read == 0)
                    break;
                total += read;
                if (total > MaxDocumentBytes)
                {
                    error = "the invite document is too large";
                    return false;
                }
                output.Write(buffer, 0, read);
            }
            json = output.ToArray();
        }
        catch (InvalidDataException)
        {
            error = "the invite code is not a valid compressed document";
            return false;
        }

        PartyInvite? decoded;
        try
        {
            decoded = JsonSerializer.Deserialize<PartyInvite>(json, Json);
        }
        catch (JsonException)
        {
            error = "the invite document is not valid JSON";
            return false;
        }
        if (decoded is null)
        {
            error = "the invite document is empty";
            return false;
        }
        if (!Validate(decoded, now, out error))
            return false;
        invite = decoded;
        return true;
    }

    internal static bool Validate(PartyInvite invite, DateTimeOffset now, out string error)
    {
        error = string.Empty;
        if (invite.Version is not (1 or 2))
        {
            error = $"unsupported invite version {invite.Version}";
            return false;
        }
        if (string.IsNullOrWhiteSpace(invite.SessionId)
            || invite.SessionId.Length is < 8 or > 64
            || ContainsControl(invite.SessionId))
        {
            error = "the invite has no valid session id";
            return false;
        }
        if (string.IsNullOrWhiteSpace(invite.GameId)
            || invite.GameId.Length > 64
            || ContainsControl(invite.GameId))
        {
            error = "the invite has no valid game id";
            return false;
        }
        if (invite.Port is < 1 or > 65535)
        {
            error = "the invite has no valid game port";
            return false;
        }
        if (invite.Version == 1
            && (!string.Equals(invite.Protocol, "tcp", StringComparison.Ordinal)
                || invite.UdpPort is not null))
        {
            error = "a version 1 invite carries only TCP";
            return false;
        }
        if (invite.Version == 2)
        {
            if (invite.Protocol is not ("tcp" or "udp" or "tcp+udp"))
            {
                error = $"unsupported invite protocol '{invite.Protocol}'";
                return false;
            }
            if (invite.Protocol.Contains("udp", StringComparison.Ordinal))
            {
                if (invite.UdpPort is not (>= 1 and <= 65535))
                {
                    error = "the invite has no valid UDP port";
                    return false;
                }
            }
            else if (invite.UdpPort is not null)
            {
                error = "a TCP invite must not carry a UDP port";
                return false;
            }
        }
        if (string.IsNullOrWhiteSpace(invite.EndpointTicket)
            || !invite.EndpointTicket.StartsWith("endpoint", StringComparison.Ordinal)
            || invite.EndpointTicket.Length is < 32 or > 2048)
        {
            error = "the invite has no valid iroh endpoint ticket";
            return false;
        }
        if (string.IsNullOrWhiteSpace(invite.Token) || invite.Token.Length is < 16 or > 256)
        {
            error = "the invite has no valid session token";
            return false;
        }
        if (!string.Equals(invite.Transport, "iroh", StringComparison.Ordinal))
        {
            error = $"unsupported transport '{invite.Transport}'";
            return false;
        }
        if (invite.ExpiresAt <= now)
        {
            error = ExpiredError;
            return false;
        }
        if (invite.Relays is { } relays)
        {
            if (relays.Count > NetplayRelays.MaxRelays)
            {
                error = $"the invite carries more than {NetplayRelays.MaxRelays} relay hints";
                return false;
            }
            foreach (var relay in relays)
            {
                if (!NetplayRelays.TryValidateUrl(relay, out error))
                    return false;
            }
        }
        return true;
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

    internal static string NewToken() =>
        Base64UrlEncode(RandomNumberGenerator.GetBytes(32));

    internal static string NewSessionId() =>
        Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');

    private static byte[] Base64UrlDecode(string value)
    {
        var padded = value.Replace('-', '+').Replace('_', '/');
        padded = padded.PadRight(padded.Length + ((4 - (padded.Length % 4)) % 4), '=');
        return Convert.FromBase64String(padded);
    }
}
