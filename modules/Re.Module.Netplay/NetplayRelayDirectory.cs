using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Re.Platform;

namespace Re.Module.Netplay;

/// <summary>One relay listed by a signed community directory. <see cref="Region"/> and
/// <see cref="Contact"/> are optional display/routing hints, not capabilities.</summary>
internal sealed record NetplayRelayEntry(string Url, string? Region = null, string? Contact = null);

/// <summary>Loads and verifies a signed community relay directory. A configured directory is
/// a trust assertion: a missing file, a malformed document, an expired window, or a signature
/// that does not verify against the configured P-256 key is a refusal, never a silent fallback.
/// Only an explicit development opt-in accepts an unsigned file.</summary>
internal static class NetplayRelayDirectory
{
    internal const string Kind = "rook-relay-directory";
    internal const int SchemaVersion = 1;
    internal const int MaxRelays = 16;
    internal const int MaxLabelLength = 64;
    internal const int MaxFileBytes = 64 * 1024;
    internal const string SignatureAlgorithm = "ES256";
    internal const string EnvironmentVariable = "ROOK_NET_RELAY_DIRECTORY";
    internal const string KeyEnvironmentVariable = "ROOK_NET_RELAY_DIRECTORY_KEY";
    internal const string AllowUnsignedEnvironmentVariable =
        "ROOK_NET_ALLOW_UNSIGNED_RELAY_DIRECTORY";

    /// <summary>The official registry public key, used when a directory is configured without a
    /// key override. The registry release signs the relay directory with this key by default, so
    /// a published directory verifies without shipping a private key or a second anchor.</summary>
    internal const string OfficialRegistryPublicKeyPem = """
        -----BEGIN PUBLIC KEY-----
        MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEOREB4qhCUpIN77g7TKSgVrFtO9Va
        wD+UyBij9KOHYslH81Y4lnCaf/L2iFlae0aI+xr/ipOiyFoqILIQB4NNZw==
        -----END PUBLIC KEY-----
        """;

    /// <summary>Reads <paramref name="path"/> and returns its relays in file order. The document
    /// is refused unless it is well formed, unexpired, within the size/entry bounds, and either
    /// signed by <paramref name="keyText"/> or accepted by <paramref name="allowUnsigned"/>.
    /// Neither the signature nor the key material is ever echoed in <paramref name="error"/>.</summary>
    internal static bool TryLoad(
        string path,
        string? keyText,
        bool allowUnsigned,
        DateTimeOffset now,
        out IReadOnlyList<NetplayRelayEntry> relays,
        out string error)
    {
        relays = [];
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(path))
        {
            error = "No netplay relay directory file is configured.";
            return false;
        }

        byte[] bytes;
        try
        {
            var file = new FileInfo(path.Trim());
            if (!file.Exists)
            {
                error = "The configured netplay relay directory file does not exist.";
                return false;
            }
            if (file.Length is <= 0 or > MaxFileBytes)
            {
                error = $"The netplay relay directory must be between 1 and {MaxFileBytes} bytes.";
                return false;
            }
            bytes = File.ReadAllBytes(file.FullName);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            error = "The configured netplay relay directory file could not be read.";
            return false;
        }

