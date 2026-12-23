using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Re.Module.Netplay;

/// <summary>Kind-specific constants and error wording for one signed relay document. The
/// canonical payload lines stay with the directory and revocation types; this shape supplies the
/// shared header, trust policy and message template.</summary>
internal sealed record NetplaySignedDocumentShape(
    string Label,
    string Kind,
    int SchemaVersion,
    bool StrictUtcTimestamp,
    string KeyLabel,
    string? DefaultPublicKeyPem,
    string? KeyEnvironmentVariable,
    string? UnsignedOptInEnvironmentVariable);

/// <summary>Payload parser result for <see cref="NetplaySignedDocument.TryParse{TPayload}"/>.</summary>
internal readonly record struct NetplayPayloadParseResult<TPayload>(
    bool Success,
    TPayload Payload,
    DateTimeOffset IssuedAt,
    string Error)
{
    internal static NetplayPayloadParseResult<TPayload> Ok(
        TPayload payload,
        DateTimeOffset issuedAt = default) =>
        new(true, payload, issuedAt, string.Empty);

    internal static NetplayPayloadParseResult<TPayload> Fail(string error) =>
        new(false, default!, default, error);
}

/// <summary>Shared strict parsing, canonical framing, P-256 key handling and ES256 verification
/// for the signed relay documents. Every helper preserves the kind-specific message wording from
/// its <see cref="NetplaySignedDocumentShape"/>.</summary>
internal static class NetplaySignedDocument
{
    internal const int MaxFileBytes = 64 * 1024;
    internal const int MaxKeyBytes = 8 * 1024;
    internal const int MaxSignatureChars = 512;
    internal const int SignatureBytes = 64;
    internal const string SignatureAlgorithm = "ES256";

    private const string StrictTimestampFormat = "yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'";

