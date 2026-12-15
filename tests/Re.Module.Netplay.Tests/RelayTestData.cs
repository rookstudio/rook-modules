using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Re.Module.Netplay;

namespace Re.Module.Netplay.Tests;

/// <summary>Builds signed relay-directory fixtures with a real P-256 key. The canonical bytes
/// come from the module, so these fixtures exercise the production signature path.</summary>
internal static class RelayTestData
{
    internal static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');

    internal static void WriteDirectory(
        string path,
        DateTimeOffset issuedAt,
        DateTimeOffset expiresAt,
        IReadOnlyList<NetplayRelayEntry> relays,
        ECDsa? signingKey = null,
        IReadOnlyList<NetplayRelayEntry>? signedRelays = null,
        string? signature = null,
        string kind = NetplayRelayDirectory.Kind,
        int schemaVersion = NetplayRelayDirectory.SchemaVersion,
        string signatureAlgorithm = NetplayRelayDirectory.SignatureAlgorithm) =>
        File.WriteAllText(
            path,
            DirectoryJson(
                issuedAt,
                expiresAt,
                relays,
                signingKey,
                signedRelays,
                signature,
                kind,
                schemaVersion,
                signatureAlgorithm));

    internal static void WriteRevocations(
        string path,
        DateTimeOffset issuedAt,
        DateTimeOffset expiresAt,
        IReadOnlyList<string> revoked,
        ECDsa? signingKey = null,
        IReadOnlyList<string>? signedRevoked = null,
        string? signature = null,
        string kind = NetplayRelayRevocations.Kind,
        int schemaVersion = NetplayRelayRevocations.SchemaVersion,
        string signatureAlgorithm = NetplayRelayRevocations.SignatureAlgorithm) =>
        File.WriteAllText(
            path,
            RevocationsJson(
                issuedAt,
                expiresAt,
                revoked,
                signingKey,
                signedRevoked,
                signature,
                kind,
                schemaVersion,
                signatureAlgorithm));

    internal static string RevocationsJson(
        DateTimeOffset issuedAt,
        DateTimeOffset expiresAt,
        IReadOnlyList<string> revoked,
        ECDsa? signingKey = null,
        IReadOnlyList<string>? signedRevoked = null,
        string? signature = null,
        string kind = NetplayRelayRevocations.Kind,
        int schemaVersion = NetplayRelayRevocations.SchemaVersion,
        string signatureAlgorithm = NetplayRelayRevocations.SignatureAlgorithm)
    {
        var value = signature;
        if (value is null && signingKey is not null)
        {
            var canonical = NetplayRelayRevocations.CanonicalBytes(
                issuedAt, expiresAt, signedRevoked ?? revoked);
            value = Base64Url(signingKey.SignData(
                canonical,
                HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
        }

        var revokedArray = new JsonArray();
        foreach (var url in revoked)
            revokedArray.Add(url);

        var root = new JsonObject
        {
            ["kind"] = kind,
            ["schemaVersion"] = schemaVersion,
            ["issuedAt"] = issuedAt.ToUniversalTime().UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
            ["expiresAt"] = expiresAt.ToUniversalTime().UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
            ["revoked"] = revokedArray,
            ["signatureAlgorithm"] = signatureAlgorithm,
        };
        if (value is not null)
            root["signature"] = value;
        return root.ToJsonString();
    }

    internal static string DirectoryJson(
        DateTimeOffset issuedAt,
        DateTimeOffset expiresAt,
        IReadOnlyList<NetplayRelayEntry> relays,
        ECDsa? signingKey = null,
        IReadOnlyList<NetplayRelayEntry>? signedRelays = null,
        string? signature = null,
        string kind = NetplayRelayDirectory.Kind,
        int schemaVersion = NetplayRelayDirectory.SchemaVersion,
        string signatureAlgorithm = NetplayRelayDirectory.SignatureAlgorithm)
    {
        var value = signature;
        if (value is null && signingKey is not null)
        {
            var canonical = NetplayRelayDirectory.CanonicalBytes(
                issuedAt, expiresAt, signedRelays ?? relays);
            value = Base64Url(signingKey.SignData(
                canonical,
                HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
        }

        var relayArray = new JsonArray();
        foreach (var relay in relays)
        {
            var item = new JsonObject { ["url"] = relay.Url };
            if (relay.Region is not null)
                item["region"] = relay.Region;
            if (relay.Contact is not null)
                item["contact"] = relay.Contact;
            relayArray.Add(item);
        }

        var root = new JsonObject
        {
            ["kind"] = kind,
            ["schemaVersion"] = schemaVersion,
            ["issuedAt"] = issuedAt.ToString("O", CultureInfo.InvariantCulture),
            ["expiresAt"] = expiresAt.ToString("O", CultureInfo.InvariantCulture),
            ["relays"] = relayArray,
            ["signatureAlgorithm"] = signatureAlgorithm,
        };
        if (value is not null)
            root["signature"] = value;
        return root.ToJsonString();
    }
}

/// <summary>A unique JSON file under the OS temp directory, deleted on dispose.</summary>
internal sealed class RelayTestFile : IDisposable
{
    internal string Path { get; } = System.IO.Path.Combine(
        System.IO.Path.GetTempPath(), "netplay-relay-" + Guid.NewGuid().ToString("N") + ".json");

    public void Dispose()
    {
        if (File.Exists(Path))
            File.Delete(Path);
        var watermark = NetplayRevocationsFetcher.WatermarkPath(Path);
        if (File.Exists(watermark))
            File.Delete(watermark);
    }
}
