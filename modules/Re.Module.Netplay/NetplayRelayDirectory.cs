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
    internal const int MaxKeyBytes = 8 * 1024;
    internal const int MaxSignatureChars = 512;
    internal const int SignatureBytes = 64;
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
        MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE+FWmqU7iLGBGBTSiINkzpicTo1qe
        BEWVPjFTu2FmjdeSuiXobvdmKPKTJpltTTTYFnTug4qFiBS/pCjzvQSjjw==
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
                || !TryDecodeSignature(signatureElement.GetString(), out var signature))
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

            using var key = LoadKey(keyText, out error);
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

    private static bool TryDecodeSignature(string? text, out byte[] signature)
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
    private static ECDsa? LoadKey(string keyText, out string error)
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
                    error = "The configured netplay relay directory key file does not exist.";
                    return null;
                }
                if (file.Length is <= 0 or > MaxKeyBytes)
                {
                    error = "The netplay relay directory key file has an invalid size.";
                    return null;
                }
                pem = File.ReadAllText(file.FullName);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                error = "The configured netplay relay directory key file could not be read.";
                return null;
            }
        }
        if (pem.Length is 0 or > MaxKeyBytes)
        {
            error = "The netplay relay directory key is empty or too large.";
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
            error = "The relay directory key is not a valid PEM ECDSA public key.";
            return null;
        }
        if (key.KeySize != 256)
        {
            key.Dispose();
            error = "The relay directory key must be an ECDSA P-256 public key.";
            return null;
        }
        return key;
    }
}

/// <summary>One relay-resolution attempt: the effective relay list, or a refusal code and
/// message that the command layer returns before the sidecar starts.</summary>
internal sealed record NetplayRelayResolution(
    IReadOnlyList<string> Relays,
    string? ErrorCode,
    string? Error);

/// <summary>Applies the relay source precedence: explicit CLI text, then ROOK_NET_RELAY, then a
/// configured signed directory (local file before registry URL) after measured ordering, then
/// invite hints. A configured directory that cannot be trusted refuses instead of falling
/// through.</summary>
internal static class NetplayRelayResolver
{
    internal const string InvalidRelayCode = "netplay.invalid-relay";
    internal const string DirectoryCode = "netplay.relay-directory";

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
        IPlatformEnvironment? environment = null)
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
            if (entries.Count > 0)
            {
                var ordered = await NetplayRelaySelector
                    .OrderAsync(entries.Select(entry => entry.Url).ToArray(), ct)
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
            if (fetched.Relays.Count > 0)
            {
                var ordered = await NetplayRelaySelector
                    .OrderAsync(fetched.Relays.Select(entry => entry.Url).ToArray(), ct)
                    .ConfigureAwait(false);
                if (ordered.Count > 0)
                    return new NetplayRelayResolution(ordered, null, null);
            }
        }

        if (hintRelays is { Count: > 0 })
            return new NetplayRelayResolution(hintRelays, null, null);
        return new NetplayRelayResolution([], null, null);
    }
}