        return TryParse(bytes, keyText, allowUnsigned, now, out relays, out error);
    }

    /// <summary>Verifies relay-directory bytes already read from a file or a fetched response.
    /// Used by the file loader and the registry URL fetcher so both apply the same trust rules.</summary>
    internal static bool TryParse(
        byte[] bytes,
        string? keyText,
        bool allowUnsigned,
        DateTimeOffset now,
        out IReadOnlyList<NetplayRelayEntry> relays,
        out string error)
    {
        relays = [];
        error = string.Empty;
        if (bytes is null || bytes.Length is <= 0 or > MaxFileBytes)
        {
            error = $"The netplay relay directory must be between 1 and {MaxFileBytes} bytes.";
            return false;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(bytes);
        }
        catch (JsonException)
        {
            error = "The netplay relay directory is not valid JSON.";
            return false;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "The netplay relay directory must be a JSON object.";
                return false;
            }
            if (!TryReadString(root, "kind", out var kind) || kind != Kind)
            {
                error = $"The netplay relay directory kind must be '{Kind}'.";
                return false;
            }
            if (!root.TryGetProperty("schemaVersion", out var schema)
                || schema.ValueKind != JsonValueKind.Number
                || !schema.TryGetInt32(out var schemaVersion)
                || schemaVersion != SchemaVersion)
            {
                error = $"The netplay relay directory schemaVersion must be {SchemaVersion}.";
                return false;
            }
            if (!TryReadTimestamp(root, "issuedAt", out var issuedAt, out error))
                return false;
            if (!TryReadTimestamp(root, "expiresAt", out var expiresAt, out error))
                return false;
            if (expiresAt <= issuedAt)
            {
                error = "The netplay relay directory expiresAt must be after issuedAt.";
                return false;
            }
            if (expiresAt <= now)
            {
                error = "The netplay relay directory has expired.";
                return false;
            }
            if (!TryReadString(root, "signatureAlgorithm", out var algorithm)
                || algorithm != SignatureAlgorithm)
            {
                error = $"The netplay relay directory signatureAlgorithm must be "
                    + $"'{SignatureAlgorithm}'.";
                return false;
            }
            if (!TryReadRelays(root, out var entries, out error))
                return false;

            var hasSignature = root.TryGetProperty("signature", out var signatureElement);
            if (!hasSignature)
            {
                if (!allowUnsigned)
                {
                    error = "The netplay relay directory is not signed. Set "
                        + $"{AllowUnsignedEnvironmentVariable}=1 only for local development.";
                    return false;
                }
                relays = entries;
                return true;
            }
            if (signatureElement.ValueKind != JsonValueKind.String
                || !NetplayRelaySigning.TryDecodeSignature(
                    signatureElement.GetString(), out var signature))
            {
                error = "The netplay relay directory signature is not a valid ES256 signature.";
                return false;
            }
            if (string.IsNullOrWhiteSpace(keyText))
            {
                error = "The netplay relay directory is signed but no trusted key is configured "
                    + $"({KeyEnvironmentVariable} names a PEM file or inline public key).";
                return false;
            }

            using var key = NetplayRelaySigning.LoadKey(keyText, "relay directory", out error);
            if (key is null)
                return false;
            var canonical = CanonicalBytes(issuedAt, expiresAt, entries);
            if (!key.VerifyData(
                    canonical,
                    signature,
                    HashAlgorithmName.SHA256,
                    DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            {
                error = "The netplay relay directory signature does not verify against the "
                    + "trusted key.";
                return false;
            }
            relays = entries;
            return true;
        }
    }

    /// <summary>The exact bytes an ES256 signature covers, documented in the module README:
    /// the kind, schema version, normalized UTC timestamps, then each relay's url/region/contact
    /// in file order, newline separated and UTF-8 encoded. Relay order and every field are bound.
    /// </summary>
    internal static byte[] CanonicalBytes(
        DateTimeOffset issuedAt,
        DateTimeOffset expiresAt,
        IReadOnlyList<NetplayRelayEntry> relays)
    {
        var text = new StringBuilder();
        text.Append(Kind).Append('\n');
        text.Append("schemaVersion=")
            .Append(SchemaVersion.ToString(CultureInfo.InvariantCulture))
            .Append('\n');
        text.Append("issuedAt=").Append(FormatTimestamp(issuedAt)).Append('\n');
        text.Append("expiresAt=").Append(FormatTimestamp(expiresAt)).Append('\n');
        foreach (var relay in relays)
        {
            text.Append("relay=").Append(relay.Url).Append('\n');
            text.Append("region=").Append(relay.Region ?? string.Empty).Append('\n');
            text.Append("contact=").Append(relay.Contact ?? string.Empty).Append('\n');
        }
        return Encoding.UTF8.GetBytes(text.ToString());
    }

    private static string FormatTimestamp(DateTimeOffset value) =>
        value.ToUniversalTime().UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    private static bool TryReadString(JsonElement root, string name, out string value)
    {
        value = string.Empty;
        if (!root.TryGetProperty(name, out var element) || element.ValueKind != JsonValueKind.String)
            return false;
        value = element.GetString() ?? string.Empty;
        return true;
    }

    private static bool TryReadTimestamp(
        JsonElement root,
        string name,
        out DateTimeOffset value,
        out string error)
    {
        value = default;
        error = string.Empty;
        if (!root.TryGetProperty(name, out var element)
            || element.ValueKind != JsonValueKind.String
            || !DateTimeOffset.TryParse(
                element.GetString(),
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out value))
        {
            error = $"The netplay relay directory has no valid '{name}' ISO-8601 timestamp.";
            return false;
        }
        return true;
    }

    private static bool TryReadRelays(
        JsonElement root,
        out IReadOnlyList<NetplayRelayEntry> relays,
        out string error)
    {
        relays = [];
        error = string.Empty;
        if (!root.TryGetProperty("relays", out var array) || array.ValueKind != JsonValueKind.Array)
        {
            error = "The netplay relay directory has no relays array.";
            return false;
        }
        if (array.GetArrayLength() > MaxRelays)
        {
            error = $"A netplay relay directory carries at most {MaxRelays} relays.";
            return false;
        }

        var entries = new List<NetplayRelayEntry>(array.GetArrayLength());
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object
                || !TryReadString(item, "url", out var rawUrl))
            {
                error = "Every netplay relay directory entry needs a string url.";
                return false;
            }
            var url = rawUrl.Trim();
            if (!NetplayRelays.TryValidateUrl(url, out error))
                return false;
            foreach (var character in url)
            {
                if (char.IsControl(character))
                {
                    error = "A netplay relay URL must not contain control characters.";
                    return false;
                }
            }
            if (!TryReadLabel(item, "region", out var region, out error)
                || !TryReadLabel(item, "contact", out var contact, out error))
            {
                return false;
            }
            entries.Add(new NetplayRelayEntry(url, region, contact));
        }
        relays = entries;
        return true;
    }

    private static bool TryReadLabel(
        JsonElement relay,
        string name,
        out string? value,
        out string error)
    {
        value = null;
        error = string.Empty;
        if (!relay.TryGetProperty(name, out var element))
            return true;
        if (element.ValueKind != JsonValueKind.String)
        {
            error = $"A netplay relay '{name}' must be a string when present.";
            return false;
        }
        var text = element.GetString() ?? string.Empty;
        if (text.Length > MaxLabelLength)
        {
            error = $"A netplay relay '{name}' is longer than {MaxLabelLength} characters.";
            return false;
        }
        foreach (var character in text)
        {
            if (char.IsControl(character))
            {
                error = $"A netplay relay '{name}' must not contain control characters.";
                return false;
            }
        }
        value = text.Length == 0 ? null : text;
        return true;
    }
}

