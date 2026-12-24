using System.IO.Compression;
using System.Text.Json;

namespace Re.Module.Netplay.Desktop;

/// <summary>Comparison rules for game ids shared between a party invite and an attached profile.
/// Only the optional launcher <c>eco:</c> namespace prefix is ignored; arbitrary namespaces stay
/// significant so two unrelated games never compare equal.</summary>
public static class PartyGameIds
{
    private const string OptionalPrefix = "eco:";

    /// <summary>Returns true when both values are non-blank and name the same game. A single
    /// optional leading <c>eco:</c> prefix is ignored on either side; nothing else is stripped.</summary>
    public static bool Equal(string? left, string? right)
    {
        var a = Normalize(left);
        var b = Normalize(right);
        return a.Length > 0 && b.Length > 0 && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Removes only an optional leading <c>eco:</c> prefix and trims surrounding
    /// whitespace. Other namespace prefixes are preserved verbatim.</summary>
    public static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;
        var trimmed = value.Trim();
        return trimmed.StartsWith(OptionalPrefix, StringComparison.OrdinalIgnoreCase)
            ? trimmed[OptionalPrefix.Length..].Trim()
            : trimmed;
    }
}

/// <summary>One decoded outer invitation envelope: the unchanged raw RLPARTY1 code plus an
/// opaque profile share code and an optional game hint for preview comparison.</summary>
public sealed record PartyEnvelope(string PartyCode, string ProfileCode, string? ProfileGameId);

internal sealed record EnvelopeDocument(
    int Version,
    string? Party,
    string? Profile,
    string? ProfileGameId);

/// <summary>The outer portable invitation envelope: <c>RLPARTYE1:</c> followed by
/// base64url(gzip(UTF-8 JSON)). The raw <c>RLPARTY1:</c> invite and the raw profile code each
/// remain valid on their own; the envelope only attaches an optional profile to an invite. It is
/// bounded like the invite codec and never carries remote URLs, file paths or extra authorities.</summary>
public static class PartyProfileEnvelope
{
    /// <summary>Distinct outer prefix, versioned independently from the raw invite codec.</summary>
    public const string Prefix = "RLPARTYE1:";

    /// <summary>Raw invite prefix that must remain untouched inside the envelope.</summary>
    public const string PartyPrefix = "RLPARTY1:";

    /// <summary>Upper bound matching the private surface exchange input limit (128 KiB chars)
    /// so a portable invitation can always be carried by the same transport without splitting.</summary>
    public const int MaxEnvelopeChars = 128 * 1024;
    public const int MaxDocumentBytes = 160 * 1024;
    public const int MaxPartyChars = 65_536;
    public const int MaxProfileChars = 65_536;
    public const int MaxGameHintChars = 128;

