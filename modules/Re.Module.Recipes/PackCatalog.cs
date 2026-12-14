using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Re.GameKit;

namespace Re.Module.Recipes;

/// <summary>The validated set of packs embedded in this module. A malformed pack is a diagnostic,
/// not a reason to hide the other packs. The embedded digest index binds every effectful pack to
/// bytes covered by the module signature; a missing, stale or mismatched index makes the catalog
/// read-only.</summary>
internal sealed record PackRegistration(
    string Id,
    string Version,
    string DisplayName,
    string EcosystemId,
    string Family,
    string SourceKind,
    string SourceCommunity,
    string StorageKey,
    uint? SteamAppId,
    bool Trusted,
    string? AdmissionDigest,
    bool External)
{
    public static PackRegistration From(GamePack pack) => new(
        pack.Id,
        pack.Version,
        pack.DisplayName,
        pack.EcosystemId,
        pack.Family,
        pack.Source.Kind,
        pack.Source.Community,
        pack.Game.StorageKey,
        pack.Game.Stores.Count > 0 ? pack.Game.Stores[0].AppId : null,
        pack.Trusted,
        pack.AdmissionDigest,
        pack.External);
}

internal sealed class PackCatalog
{
    private readonly IReadOnlyList<GamePack>? _packs;
    private readonly Lazy<IReadOnlyList<GamePack>>? _lazyPacks;
    private readonly Dictionary<string, PackRegistration> _registrations;
    private Dictionary<string, GamePack>? _byId;

    private PackCatalog(
        IReadOnlyList<GamePack> packs,
        IReadOnlyList<string> errors,
        bool isTrusted)
    {
        _packs = packs;
        Errors = errors;
        IsTrusted = isTrusted;
        _byId = packs.ToDictionary(pack => pack.Id, StringComparer.Ordinal);
        Registrations = packs.Select(PackRegistration.From).ToArray();
        _registrations = Registrations.ToDictionary(pack => pack.Id, StringComparer.Ordinal);
    }