/// <summary>Shared ES256 signature and P-256 key handling for signed relay documents. Error text
/// names the document kind so a refusal is attributable without echoing key material.</summary>
internal static class NetplayRelaySigning
{
    internal const int MaxKeyBytes = 8 * 1024;
    internal const int MaxSignatureChars = 512;
    internal const int SignatureBytes = 64;

    internal static bool TryDecodeSignature(string? text, out byte[] signature)
    {
        signature = [];
        if (string.IsNullOrWhiteSpace(text) || text.Length > MaxSignatureChars)
            return false;
        var normalized = text.Trim().Replace('-', '+').Replace('_', '/');
        normalized = normalized.PadRight(
            normalized.Length + ((4 - (normalized.Length % 4)) % 4), '=');
        try
        {
            signature = Convert.FromBase64String(normalized);
        }
        catch (FormatException)
        {
            return false;
        }
        return signature.Length == SignatureBytes;
    }

    /// <summary>Loads a P-256 public key from inline PEM text or from a PEM file path. Returns
    /// null and a description without the key material on any failure.</summary>
    internal static ECDsa? LoadKey(string keyText, string label, out string error)
    {
        error = string.Empty;
        var value = keyText.Trim();
        string pem;
        if (value.Contains("-----BEGIN", StringComparison.Ordinal))
        {
            pem = value;
        }
        else
        {
            try
            {
                var file = new FileInfo(value);
                if (!file.Exists)
                {
                    error = $"The configured netplay {label} key file does not exist.";
                    return null;
                }
                if (file.Length is <= 0 or > MaxKeyBytes)
                {
                    error = $"The netplay {label} key file has an invalid size.";
                    return null;
                }
                pem = File.ReadAllText(file.FullName);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                error = $"The configured netplay {label} key file could not be read.";
                return null;
            }
        }
        if (pem.Length is 0 or > MaxKeyBytes)
        {
            error = $"The netplay {label} key is empty or too large.";
            return null;
        }

        var key = ECDsa.Create();
        try
        {
            key.ImportFromPem(pem);
        }
        catch (Exception exception) when (exception is ArgumentException or CryptographicException)
        {
            key.Dispose();
            error = $"The netplay {label} key is not a valid PEM ECDSA public key.";
            return null;
        }
        if (key.KeySize != 256)
        {
            key.Dispose();
            error = $"The netplay {label} key must be an ECDSA P-256 public key.";
            return null;
        }
        return key;
    }
}