    private const int CurrentVersion = 1;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Wraps a raw party invite with an opaque profile share code and optional game
    /// hint. The raw party code is embedded unchanged. Throws when an input is out of bounds or
    /// the profile does not look like a self-contained code.</summary>
    public static string Pack(string partyCode, string profileCode, string? profileGameId = null)
    {
        ArgumentNullException.ThrowIfNull(partyCode);
        ArgumentNullException.ThrowIfNull(profileCode);
        if (partyCode.Length > MaxPartyChars + 2)
            throw new ArgumentException("The party invitation is too large.", nameof(partyCode));
        if (profileCode.Length > MaxProfileChars + 2)
            throw new ArgumentException(
                "The shared profile is too large to attach to an invitation code. Share it as a file instead.",
                nameof(profileCode));
        var party = partyCode.Trim();
        if (!ValidateParty(party, out var partyError))
            throw new ArgumentException(partyError, nameof(partyCode));
        var profile = profileCode.Trim();
        if (profile.Length > MaxProfileChars)
            throw new ArgumentException(
                "The shared profile is too large to attach to an invitation code. Share it as a file instead.",
                nameof(profileCode));
        if (!ValidateProfile(profile, out var profileError))
            throw new ArgumentException(profileError, nameof(profileCode));
        string? gameHint = null;
        if (!string.IsNullOrWhiteSpace(profileGameId))
        {
            gameHint = profileGameId.Trim();
            if (!ValidateGameHint(gameHint, out var hintError))
                throw new ArgumentException(hintError, nameof(profileGameId));
        }

        var document = new EnvelopeDocument(CurrentVersion, party, profile, gameHint);
        var json = JsonSerializer.SerializeToUtf8Bytes(document, Json);
        if (json.Length > MaxDocumentBytes)
            throw new ArgumentException(
                "The invitation envelope is too large to share as a code. Share the profile as a file instead.",
                nameof(profileCode));
        using var compressed = new MemoryStream();
        using (var gzip = new GZipStream(compressed, CompressionLevel.SmallestSize, leaveOpen: true))
            gzip.Write(json);
        var encoded = Prefix + Base64UrlEncode(compressed.ToArray());
        if (encoded.Length > MaxEnvelopeChars)
            throw new ArgumentException(
                "The invitation envelope is too large to share as a code. Share the profile as a file instead.",
                nameof(profileCode));
        return encoded;
    }