    private PackCatalog(
        IReadOnlyList<PackRegistration> registrations,
        IReadOnlyList<string> errors,
        bool isTrusted,
        Func<IReadOnlyList<GamePack>> loadPacks)
    {
        Registrations = registrations;
        Errors = errors;
        IsTrusted = isTrusted;
        _registrations = registrations.ToDictionary(pack => pack.Id, StringComparer.Ordinal);
        _lazyPacks = new Lazy<IReadOnlyList<GamePack>>(
            loadPacks, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <summary>Registration-only metadata read without materializing every pack. Startup uses
    /// this to decide which packs have local content; full pack documents are parsed on demand.</summary>
    public IReadOnlyList<PackRegistration> Registrations { get; }

    public IReadOnlyList<GamePack> Packs => _packs ?? _lazyPacks!.Value;

    public IReadOnlyList<string> Errors { get; }

    /// <summary>True only when the module shipped an index and every indexed pack matched its
    /// id, version and SHA-256 exactly. The module signature covers both files.</summary>
    public bool IsTrusted { get; }

    public PackRegistration? FindRegistration(string id) =>
        _registrations.TryGetValue(id, out var pack) ? pack : null;

    public GamePack? Find(string id) =>
        (_byId ??= Packs.ToDictionary(pack => pack.Id, StringComparer.Ordinal))
        .TryGetValue(id, out var pack) ? pack : null;

    public static PackCatalog LoadEmbedded(
        Assembly assembly,
        PackVocabulary vocabulary,
        string? cacheDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        ArgumentNullException.ThrowIfNull(vocabulary);
        var mvid = assembly.ManifestModule.ModuleVersionId.ToString("n");
        var cacheFile = cacheDirectory is null
            ? null
            : Path.Combine(cacheDirectory, "packs-" + mvid + ".json");
        var registrationFile = cacheDirectory is null
            ? null
            : Path.Combine(cacheDirectory, "packs-" + mvid + ".reg.json");
        if (cacheFile is not null
            && registrationFile is not null
            && vocabulary.ProviderErrors().Count == 0
            && TryReadRegistrationCache(registrationFile, mvid, out var registrations))
        {
            return new PackCatalog(
                registrations!,
                [],
                isTrusted: true,
                () => LoadFullPacks(assembly, cacheFile, registrationFile, vocabulary));
        }

        // Upgrade path: an older run left only the full cache. Parse it once, then publish the
        // compact registration view so subsequent commands skip the full document.
        if (cacheFile is not null
            && registrationFile is not null
            && vocabulary.ProviderErrors().Count == 0
            && TryReadCache(cacheFile, mvid, out var cached))
        {
            WriteRegistrationCache(registrationFile, mvid, cached!);
            return cached!;
        }

        var resources = assembly.GetManifestResourceNames()
            .Where(name => name.Contains(".packs.", StringComparison.Ordinal)
                && name.EndsWith(".json", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .ToArray();
        var indexName = resources.FirstOrDefault(
            name => name.EndsWith(".packs.index.json", StringComparison.Ordinal));
        string? indexJson = null;
        if (indexName is not null)
        {
            using var stream = assembly.GetManifestResourceStream(indexName);
            if (stream is not null)
                indexJson = ReadText(stream);
        }

        var documents = resources
            .Where(name => !string.Equals(name, indexName, StringComparison.Ordinal))
            .Select(name => (Name: name, Bytes: ReadEmbedded(assembly, name)))
            .ToArray();
        var catalog = Load(documents, indexJson, requireIndex: true, vocabulary);
        if (cacheFile is not null
            && registrationFile is not null
            && catalog.IsTrusted
            && catalog.Errors.Count == 0
            && vocabulary.ProviderErrors().Count == 0)
        {
            WriteCache(cacheFile, mvid, catalog);
            WriteRegistrationCache(registrationFile, mvid, catalog);
        }
        return catalog;
    }

    /// <summary>Materializes the full catalog from the cache only when a command needs pack
    /// bodies. A corrupt full cache falls back to the embedded resources and is rebuilt next run.</summary>
    private static IReadOnlyList<GamePack> LoadFullPacks(
        Assembly assembly,
        string cacheFile,
        string registrationFile,
        PackVocabulary vocabulary)
    {
        var mvid = assembly.ManifestModule.ModuleVersionId.ToString("n");
        try
        {
            var document = AtomicFile.ReadJson<PackCacheDocument>(cacheFile);
            if (document is { Schema: 1, Packs: not null }
                && string.Equals(document.Mvid, mvid, StringComparison.Ordinal)
                && document.IsTrusted)
            {
                return document.Packs
                    .Select(entry => entry.Pack with
                    {
                        Trusted = entry.Trusted,
                        AdmissionDigest = entry.AdmissionDigest,
                        External = entry.External,
                    })
                    .ToArray();
            }
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException
            or JsonException)
        {
            TryDeleteCache(cacheFile);
            TryDeleteCache(registrationFile);
        }

        var rebuilt = LoadEmbedded(assembly, vocabulary, cacheDirectory: null);
        if (rebuilt.IsTrusted && rebuilt.Errors.Count == 0)
        {
            WriteCache(cacheFile, mvid, rebuilt);
            WriteRegistrationCache(registrationFile, mvid, rebuilt);
        }
        return rebuilt.Packs;
    }

    private static bool TryReadRegistrationCache(
        string path, string mvid, out IReadOnlyList<PackRegistration>? registrations)
    {
        registrations = null;
        try
        {
            if (!File.Exists(path))
                return false;
            var document = AtomicFile.ReadJson<PackRegistrationCacheDocument>(path);
            if (document is not { Schema: 1, Packs: not null }
                || !string.Equals(document.Mvid, mvid, StringComparison.Ordinal)
                || !document.IsTrusted)
            {
                return false;
            }
            registrations = document.Packs;
            return true;
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException
            or JsonException)
        {
            TryDeleteCache(path);
            return false;
        }
    }

    private static void WriteRegistrationCache(
        string path, string mvid, PackCatalog catalog)
    {
        try
        {
            var directory = Path.GetDirectoryName(path)!;
            Directory.CreateDirectory(directory);
            var document = new PackRegistrationCacheDocument(
                1, mvid, catalog.IsTrusted, catalog.Errors, catalog.Registrations);
            AtomicFile.WriteJson(path, document);
            var stale = Directory.EnumerateFiles(directory, "packs-*.reg.json")
                .Select(file => new FileInfo(file))
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .Skip(2)
                .ToArray();
            foreach (var file in stale)
                TryDeleteCache(file.FullName);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The full cache remains usable; the next run recomputes the registration view.
        }
    }

    private static bool TryReadCache(
        string path, string mvid, out PackCatalog? catalog)
    {
        catalog = null;
        try
        {
            if (!File.Exists(path))
                return false;
            var document = AtomicFile.ReadJson<PackCacheDocument>(path);
            if (document is not { Schema: 1, Packs: not null }
                || !string.Equals(document.Mvid, mvid, StringComparison.Ordinal)
                || !document.IsTrusted)
            {
                return false;
            }
            var packs = document.Packs
                .Select(entry => entry.Pack with
                {
                    Trusted = entry.Trusted,
                    AdmissionDigest = entry.AdmissionDigest,
                    External = entry.External,
                })
                .ToArray();
            catalog = new PackCatalog(packs, document.Errors ?? [], isTrusted: true);
            return true;
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException
            or JsonException)
        {
            TryDeleteCache(path);
            return false;
        }
    }

    private static void WriteCache(string path, string mvid, PackCatalog catalog)
    {
        try
        {
            var directory = Path.GetDirectoryName(path)!;
            Directory.CreateDirectory(directory);
            var document = new PackCacheDocument(
                1,
                mvid,
                catalog.IsTrusted,
                catalog.Errors,
                catalog.Packs.Select(pack => new PackCacheEntry(
                    pack, pack.Trusted, pack.AdmissionDigest, pack.External)).ToArray());
            AtomicFile.WriteJson(path, document);
            var stale = Directory.EnumerateFiles(directory, "packs-*.json")
                .Where(file => !file.EndsWith(".reg.json", StringComparison.Ordinal))
                .Select(file => new FileInfo(file))
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .Skip(2)
                .ToArray();
            foreach (var file in stale)
                TryDeleteCache(file.FullName);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The parsed catalog remains usable; the next run recomputes it.
        }
    }

    private static void TryDeleteCache(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private sealed record PackCacheDocument(
        int Schema,
        string Mvid,
        bool IsTrusted,
        IReadOnlyList<string>? Errors,
        IReadOnlyList<PackCacheEntry>? Packs);

    private sealed record PackRegistrationCacheDocument(
        int Schema,
        string Mvid,
        bool IsTrusted,
        IReadOnlyList<string>? Errors,
        IReadOnlyList<PackRegistration>? Packs);

    private sealed record PackCacheEntry(
        GamePack Pack,
        bool Trusted,
        string? AdmissionDigest,
        bool External);

    /// <summary>Loads pack documents without an index. Exposed to tests so malformed-pack
    /// isolation is exercised without mutating the module assembly; the resulting catalog is
    /// never trusted for effects.</summary>
    internal static PackCatalog LoadDocuments(
        IEnumerable<(string Name, string Json)> documents,
        PackVocabulary vocabulary) =>
        Load(
            documents.Select(document => (
                document.Name,
                Bytes: Encoding.UTF8.GetBytes(document.Json))),
            indexJson: null,
            requireIndex: false,
            vocabulary);

    /// <summary>Loads pack documents against an explicit index. Exposed to tests for digest,
    /// version and missing-entry refusals.</summary>
    internal static PackCatalog LoadDocumentsWithIndex(
        IEnumerable<(string Name, string Json)> documents,
        string indexJson,
        PackVocabulary vocabulary) =>
        Load(
            documents.Select(document => (
                document.Name,
                Bytes: Encoding.UTF8.GetBytes(document.Json))),
            indexJson,
            requireIndex: true,
            vocabulary);

    private static PackCatalog Load(
        IEnumerable<(string Name, byte[] Bytes)> documents,
        string? indexJson,
        bool requireIndex,
        PackVocabulary vocabulary)
    {
        var packs = new List<GamePack>();
        var errors = new List<string>();
        var providerErrors = vocabulary.ProviderErrors();
        var validateProviders = providerErrors.Count == 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var matched = new HashSet<string>(StringComparer.Ordinal);
        PackIndex? index = null;

        if (indexJson is null)
        {
            if (requireIndex)
                errors.Add("The signed pack index is missing.");
        }
        else
        {
            try
            {
                index = JsonSerializer.Deserialize<PackIndex>(indexJson, PackIndexJson.Options)
                    ?? throw new InvalidDataException("The pack index is empty.");
                var validation = index.Validate();
                if (validation.Count > 0)
                    errors.Add($"pack index: {string.Join("; ", validation)}");
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                errors.Add($"pack index: {exception.Message}");
            }
            if (errors.Count > 0)
                return Build([], errors, isTrusted: false);
        }

        errors.AddRange(providerErrors);
        var expected = index?.Packs?.ToDictionary(entry => entry.Id, StringComparer.Ordinal);
        foreach (var (name, bytes) in documents)
        {
            string? entrySha = null;
            try
            {
                var json = Encoding.UTF8.GetString(bytes);
                var pack = JsonSerializer.Deserialize<GamePack>(json, GamePackJson.Options)
                    ?? throw new InvalidDataException("The embedded pack is empty.");
                var validation = validateProviders
                    ? vocabulary.Validate(pack)
                    : [];
                if (validation.Count > 0)
                {
                    errors.Add($"{name}: {string.Join("; ", validation)}");
                    continue;
                }
                if (!seen.Add(pack.Id))
                {
                    errors.Add($"{name}: duplicate pack id '{pack.Id}'.");
                    continue;
                }
                if (expected is not null)
                {
                    if (!expected.TryGetValue(pack.Id, out var entry))
                    {
                        errors.Add($"{name}: pack '{pack.Id}' is not listed in the signed index.");
                        continue;
                    }
                    matched.Add(pack.Id);
                    if (!string.Equals(entry.Version, pack.Version, StringComparison.Ordinal))
                    {
                        errors.Add($"{name}: pack '{pack.Id}' version '{pack.Version}' does not "
                            + $"match index version '{entry.Version}'.");
                        continue;
                    }
                    var digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
                    if (!string.Equals(entry.Sha256, digest, StringComparison.Ordinal))
                    {
                        errors.Add($"{name}: pack '{pack.Id}' digest does not match the signed index.");
                        continue;
                    }
                    entrySha = digest;
                }
                packs.Add(pack with
                {
                    Trusted = entrySha is not null,
                    AdmissionDigest = entrySha,
                });
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // A malformed pack is one diagnostic. A pack must never take down the
                // catalog or hide the other packs.
                errors.Add($"{name}: {exception.Message}");
            }
        }

        if (expected is not null)
        {
            foreach (var id in expected.Keys.Where(id => !matched.Contains(id)).Order(StringComparer.Ordinal))
                errors.Add($"pack index lists '{id}', but no matching embedded pack was found.");
        }

        return Build(packs, errors, isTrusted: expected is not null && errors.Count == 0);
    }

    /// <summary>Loads one separately shipped feed. The host verifies the detached signature over
    /// the exact index bytes before this method trusts any entry; each pack document must match its
    /// indexed digest and identity, and a revoked pack is refused. A missing directory is an empty
    /// feed, not an error.</summary>
    public static PackCatalog LoadExternal(
        string directory,
        Re.Product.IPackAdmission? admission,
        PackVocabulary vocabulary)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        if (!Directory.Exists(directory))
            return new PackCatalog([], [], isTrusted: true);
        var errors = new List<string>();
        var providerErrors = vocabulary.ProviderErrors();
        var validateProviders = providerErrors.Count == 0;
        if (admission is null)
        {
            errors.Add("an external pack feed needs a host that verifies its signed index");
            return new PackCatalog([], errors, isTrusted: false);
        }
        var indexPath = Path.Combine(directory, "index.json");
        var signaturePath = Path.Combine(directory, "index.sig");
        if (!File.Exists(indexPath) || !File.Exists(signaturePath))
        {
            errors.Add(
                $"external pack feed '{directory}' needs index.json and index.sig");
            return new PackCatalog([], errors, isTrusted: false);
        }

        byte[] indexBytes;
        string signature;
        try
        {
            indexBytes = File.ReadAllBytes(indexPath);
            signature = File.ReadAllText(signaturePath).Trim();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            errors.Add($"external pack index could not be read: {exception.Message}");
            return new PackCatalog([], errors, isTrusted: false);
        }

        if (admission.VerifyDocument(indexBytes, signature) is { } signatureError)
        {
            errors.Add($"external pack index signature is not accepted: {signatureError}");
            return new PackCatalog([], errors, isTrusted: false);
        }

        PackIndex? index;
        try
        {
            index = JsonSerializer.Deserialize<PackIndex>(
                Encoding.UTF8.GetString(indexBytes), PackIndexJson.Options);
        }
        catch (JsonException exception)
        {
            errors.Add($"external pack index is not readable: {exception.Message}");
            return new PackCatalog([], errors, isTrusted: false);
        }
        if (index is null)
        {
            errors.Add("external pack index is empty");
            return new PackCatalog([], errors, isTrusted: false);
        }
        var validation = index.Validate(requireFile: true);
        if (validation.Count > 0)
        {
            errors.Add("external pack index: " + string.Join("; ", validation));
            return new PackCatalog([], errors, isTrusted: false);
        }

        var packs = new List<GamePack>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in index.Packs!)
        {
            var path = Path.Combine(directory, entry.File!);
            byte[] bytes;
            try
            {
                bytes = File.ReadAllBytes(path);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                errors.Add($"{entry.Id}: pack file could not be read: {exception.Message}");
                continue;
            }
            var digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
            if (!string.Equals(digest, entry.Sha256, StringComparison.Ordinal))
            {
                errors.Add($"{entry.Id}: pack digest does not match the signed index");
                continue;
            }
            if (admission.RevocationReason(entry.Id, entry.Version, digest) is { } revocation)
            {
                errors.Add($"{entry.Id}: {revocation}");
                continue;
            }
            try
            {
                var pack = JsonSerializer.Deserialize<GamePack>(
                    Encoding.UTF8.GetString(bytes), GamePackJson.Options)
                    ?? throw new InvalidDataException("the pack document is empty");
                var errorsHere = validateProviders
                    ? vocabulary.Validate(pack)
                    : [];
                if (errorsHere.Count > 0)
                {
                    errors.Add($"{entry.Id}: {string.Join("; ", errorsHere)}");
                    continue;
                }
                if (!string.Equals(pack.Id, entry.Id, StringComparison.Ordinal)
                    || !string.Equals(pack.Version, entry.Version, StringComparison.Ordinal))
                {
                    errors.Add($"{entry.Id}: pack identity does not match the signed index");
                    continue;
                }
                if (!seen.Add(pack.Id))
                {
                    errors.Add($"{entry.Id}: duplicate pack id in the external feed");
                    continue;
                }
                if (!string.Equals(pack.Game.StorageKey, pack.Id, StringComparison.Ordinal))
                {
                    errors.Add(
                        $"{entry.Id}: external pack storageKey '{pack.Game.StorageKey}' must "
                        + "equal its id");
                    continue;
                }
                if (packs.Any(existing => string.Equals(
                        existing.Game.StorageKey, pack.Game.StorageKey, StringComparison.Ordinal)))
                {
                    errors.Add(
                        $"{entry.Id}: storageKey '{pack.Game.StorageKey}' is already owned by "
                        + "another external pack");
                    continue;
                }
                packs.Add(pack with
                {
                    Trusted = true,
                    AdmissionDigest = digest,
                    External = true,
                });
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                errors.Add($"{entry.Id}: {exception.Message}");
            }
        }

        return new PackCatalog(
            packs.OrderBy(pack => pack.Id, StringComparer.Ordinal).ToArray(),
            errors,
            isTrusted: errors.Count == 0);
    }

    /// <summary>Merges an embedded catalog with a separately shipped one. A duplicate id is a
    /// collision, not a silent shadow: only a trusted external pack with a strictly greater
    /// semantic version replaces the embedded pack. Equal or older external bytes, an untrusted
    /// pack or a storage-root conflict all leave the embedded pack in place with a diagnostic.</summary>
    public static PackCatalog Combine(PackCatalog embedded, PackCatalog external)
    {
        ArgumentNullException.ThrowIfNull(embedded);
        ArgumentNullException.ThrowIfNull(external);
        // The common profile has no external feed. Returning the embedded catalog untouched keeps
        // its full pack bodies lazy until a command actually needs one.
        if (external.Registrations.Count == 0 && external.Errors.Count == 0)
            return embedded;
        var packs = embedded.Packs.ToDictionary(pack => pack.Id, StringComparer.Ordinal);
        var errors = new List<string>(embedded.Errors);
        errors.AddRange(external.Errors);
        var storageKeys = embedded.Packs
            .Select(pack => pack.Game.StorageKey)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var pack in external.Packs)
        {
            if (packs.TryGetValue(pack.Id, out var current))
            {
                if (!pack.Trusted)
                {
                    errors.Add(
                        $"pack '{pack.Id}' is present in an untrusted external feed; the "
                        + "embedded pack stays.");
                    continue;
                }
                if (CompareVersions(pack.Version, current.Version) <= 0)
                {
                    errors.Add(
                        $"pack '{pack.Id}' external version '{pack.Version}' does not replace "
                        + $"embedded version '{current.Version}'; the embedded pack stays.");
                    continue;
                }
                if (!string.Equals(
                        pack.Game.StorageKey, current.Game.StorageKey, StringComparison.Ordinal)
                    && storageKeys.Contains(pack.Game.StorageKey))
                {
                    errors.Add(
                        $"pack '{pack.Id}' uses storage root '{pack.Game.StorageKey}', which "
                        + "another pack already owns; the external pack is refused and the "
                        + "embedded pack stays.");
                    continue;
                }
                if (!string.Equals(
                        pack.Game.StorageKey, current.Game.StorageKey, StringComparison.Ordinal))
                {
                    storageKeys.Remove(current.Game.StorageKey);
                    storageKeys.Add(pack.Game.StorageKey);
                }
                packs[pack.Id] = pack;
                continue;
            }
            if (!storageKeys.Add(pack.Game.StorageKey))
            {
                errors.Add(
                    $"pack '{pack.Id}' uses storage root '{pack.Game.StorageKey}', which another "
                    + "pack already owns; the external pack is refused.");
                continue;
            }
            packs.Add(pack.Id, pack);
        }
        return new PackCatalog(
            packs.Values.OrderBy(pack => pack.Id, StringComparer.Ordinal).ToArray(),
            errors,
            isTrusted: embedded.IsTrusted && external.IsTrusted);
    }

    /// <summary>Compares the semantic versions the pack schema admits: three numeric components
    /// and an optional pre-release. A release outranks any of its pre-releases; numeric
    /// identifiers compare by value, numeric identifiers rank below alphanumeric ones and a
    /// shorter identifier list ranks below a longer one when all earlier identifiers are equal.</summary>
    internal static int CompareVersions(string left, string right)
    {
        var leftDash = left.IndexOf('-', StringComparison.Ordinal);
        var rightDash = right.IndexOf('-', StringComparison.Ordinal);
        var leftCore = (leftDash < 0 ? left : left[..leftDash]).Split('.');
        var rightCore = (rightDash < 0 ? right : right[..rightDash]).Split('.');
        for (var index = 0; index < Math.Min(leftCore.Length, rightCore.Length); index++)
        {
            var order = CompareNumeric(leftCore[index], rightCore[index]);
            if (order != 0)
                return order;
        }
        if (leftCore.Length != rightCore.Length)
            return leftCore.Length.CompareTo(rightCore.Length);

        if (leftDash < 0 || rightDash < 0)
        {
            if (leftDash < 0 && rightDash < 0)
                return 0;
            return leftDash < 0 ? 1 : -1;
        }

        var leftPre = left[(leftDash + 1)..].Split('.');
        var rightPre = right[(rightDash + 1)..].Split('.');
        for (var index = 0; index < Math.Min(leftPre.Length, rightPre.Length); index++)
        {
            var leftNumeric = IsNumeric(leftPre[index]);
            var rightNumeric = IsNumeric(rightPre[index]);
            int order;
            if (leftNumeric && rightNumeric)
                order = CompareNumeric(leftPre[index], rightPre[index]);
            else if (leftNumeric != rightNumeric)
                order = leftNumeric ? -1 : 1;
            else
                order = string.CompareOrdinal(leftPre[index], rightPre[index]);
            if (order != 0)
                return Math.Sign(order);
        }
        return leftPre.Length.CompareTo(rightPre.Length);
    }

    private static bool IsNumeric(string identifier) =>
        identifier.Length > 0 && identifier.All(char.IsAsciiDigit);

    private static int CompareNumeric(string left, string right)
    {
        var leftTrimmed = left.TrimStart('0');
        var rightTrimmed = right.TrimStart('0');
        if (leftTrimmed.Length != rightTrimmed.Length)
            return leftTrimmed.Length.CompareTo(rightTrimmed.Length);
        return Math.Sign(string.CompareOrdinal(leftTrimmed, rightTrimmed));
    }

    private static PackCatalog Build(
        List<GamePack> packs,
        List<string> errors,
        bool isTrusted)
    {
        if (packs.Count == 0 && errors.Count == 0)
            errors.Add("No embedded game packs were found.");
        return new PackCatalog(
            packs.OrderBy(pack => pack.Id, StringComparer.Ordinal).ToArray(),
            errors,
            isTrusted);
    }

    private static byte[] ReadEmbedded(Assembly assembly, string name)
    {
        using var stream = assembly.GetManifestResourceStream(name)
            ?? throw new InvalidDataException($"The embedded pack resource '{name}' is unavailable.");
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    private static string ReadText(Stream stream)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false);
        return reader.ReadToEnd();
    }
}