    internal static bool TryReadFile(
        string path,
        string label,
        out byte[] bytes,
        out string error)
    {
        bytes = [];
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(path))
        {
            error = $"No {label} file is configured.";
            return false;
        }
        try
        {
            var file = new FileInfo(path.Trim());
            if (!file.Exists)
            {
                error = $"The configured {label} file does not exist.";
                return false;
            }
            if (file.Length is <= 0 or > MaxFileBytes)
            {
                error = $"The {label} must be between 1 and {MaxFileBytes} bytes.";
                return false;
            }
            bytes = File.ReadAllBytes(file.FullName);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            error = $"The configured {label} file could not be read.";
            return false;
        }
    }

    internal static byte[] CanonicalBytes(
        NetplaySignedDocumentShape shape,
        DateTimeOffset issuedAt,
        DateTimeOffset expiresAt,
        Action<StringBuilder> appendPayload)
    {
        var text = new StringBuilder();
        text.Append(shape.Kind).Append('\n');
        text.Append("schemaVersion=")
            .Append(shape.SchemaVersion.ToString(CultureInfo.InvariantCulture))
            .Append('\n');
        text.Append("issuedAt=").Append(FormatTimestamp(issuedAt)).Append('\n');
        text.Append("expiresAt=").Append(FormatTimestamp(expiresAt)).Append('\n');
        appendPayload(text);
        return Encoding.UTF8.GetBytes(text.ToString());
    }

    internal static bool TryParse<TPayload>(
        byte[] bytes,
        NetplaySignedDocumentShape shape,
        bool allowUnsigned,
        string? keyText,
        DateTimeOffset now,
        Func<JsonElement, NetplayPayloadParseResult<TPayload>> parsePayload,
        Func<DateTimeOffset, DateTimeOffset, TPayload, byte[]> canonicalBytes,
        out TPayload payload,
        out DateTimeOffset issuedAt,
        out string error)
        where TPayload : class
    {
        payload = null!;
        issuedAt = default;
        error = string.Empty;
        if (bytes is null || bytes.Length is <= 0 or > MaxFileBytes)
        {
            error = $"The {shape.Label} must be between 1 and {MaxFileBytes} bytes.";
            return false;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(bytes);
        }
        catch (JsonException)
        {
            error = $"The {shape.Label} is not valid JSON.";
            return false;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = $"The {shape.Label} must be a JSON object.";
                return false;
            }
            if (!TryReadString(root, "kind", out var kind) || kind != shape.Kind)
            {
                error = $"The {shape.Label} kind must be '{shape.Kind}'.";
                return false;
            }
            if (!root.TryGetProperty("schemaVersion", out var schema)
                || schema.ValueKind != JsonValueKind.Number
                || !schema.TryGetInt32(out var schemaVersion)
                || schemaVersion != shape.SchemaVersion)
            {
                error = $"The {shape.Label} schemaVersion must be {shape.SchemaVersion}.";
                return false;
            }
            if (!TryReadTimestamp(root, "issuedAt", shape, out var documentIssuedAt, out error))
                return false;
            if (!TryReadTimestamp(root, "expiresAt", shape, out var expiresAt, out error))
                return false;
            if (expiresAt <= documentIssuedAt)
            {
                error = $"The {shape.Label} expiresAt must be after issuedAt.";
                return false;
            }
            if (expiresAt <= now)
            {
                error = $"The {shape.Label} has expired.";
                return false;
            }
            if (!TryReadString(root, "signatureAlgorithm", out var algorithm)
                || algorithm != SignatureAlgorithm)
            {
                error = $"The {shape.Label} signatureAlgorithm must be "
                    + $"'{SignatureAlgorithm}'.";
                return false;
            }

            var parsed = parsePayload(root);
            if (!parsed.Success)
            {
                error = parsed.Error;
                return false;
            }

            if (!root.TryGetProperty("signature", out var signatureElement))
            {
                if (allowUnsigned)
                {
                    payload = parsed.Payload;
                    issuedAt = documentIssuedAt;
                    return true;
                }
                error = shape.UnsignedOptInEnvironmentVariable is { } optIn
                    ? $"The {shape.Label} is not signed. Set {optIn}=1 only for local development."
                    : $"The {shape.Label} is not signed.";
                return false;
            }
            if (signatureElement.ValueKind != JsonValueKind.String
                || !TryDecodeSignature(signatureElement.GetString(), out var signature))
            {
                error = $"The {shape.Label} signature is not a valid ES256 signature.";
                return false;
            }

            string trust;
            if (string.IsNullOrWhiteSpace(keyText))
            {
                if (shape.DefaultPublicKeyPem is { } defaultKey)
                {
                    trust = defaultKey;
                }
                else
                {
                    error = $"The {shape.Label} is signed but no trusted key is configured "
                        + $"({shape.KeyEnvironmentVariable} names a PEM file or inline public key).";
                    return false;
                }
            }
            else
            {
                trust = keyText;
            }

            using var key = LoadKey(trust, shape.KeyLabel, out error);
            if (key is null)
                return false;
            var canonical = canonicalBytes(documentIssuedAt, expiresAt, parsed.Payload);
            if (!key.VerifyData(
                    canonical,
                    signature,
                    HashAlgorithmName.SHA256,
                    DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            {
                error = $"The {shape.Label} signature does not verify against the trusted key.";
                return false;
            }
            payload = parsed.Payload;
            issuedAt = documentIssuedAt;
            return true;
        }
    }

    internal static string FormatTimestamp(DateTimeOffset value) =>
        value.ToUniversalTime().UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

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

    internal static bool TryReadString(JsonElement root, string name, out string value)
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
        NetplaySignedDocumentShape shape,
        out DateTimeOffset value,
        out string error)
    {
        value = default;
        error = string.Empty;
        bool parsed;
        if (!root.TryGetProperty(name, out var element)
            || element.ValueKind != JsonValueKind.String)
        {
            parsed = false;
        }
        else if (shape.StrictUtcTimestamp)
        {
            parsed = DateTimeOffset.TryParseExact(
                element.GetString(),
                StrictTimestampFormat,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out value);
        }
        else
        {
            parsed = DateTimeOffset.TryParse(
                element.GetString(),
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out value);
        }
        if (!parsed)
        {
            error = shape.StrictUtcTimestamp
                ? $"The {shape.Label} has no valid '{name}' UTC O-format timestamp."
                : $"The {shape.Label} has no valid '{name}' ISO-8601 timestamp.";
            return false;
        }
        return true;
    }
}