    /// <summary>Accepts either a raw <c>RLPARTY1:</c> invite or an outer <c>RLPARTYE1:</c>
    /// envelope. Returns the unchanged raw party code and, for an envelope, the bounded profile
    /// code and optional game hint. Never performs network or profile writes.</summary>
    public static bool TrySplit(
        string? code,
        out string partyCode,
        out PartyEnvelope? envelope,
        out string error)
    {
        partyCode = string.Empty;
        envelope = null;
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(code))
        {
            error = "Paste an invitation code to continue.";
            return false;
        }
        if (code.Length > MaxEnvelopeChars + 64)
        {
            error = "The invitation code is too large to handle here. Ask for the shared profile as a file instead.";
            return false;
        }
        var text = code.Trim();
        if (text.StartsWith(PartyPrefix, StringComparison.Ordinal))
        {
            if (!ValidateParty(text, out error))
                return false;
            partyCode = text;
            return true;
        }
        if (!text.StartsWith(Prefix, StringComparison.Ordinal))
        {
            error = "The invitation code is not recognized. Paste the RLPARTY1 code you received.";
            return false;
        }
        if (!TryUnpack(text, out envelope, out error) || envelope is null)
            return false;
        partyCode = envelope.PartyCode;
        return true;
    }

    /// <summary>Decodes and validates only the outer envelope structure and bounds. The raw
    /// party invite is still validated by the existing party validator when previewed.</summary>
    public static bool TryUnpack(string? code, out PartyEnvelope? envelope, out string error)
    {
        envelope = null;
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(code))
        {
            error = "The invitation envelope is empty.";
            return false;
        }
        if (code.Length > MaxEnvelopeChars + 64)
        {
            error = "The invitation code is too large to handle here. Ask for the shared profile as a file instead.";
            return false;
        }
        var text = code.Trim();
        if (!text.StartsWith(Prefix, StringComparison.Ordinal))
        {
            error = $"The invitation envelope must start with {Prefix}";
            return false;
        }
        if (text.Length > MaxEnvelopeChars)
        {
            error = "The invitation envelope is too large to handle here. Ask for the shared profile as a file instead.";
            return false;
        }

        byte[] bytes;
        try
        {
            bytes = Base64UrlDecode(text[Prefix.Length..]);
        }
        catch (FormatException)
        {
            error = "The invitation envelope is not valid base64url.";
            return false;
        }
        if (bytes.Length > MaxEnvelopeChars)
        {
            error = "The invitation envelope is too large.";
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
                    error = "The invitation envelope document is too large.";
                    return false;
                }
                output.Write(buffer, 0, read);
            }
            json = output.ToArray();
        }
        catch (InvalidDataException)
        {
            error = "The invitation envelope is not a valid compressed document.";
            return false;
        }

        EnvelopeDocument? document;
        try
        {
            document = JsonSerializer.Deserialize<EnvelopeDocument>(json, Json);
        }
        catch (JsonException)
        {
            error = "The invitation envelope is not valid JSON.";
            return false;
        }
        if (document is null)
        {
            error = "The invitation envelope is empty.";
            return false;
        }
        if (document.Version != CurrentVersion)
        {
            error = $"Unsupported invitation envelope version {document.Version}.";
            return false;
        }
        var party = document.Party?.Trim() ?? string.Empty;
        if (!ValidateParty(party, out error))
            return false;
        var profile = document.Profile?.Trim() ?? string.Empty;
        if (profile.Length > MaxProfileChars)
        {
            error = "The attached profile is too large for an invitation code. Ask for a shared file instead.";
            return false;
        }
        if (!ValidateProfile(profile, out error))
            return false;
        string? hint = null;
        if (!string.IsNullOrWhiteSpace(document.ProfileGameId))
        {
            hint = document.ProfileGameId.Trim();
            if (!ValidateGameHint(hint, out error))
                return false;
        }
        envelope = new PartyEnvelope(party, profile, hint);
        return true;
    }

    private static bool ValidateParty(string party, out string error)
    {
        error = string.Empty;
        if (party.Length <= PartyPrefix.Length
            || party.Length > MaxPartyChars
            || !party.StartsWith(PartyPrefix, StringComparison.Ordinal))
        {
            error = "The attached party invitation is not a valid RLPARTY1 code.";
            return false;
        }
        if (ContainsControlOrWhitespace(party))
        {
            error = "The attached party invitation contains invalid characters.";
            return false;
        }
        return true;
    }

    private static bool ValidateProfile(string profile, out string error)
    {
        error = string.Empty;
        if (profile.Length is 0 or > MaxProfileChars)
        {
            error = "The attached profile code is empty or too large.";
            return false;
        }
        if (ContainsControlOrWhitespace(profile))
        {
            error = "The attached profile code contains invalid characters.";
            return false;
        }
        // The profile is an opaque self-contained code, never a URL or filesystem path.
        if (profile.Contains("://", StringComparison.Ordinal)
            || profile.Contains('\\', StringComparison.Ordinal)
            || profile.StartsWith('/')
            || profile.StartsWith('~')
            || profile.StartsWith(".", StringComparison.Ordinal)
            || IsDrivePath(profile)
            || HasLinkScheme(profile))
        {
            error = "The attached profile must be a self-contained code, not a link or file path.";
            return false;
        }
        return true;
    }

    private static bool HasLinkScheme(string value) =>
        value.StartsWith("http:", StringComparison.OrdinalIgnoreCase)
        || value.StartsWith("https:", StringComparison.OrdinalIgnoreCase)
        || value.StartsWith("ftp:", StringComparison.OrdinalIgnoreCase)
        || value.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
        || value.StartsWith("smb:", StringComparison.OrdinalIgnoreCase)
        || value.StartsWith("ssh:", StringComparison.OrdinalIgnoreCase)
        || value.StartsWith("data:", StringComparison.OrdinalIgnoreCase);

    private static bool ValidateGameHint(string hint, out string error)
    {
        error = string.Empty;
        if (hint.Length > MaxGameHintChars || ContainsControlOrWhitespace(hint))
        {
            error = "The attached profile game id is invalid.";
            return false;
        }
        return true;
    }

    private static bool IsDrivePath(string value) =>
        value.Length >= 2 && char.IsAsciiLetter(value[0]) && value[1] == ':';

    private static bool ContainsControlOrWhitespace(string value)
    {
        foreach (var character in value)
        {
            if (char.IsControl(character) || char.IsWhiteSpace(character))
                return true;
        }
        return false;
    }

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