/// <summary>Loads and verifies a signed relay-revocation document. Revocations are a security
/// control, so an unsigned document is always refused, even when the directory development
/// opt-in is set. Trust defaults to the embedded official registry key and never borrows the
/// directory key override.</summary>
internal static class NetplayRelayRevocations
{
    internal const string Kind = "rook-relay-revocations";
    internal const int SchemaVersion = 1;
    internal const int MaxRevoked = 64;
    internal const int MaxFileBytes = 64 * 1024;
    internal const string SignatureAlgorithm = "ES256";
    internal const string EnvironmentVariable = "ROOK_NET_RELAY_REVOCATIONS";
    internal const string KeyEnvironmentVariable = "ROOK_NET_RELAY_REVOCATIONS_KEY";
    internal const string UrlEnvironmentVariable = "ROOK_NET_RELAY_REVOCATIONS_URL";
    internal const string CacheEnvironmentVariable = "ROOK_NET_RELAY_REVOCATIONS_CACHE";
    internal const string CacheFileName = "relay-revocations.json";
    internal const string OfficialRegistryPublicKeyPem =
        NetplayRelayDirectory.OfficialRegistryPublicKeyPem;

    private const string TimestampFormat = "yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'";

    /// <summary>Reads <paramref name="path"/> and returns the revoked URLs in file order. A local
    /// revocation file is a configured security control: a missing or malformed file is a
    /// refusal, never an empty set.</summary>
    internal static bool TryLoad(
        string path,
        string? keyText,
        DateTimeOffset now,
        out IReadOnlySet<string> revoked,
        out string error) =>
        TryLoad(path, keyText, now, out revoked, out _, out error);

    internal static bool TryLoad(
        string path,
        string? keyText,
        DateTimeOffset now,
        out IReadOnlySet<string> revoked,
        out DateTimeOffset issuedAt,
        out string error)
    {
        revoked = new HashSet<string>(StringComparer.Ordinal);
        issuedAt = default;
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(path))
        {
            error = "No netplay relay revocation file is configured.";
            return false;
        }

        byte[] bytes;
        try
        {
            var file = new FileInfo(path.Trim());
            if (!file.Exists)
            {
                error = "The configured netplay relay revocation file does not exist.";
                return false;
            }
            if (file.Length is <= 0 or > MaxFileBytes)
            {
                error = $"The netplay relay revocation must be between 1 and {MaxFileBytes} bytes.";
                return false;
            }
            bytes = File.ReadAllBytes(file.FullName);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            error = "The configured netplay relay revocation file could not be read.";
            return false;
        }

