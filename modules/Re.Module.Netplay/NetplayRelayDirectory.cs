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
    internal const int MaxFileBytes = NetplaySignedDocument.MaxFileBytes;
    internal const string SignatureAlgorithm = NetplaySignedDocument.SignatureAlgorithm;
    internal const string EnvironmentVariable = "ROOK_NET_RELAY_DIRECTORY";
    internal const string KeyEnvironmentVariable = "ROOK_NET_RELAY_DIRECTORY_KEY";
    internal const string AllowUnsignedEnvironmentVariable =
        "ROOK_NET_ALLOW_UNSIGNED_RELAY_DIRECTORY";

    internal static readonly NetplaySignedDocumentShape Shape = new(
        Label: "netplay relay directory",
        Kind: Kind,
        SchemaVersion: SchemaVersion,
        StrictUtcTimestamp: false,
        KeyLabel: "relay directory",
        DefaultPublicKeyPem: null,
        KeyEnvironmentVariable: KeyEnvironmentVariable,
        UnsignedOptInEnvironmentVariable: AllowUnsignedEnvironmentVariable);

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
        if (!NetplaySignedDocument.TryReadFile(path, Shape.Label, out var bytes, out error))
            return false;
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
        var succeeded = NetplaySignedDocument.TryParse(
            bytes,
            Shape,
            allowUnsigned,
            keyText,
            now,
            ParsePayload,
            CanonicalBytes,
            out var parsed,
            out _,
            out error);
        relays = succeeded ? parsed : [];
        return succeeded;
    }

    private static NetplayPayloadParseResult<IReadOnlyList<NetplayRelayEntry>> ParsePayload(
        JsonElement root)
    {
        if (!TryReadRelays(root, out var entries, out var error))
            return NetplayPayloadParseResult<IReadOnlyList<NetplayRelayEntry>>.Fail(error);
        return NetplayPayloadParseResult<IReadOnlyList<NetplayRelayEntry>>.Ok(entries);
    }

    /// <summary>The exact bytes an ES256 signature covers, documented in the module README:
    /// the kind, schema version, normalized UTC timestamps, then each relay's url/region/contact
    /// in file order, newline separated and UTF-8 encoded. Relay order and every field are bound.
    /// </summary>
    internal static byte[] CanonicalBytes(
        DateTimeOffset issuedAt,
        DateTimeOffset expiresAt,
        IReadOnlyList<NetplayRelayEntry> relays) =>
        NetplaySignedDocument.CanonicalBytes(Shape, issuedAt, expiresAt, text =>
        {
            foreach (var relay in relays)
            {
                text.Append("relay=").Append(relay.Url).Append('\n');
                text.Append("region=").Append(relay.Region ?? string.Empty).Append('\n');
                text.Append("contact=").Append(relay.Contact ?? string.Empty).Append('\n');
            }
        });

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
                || !NetplaySignedDocument.TryReadString(item, "url", out var rawUrl))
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

/// <summary>Loads and verifies a signed relay-revocation document. Revocations are a security
/// control, so an unsigned document is always refused, even when the directory development
/// opt-in is set. Trust defaults to the embedded official registry key and never borrows the
/// directory key override.</summary>
internal static class NetplayRelayRevocations
{
    internal const string Kind = "rook-relay-revocations";
    internal const int SchemaVersion = 1;
    internal const int MaxRevoked = 64;
    internal const int MaxFileBytes = NetplaySignedDocument.MaxFileBytes;
    internal const string SignatureAlgorithm = NetplaySignedDocument.SignatureAlgorithm;
    internal const string EnvironmentVariable = "ROOK_NET_RELAY_REVOCATIONS";
    internal const string KeyEnvironmentVariable = "ROOK_NET_RELAY_REVOCATIONS_KEY";
    internal const string UrlEnvironmentVariable = "ROOK_NET_RELAY_REVOCATIONS_URL";
    internal const string CacheEnvironmentVariable = "ROOK_NET_RELAY_REVOCATIONS_CACHE";
    internal const string CacheFileName = "relay-revocations.json";
    internal const string OfficialRegistryPublicKeyPem =
        NetplayRelayDirectory.OfficialRegistryPublicKeyPem;

    internal static readonly NetplaySignedDocumentShape Shape = new(
        Label: "netplay relay revocation",
        Kind: Kind,
        SchemaVersion: SchemaVersion,
        StrictUtcTimestamp: true,
        KeyLabel: "relay revocation",
        DefaultPublicKeyPem: OfficialRegistryPublicKeyPem,
        KeyEnvironmentVariable: null,
        UnsignedOptInEnvironmentVariable: null);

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
        if (!NetplaySignedDocument.TryReadFile(path, Shape.Label, out var bytes, out error))
            return false;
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

    private sealed record RevocationPayload(
        IReadOnlyList<string> Urls,
        IReadOnlySet<string> Revoked);

    private static NetplayPayloadParseResult<RevocationPayload> ParsePayload(JsonElement root)
    {
        if (!TryReadRevoked(root, out var urls, out var set, out var error))
            return NetplayPayloadParseResult<RevocationPayload>.Fail(error);
        return NetplayPayloadParseResult<RevocationPayload>.Ok(new RevocationPayload(urls, set));
    }

    internal static bool TryParse(
        byte[] bytes,
        string? keyText,
        DateTimeOffset now,
        out IReadOnlySet<string> revoked,
        out DateTimeOffset issuedAt,
        out string error)
    {
        var succeeded = NetplaySignedDocument.TryParse(
            bytes,
            Shape,
            allowUnsigned: false,
            keyText,
            now,
            ParsePayload,
            (from, to, payload) => CanonicalBytes(from, to, payload.Urls),
            out var payload,
            out var parsedIssuedAt,
            out error);
        revoked = succeeded
            ? payload.Revoked
            : new HashSet<string>(StringComparer.Ordinal);
        issuedAt = succeeded ? parsedIssuedAt : default;
        return succeeded;
    }

    /// <summary>The exact bytes the ES256 signature covers: the kind, schema version,
    /// normalized UTC timestamps, then each revoked URL in file order, newline separated and
    /// UTF-8 encoded. An empty list still signs the four header lines.</summary>
    internal static byte[] CanonicalBytes(
        DateTimeOffset issuedAt,
        DateTimeOffset expiresAt,
        IReadOnlyList<string> revoked) =>
        NetplaySignedDocument.CanonicalBytes(Shape, issuedAt, expiresAt, text =>
        {
            foreach (var url in revoked)
                text.Append("revoked=").Append(url).Append('\n');
        });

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