        return TryParse(bytes, keyText, now, out revoked, out issuedAt, out error);
    }

    /// <summary>Verifies revocation bytes already read from a file or a fetched response. Used by
    /// the file loader and the URL fetcher so both apply identical trust rules.</summary>
    internal static bool TryParse(
        byte[] bytes,
        string? keyText,
        DateTimeOffset now,
        out IReadOnlySet<string> revoked,
        out string error) =>
        TryParse(bytes, keyText, now, out revoked, out _, out error);

    internal static bool TryParse(
        byte[] bytes,
        string? keyText,
        DateTimeOffset now,
        out IReadOnlySet<string> revoked,
        out DateTimeOffset issuedAt,
        out string error)
    {
        revoked = new HashSet<string>(StringComparer.Ordinal);
        issuedAt = default;
        error = string.Empty;
        if (bytes is null || bytes.Length is <= 0 or > MaxFileBytes)
        {
            error = $"The netplay relay revocation must be between 1 and {MaxFileBytes} bytes.";
            return false;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(bytes);
        }
        catch (JsonException)
        {
            error = "The netplay relay revocation is not valid JSON.";
            return false;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "The netplay relay revocation must be a JSON object.";
                return false;
            }
            if (!TryReadString(root, "kind", out var kind) || kind != Kind)
            {
                error = $"The netplay relay revocation kind must be '{Kind}'.";
                return false;
            }
            if (!root.TryGetProperty("schemaVersion", out var schema)
                || schema.ValueKind != JsonValueKind.Number
                || !schema.TryGetInt32(out var schemaVersion)
                || schemaVersion != SchemaVersion)
            {
                error = $"The netplay relay revocation schemaVersion must be {SchemaVersion}.";
                return false;
            }
            if (!TryReadTimestamp(root, "issuedAt", out var documentIssuedAt, out error))
                return false;
            if (!TryReadTimestamp(root, "expiresAt", out var expiresAt, out error))
                return false;
            if (expiresAt <= documentIssuedAt)
            {
                error = "The netplay relay revocation expiresAt must be after issuedAt.";
                return false;
            }
            if (expiresAt <= now)
            {
                error = "The netplay relay revocation has expired.";
                return false;
            }
            if (!TryReadString(root, "signatureAlgorithm", out var algorithm)
                || algorithm != SignatureAlgorithm)
            {
                error = $"The netplay relay revocation signatureAlgorithm must be "
                    + $"'{SignatureAlgorithm}'.";
                return false;
            }
            if (!TryReadRevoked(root, out var urls, out var set, out error))
                return false;

            if (!root.TryGetProperty("signature", out var signatureElement))
            {
                error = "The netplay relay revocation is not signed.";
                return false;
            }
            if (signatureElement.ValueKind != JsonValueKind.String
                || !NetplayRelaySigning.TryDecodeSignature(
                    signatureElement.GetString(), out var signature))
            {
                error = "The netplay relay revocation signature is not a valid ES256 signature.";
                return false;
            }

            var trust = string.IsNullOrWhiteSpace(keyText)
                ? OfficialRegistryPublicKeyPem
                : keyText;
            using var key = NetplayRelaySigning.LoadKey(trust, "relay revocation", out error);
            if (key is null)
                return false;
            if (!key.VerifyData(
                    CanonicalBytes(documentIssuedAt, expiresAt, urls),
                    signature,
                    HashAlgorithmName.SHA256,
                    DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            {
                error = "The netplay relay revocation signature does not verify against the "
                    + "trusted key.";
                return false;
            }

            revoked = set;
            issuedAt = documentIssuedAt;
            return true;
        }
    }

    /// <summary>The exact bytes the ES256 signature covers: the kind, schema version,
    /// normalized UTC timestamps, then each revoked URL in file order, newline separated and
    /// UTF-8 encoded. An empty list still signs the four header lines.</summary>
    internal static byte[] CanonicalBytes(
        DateTimeOffset issuedAt,
        DateTimeOffset expiresAt,
        IReadOnlyList<string> revoked)
    {
        var text = new StringBuilder();
        text.Append(Kind).Append('\n');
        text.Append("schemaVersion=")
            .Append(SchemaVersion.ToString(CultureInfo.InvariantCulture))
            .Append('\n');
        text.Append("issuedAt=").Append(FormatTimestamp(issuedAt)).Append('\n');
        text.Append("expiresAt=").Append(FormatTimestamp(expiresAt)).Append('\n');
        foreach (var url in revoked)
            text.Append("revoked=").Append(url).Append('\n');
        return Encoding.UTF8.GetBytes(text.ToString());
    }

    /// <summary>Derives the sibling <c>relay-revocations.json</c> URL from a directory URL. Returns
    /// null when the directory URL cannot yield an absolute http(s) sibling.</summary>
    internal static string? DeriveUrl(string? directoryUrl)
    {
        if (string.IsNullOrWhiteSpace(directoryUrl))
            return null;
        if (!Uri.TryCreate(directoryUrl.Trim(), UriKind.Absolute, out var baseUri)
            || (baseUri.Scheme != Uri.UriSchemeHttp && baseUri.Scheme != Uri.UriSchemeHttps)
            || string.IsNullOrEmpty(baseUri.Host))
        {
            return null;
        }
        return new Uri(baseUri, CacheFileName).ToString();
    }

    private static string FormatTimestamp(DateTimeOffset value) =>
        value.ToUniversalTime().UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    private static bool TryReadString(JsonElement root, string name, out string value)
    {
        value = string.Empty;
        if (!root.TryGetProperty(name, out var element) || element.ValueKind != JsonValueKind.String)
            return false;
        value = element.GetString() ?? string.Empty;
        return true;
    }

    private static bool TryReadTimestamp(
        JsonElement root,
        string name,
        out DateTimeOffset value,
        out string error)
    {
        value = default;
        error = string.Empty;
        if (!root.TryGetProperty(name, out var element)
            || element.ValueKind != JsonValueKind.String
            || !DateTimeOffset.TryParseExact(
                element.GetString(),
                TimestampFormat,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out value))
        {
            error = $"The netplay relay revocation has no valid '{name}' UTC O-format timestamp.";
            return false;
        }
        return true;
    }

    private static bool TryReadRevoked(
        JsonElement root,
        out IReadOnlyList<string> urls,
        out IReadOnlySet<string> set,
        out string error)
    {
        urls = [];
        set = new HashSet<string>(StringComparer.Ordinal);
        error = string.Empty;
        if (!root.TryGetProperty("revoked", out var array)
            || array.ValueKind != JsonValueKind.Array)
        {
            error = "The netplay relay revocation has no revoked array.";
            return false;
        }
        if (array.GetArrayLength() > MaxRevoked)
        {
            error = $"A netplay relay revocation carries at most {MaxRevoked} URLs.";
            return false;
        }

        var entries = new List<string>(array.GetArrayLength());
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
            {
                error = "Every netplay relay revocation entry must be a string URL.";
                return false;
            }
            var url = (item.GetString() ?? string.Empty).Trim();
            if (!NetplayRelays.TryValidateUrl(url, out error))
                return false;
            foreach (var character in url)
            {
                if (char.IsControl(character))
                {
                    error = "A revoked netplay relay URL must not contain control characters.";
                    return false;
                }
            }
            if (!seen.Add(url))
            {
                error = "The netplay relay revocation list contains a duplicate URL.";
                return false;
            }
            entries.Add(url);
        }

        urls = entries;
        set = seen;
        return true;
    }
}

/// <summary>One relay-resolution attempt: the effective relay list, or a refusal code and
/// message that the command layer returns before the sidecar starts.</summary>
internal sealed record NetplayRelayResolution(
    IReadOnlyList<string> Relays,
    string? ErrorCode,
    string? Error);

/// <summary>Applies the relay source precedence: explicit CLI text, then ROOK_NET_RELAY, then a
/// configured signed directory (local file before registry URL) with any verified revocation
/// list applied before measurement, then invite hints. A configured directory or revocation
/// source that cannot be trusted refuses instead of falling through.</summary>
internal static class NetplayRelayResolver
{
    internal const string InvalidRelayCode = "netplay.invalid-relay";
    internal const string DirectoryCode = "netplay.relay-directory";
    internal const string RevocationsCode = "netplay.relay-revocations";

    internal static async Task<NetplayRelayResolution> ResolveAsync(
        string? explicitText,
        string? environmentText,
        string? directoryPath,
        string? directoryKey,
        bool allowUnsignedDirectory,
        IReadOnlyList<string>? hintRelays,
        DateTimeOffset now,
        CancellationToken ct,
        string? directoryUrl = null,
        string? directoryCachePath = null,
        INetplayRelayHttpTransport? transport = null,
        IPlatformEnvironment? environment = null,
        string? revocationPath = null,
        string? revocationKey = null,
        string? revocationUrl = null,
        string? revocationCachePath = null)
    {
        string error;
        if (!string.IsNullOrWhiteSpace(explicitText))
        {
            if (!NetplayRelays.TryParse(explicitText, out var explicitRelays, out error))
                return new NetplayRelayResolution([], InvalidRelayCode, error);
            return new NetplayRelayResolution(explicitRelays, null, null);
        }
        if (!string.IsNullOrWhiteSpace(environmentText))
        {
            if (!NetplayRelays.TryParse(environmentText, out var environmentRelays, out error))
                return new NetplayRelayResolution([], InvalidRelayCode, error);
            return new NetplayRelayResolution(environmentRelays, null, null);
        }

        IReadOnlySet<string>? revoked = null;
        var revocationsLoaded = false;
        if (!string.IsNullOrWhiteSpace(revocationPath))
        {
            if (!NetplayRelayRevocations.TryLoad(
                    revocationPath, revocationKey, now, out var loaded, out error))
            {
                return new NetplayRelayResolution([], RevocationsCode, error);
            }
            revoked = loaded;
            revocationsLoaded = true;
        }

        async Task<string?> LoadRevocationsAsync()
        {
            if (revocationsLoaded)
                return null;
            revocationsLoaded = true;
            var effectiveUrl = string.IsNullOrWhiteSpace(revocationUrl)
                ? NetplayRelayRevocations.DeriveUrl(directoryUrl)
                : revocationUrl;
            if (string.IsNullOrWhiteSpace(effectiveUrl))
                return null;
            var fetchedRevocations = await new NetplayRevocationsFetcher(transport)
                .LoadAsync(
                    effectiveUrl,
                    revocationKey,
                    revocationCachePath,
                    environment,
                    now,
                    ct)
                .ConfigureAwait(false);
            if (fetchedRevocations.Error is { } revocationError)
                return revocationError;
            revoked = fetchedRevocations.Revoked;
            return null;
        }

        if (string.IsNullOrWhiteSpace(directoryPath) && string.IsNullOrWhiteSpace(directoryUrl))
        {
            if (await LoadRevocationsAsync().ConfigureAwait(false) is { } revocationsError)
                return new NetplayRelayResolution([], RevocationsCode, revocationsError);
            if (hintRelays is { Count: > 0 })
            {
                return new NetplayRelayResolution(
                    FilterRevoked(hintRelays, revoked), null, null);
            }
            return new NetplayRelayResolution([], null, null);
        }

        var effectiveDirectoryKey = string.IsNullOrWhiteSpace(directoryKey)
            ? NetplayRelayDirectory.OfficialRegistryPublicKeyPem
            : directoryKey;

        if (!string.IsNullOrWhiteSpace(directoryPath))
        {
            if (!NetplayRelayDirectory.TryLoad(
                    directoryPath,
                    effectiveDirectoryKey,
                    allowUnsignedDirectory,
                    now,
                    out var entries,
                    out error))
            {
                return new NetplayRelayResolution([], DirectoryCode, error);
            }
            if (await LoadRevocationsAsync().ConfigureAwait(false) is { } revocationsError)
                return new NetplayRelayResolution([], RevocationsCode, revocationsError);
            var candidates = FilterRevoked(entries.Select(entry => entry.Url), revoked);
            if (candidates.Length > 0)
            {
                var ordered = await NetplayRelaySelector
                    .OrderAsync(candidates, ct)
                    .ConfigureAwait(false);
                if (ordered.Count > 0)
                    return new NetplayRelayResolution(ordered, null, null);
            }
        }

        if (!string.IsNullOrWhiteSpace(directoryUrl))
        {
            var fetched = await new NetplayRelayFetcher(transport)
                .LoadAsync(
                    directoryUrl,
                    effectiveDirectoryKey,
                    allowUnsignedDirectory,
                    directoryCachePath,
                    environment,
                    now,
                    ct)
                .ConfigureAwait(false);
            if (fetched.Error is { } fetchError)
                return new NetplayRelayResolution([], DirectoryCode, fetchError);
            if (await LoadRevocationsAsync().ConfigureAwait(false) is { } revocationsError)
                return new NetplayRelayResolution([], RevocationsCode, revocationsError);
            var candidates = FilterRevoked(fetched.Relays.Select(entry => entry.Url), revoked);
            if (candidates.Length > 0)
            {
                var ordered = await NetplayRelaySelector
                    .OrderAsync(candidates, ct)
                    .ConfigureAwait(false);
                if (ordered.Count > 0)
                    return new NetplayRelayResolution(ordered, null, null);
            }
        }

        if (hintRelays is { Count: > 0 })
        {
            return new NetplayRelayResolution(
                FilterRevoked(hintRelays, revoked), null, null);
        }
        return new NetplayRelayResolution([], null, null);
    }

    private static string[] FilterRevoked(
        IEnumerable<string> urls,
        IReadOnlySet<string>? revoked)
    {
        var candidates = urls.ToArray();
        if (revoked is null || revoked.Count == 0)
            return candidates;

        var canonicalRevoked = new HashSet<string>(StringComparer.Ordinal);
        foreach (var url in revoked)
        {
            if (NetplayRelays.TryGetCanonicalUrl(url, out var canonical))
                canonicalRevoked.Add(canonical);
            else
                canonicalRevoked.Add(url);
        }

        return candidates
            .Where(url => !IsRevoked(url, canonicalRevoked))
            .ToArray();
    }

    private static bool IsRevoked(string url, IReadOnlySet<string> canonicalRevoked) =>
        NetplayRelays.TryGetCanonicalUrl(url, out var canonical)
            ? canonicalRevoked.Contains(canonical)
            : canonicalRevoked.Contains(url);
}
