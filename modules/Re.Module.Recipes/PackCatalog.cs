using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Re.Platform.Local;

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
    string? StoreKind,
    string? StoreId,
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
        pack.Game.Stores is { Count: > 0 } stores ? stores[0].Kind : null,
        pack.Game.Stores is { Count: > 0 } storesWithId ? storesWithId[0].AppId.Value : null,
        pack.Trusted,
        pack.AdmissionDigest,
        pack.External);
}

internal sealed class PackCatalog
{
    private readonly GamePack[] _packs;
    private PackRegistration[]? _registrations;

    private PackCatalog(
        IEnumerable<GamePack> packs,
        IReadOnlyList<string> errors,
        bool isTrusted)
    {
        // Lookup is a binary search over these parallel arrays; every construction path funnels
        // through here so ordinal id order is the class invariant.
        _packs = packs.OrderBy(pack => pack.Id, StringComparer.Ordinal).ToArray();
        Packs = _packs;
        Errors = errors;
        IsTrusted = isTrusted;
    }

    public IReadOnlyList<PackRegistration> Registrations =>
        Volatile.Read(ref _registrations) ?? CreateRegistrations();

    public IReadOnlyList<GamePack> Packs { get; }

    public IReadOnlyList<string> Errors { get; }

    /// <summary>True only when the module shipped an index and every indexed pack matched its
    /// id, version and SHA-256 exactly. The module signature covers both files.</summary>
    public bool IsTrusted { get; }

    public PackRegistration? FindRegistration(string id)
    {
        var index = IndexOf(id);
        return index < 0 ? null : Registrations[index];
    }

    public GamePack? Find(string id)
    {
        var index = IndexOf(id);
        return index < 0 ? null : _packs[index];
    }

    private PackRegistration[] CreateRegistrations()
    {
        var registrations = new PackRegistration[_packs.Length];
        for (var index = 0; index < _packs.Length; index++)
            registrations[index] = PackRegistration.From(_packs[index]);
        return Interlocked.CompareExchange(
            ref _registrations, registrations, comparand: null) ?? registrations;
    }

    private int IndexOf(string id)
    {
        ArgumentNullException.ThrowIfNull(id);
        int low = 0;
        int high = _packs.Length - 1;
        while (low <= high)
        {
            var middle = low + ((high - low) >> 1);
            var order = string.CompareOrdinal(_packs[middle].Id, id);
            if (order == 0)
                return middle;
            if (order < 0)
                low = middle + 1;
            else
                high = middle - 1;
        }
        return -1;
    }

    /// <summary>The one legacy pack-cache directory the recipes module knows about. The cache is
    /// no longer read or written (the signed embedded resources are the only source and are
    /// re-validated on every load), but obsolete files are removed in place.</summary>
    internal static string LegacyCacheDirectory(ProductPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        return Path.Combine(paths.Cache, "recipes-packs");
    }

    public static PackCatalog LoadEmbedded(
        Assembly assembly,
        PackVocabulary vocabulary,
        string? cacheDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        ArgumentNullException.ThrowIfNull(vocabulary);
        if (cacheDirectory is not null)
        {
            var mvid = assembly.ManifestModule.ModuleVersionId.ToString("n");
            // Removed persisted caches are never read; discard the files for this module build.
            TryDeleteCache(Path.Combine(cacheDirectory, "packs-" + mvid + ".reg.json"));
            TryDeleteCache(Path.Combine(cacheDirectory, "packs-" + mvid + ".json"));
        }

        var resources = assembly.GetManifestResourceNames()
            .Where(name => name.Contains(".packs.", StringComparison.Ordinal)
                && name.EndsWith(".json", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .ToArray();
        var indexName = resources.FirstOrDefault(
            name => name.EndsWith(".packs.index.json", StringComparison.Ordinal));
        var indexBytes = indexName is null
            ? null
            : ReadEmbeddedOrNull(assembly, indexName);
        var snapshot = vocabulary.CreateValidationSnapshot();
        var packNames = indexName is null
            ? resources
            : resources.Where(name => !string.Equals(name, indexName, StringComparison.Ordinal)).ToArray();
        // Read each embedded document inside the parse loop so all pack byte buffers are never
        // held in memory at the same time.
        return LoadCore(
            packNames.Length,
            position => packNames[position],
            position => ReadEmbedded(assembly, packNames[position]),
            indexBytes,
            requireIndex: true,
            snapshot);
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

    /// <summary>Loads pack documents without an index. Exposed to tests so malformed-pack
    /// isolation is exercised without mutating the module assembly; the resulting catalog is
    /// never trusted for effects.</summary>
    internal static PackCatalog LoadDocuments(
        IEnumerable<(string Name, string Json)> documents,
        PackVocabulary vocabulary)
    {
        ArgumentNullException.ThrowIfNull(vocabulary);
        return Load(
            documents.Select(document => (
                document.Name,
                Bytes: Encoding.UTF8.GetBytes(document.Json))),
            indexBytes: null,
            requireIndex: false,
            vocabulary.CreateValidationSnapshot());
    }

    /// <summary>Loads pack documents against an explicit index. Exposed to tests for digest,
    /// version and missing-entry refusals.</summary>
    internal static PackCatalog LoadDocumentsWithIndex(
        IEnumerable<(string Name, string Json)> documents,
        string indexJson,
        PackVocabulary vocabulary)
    {
        ArgumentNullException.ThrowIfNull(vocabulary);
        return Load(
            documents.Select(document => (
                document.Name,
                Bytes: Encoding.UTF8.GetBytes(document.Json))),
            indexBytes: Encoding.UTF8.GetBytes(indexJson),
            requireIndex: true,
            vocabulary.CreateValidationSnapshot());
    }

    private sealed record DocumentResult(
        string Name,
        GamePack? Pack,
        string? Digest,
        string? Error);

    private static PackCatalog Load(
        IEnumerable<(string Name, byte[] Bytes)> documents,
        byte[]? indexBytes,
        bool requireIndex,
        PackValidationSnapshot snapshot)
    {
        var documentList = documents as (string Name, byte[] Bytes)[] ?? documents.ToArray();
        return LoadCore(
            documentList.Length,
            position => documentList[position].Name,
            position => documentList[position].Bytes,
            indexBytes,
            requireIndex,
            snapshot);
    }

    private static PackCatalog LoadCore(
        int documentCount,
        Func<int, string> nameAt,
        Func<int, byte[]> bytesAt,
        byte[]? indexBytes,
        bool requireIndex,
        PackValidationSnapshot snapshot)
    {
        var packs = new List<GamePack>(documentCount);
        var errors = new List<string>();
        var providerErrors = snapshot.ProviderErrors;
        var validateProviders = providerErrors.Count == 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var matched = new HashSet<string>(StringComparer.Ordinal);
        PackIndex? index = null;

        if (indexBytes is null)
        {
            if (requireIndex)
                errors.Add("The signed pack index is missing.");
        }
        else
        {
            try
            {
                index = JsonSerializer.Deserialize<PackIndex>(
                    indexBytes.AsSpan(), PackIndexJson.Options)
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
        var results = new DocumentResult[documentCount];
        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 1, 8),
        };
        Parallel.For(0, documentCount, parallelOptions, position =>
        {
            var name = nameAt(position);
            try
            {
                var bytes = bytesAt(position);
                var pack = JsonSerializer.Deserialize<GamePack>(bytes.AsSpan(), GamePackJson.Options)
                    ?? throw new InvalidDataException("The embedded pack is empty.");
                var validation = validateProviders
                    ? pack.Validate(snapshot)
                    : [];
                if (validation.Count > 0)
                {
                    results[position] = new DocumentResult(
                        name, null, null, $"{name}: {string.Join("; ", validation)}");
                    return;
                }
                var digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
                results[position] = new DocumentResult(name, pack, digest, null);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // A malformed pack is one diagnostic. A pack must never take down the
                // catalog or hide the other packs.
                results[position] = new DocumentResult(name, null, null, $"{name}: {exception.Message}");
            }
        });

        foreach (var result in results)
        {
            if (result.Error is not null)
            {
                errors.Add(result.Error);
                continue;
            }
            var name = result.Name;
            var pack = result.Pack!;
            if (!seen.Add(pack.Id))
            {
                errors.Add($"{name}: duplicate pack id '{pack.Id}'.");
                continue;
            }
            string? entrySha = null;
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
                var digest = result.Digest!;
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

        if (expected is not null)
        {
            foreach (var id in expected.Keys.Where(id => !matched.Contains(id)).Order(StringComparer.Ordinal))
                errors.Add($"pack index lists '{id}', but no matching embedded pack was found.");
        }

        return Build(packs, errors, isTrusted: expected is not null && errors.Count == 0);
    }

    private static readonly PackCatalog EmptyExternal = new([], [], isTrusted: true);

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
        ArgumentNullException.ThrowIfNull(vocabulary);
        if (!Directory.Exists(directory))
            return EmptyExternal;
        return LoadExternalCore(directory, admission, vocabulary);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static PackCatalog LoadExternalCore(
        string directory,
        Re.Product.IPackAdmission? admission,
        PackVocabulary vocabulary)
    {
        var snapshot = vocabulary.CreateValidationSnapshot();
        var errors = new List<string>();
        var providerErrors = snapshot.ProviderErrors;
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
                indexBytes.AsSpan(), PackIndexJson.Options);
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

        var entries = index.Packs!;
        var results = new ExternalDocumentResult[entries.Count];
        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 1, 8),
        };
        Parallel.For(0, entries.Count, parallelOptions, position =>
        {
            var entry = entries[position];
            var path = Path.Combine(directory, entry.File!);
            byte[] bytes;
            try
            {
                bytes = File.ReadAllBytes(path);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                results[position] = new ExternalDocumentResult(
                    entry, null, null, null,
                    $"{entry.Id}: pack file could not be read: {exception.Message}");
                return;
            }
            var digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
            if (!string.Equals(digest, entry.Sha256, StringComparison.Ordinal))
            {
                results[position] = new ExternalDocumentResult(entry, digest, null, null, null);
                return;
            }
            try
            {
                var pack = JsonSerializer.Deserialize<GamePack>(
                    bytes.AsSpan(), GamePackJson.Options)
                    ?? throw new InvalidDataException("the pack document is empty");
                var errorsHere = validateProviders
                    ? pack.Validate(snapshot)
                    : [];
                if (errorsHere.Count > 0)
                {
                    results[position] = new ExternalDocumentResult(
                        entry, digest, null,
                        $"{entry.Id}: {string.Join("; ", errorsHere)}", null);
                    return;
                }
                if (!string.Equals(pack.Id, entry.Id, StringComparison.Ordinal)
                    || !string.Equals(pack.Version, entry.Version, StringComparison.Ordinal))
                {
                    results[position] = new ExternalDocumentResult(
                        entry, digest, null,
                        $"{entry.Id}: pack identity does not match the signed index", null);
                    return;
                }
                results[position] = new ExternalDocumentResult(entry, digest, pack, null, null);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                results[position] = new ExternalDocumentResult(
                    entry, digest, null, $"{entry.Id}: {exception.Message}", null);
            }
        });

        var packs = new List<GamePack>(entries.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var result in results)
        {
            var entry = result.Entry;
            if (result.ReadError is not null)
            {
                errors.Add(result.ReadError);
                continue;
            }
            var digest = result.Digest!;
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
            if (result.ParseError is not null)
            {
                errors.Add(result.ParseError);
                continue;
            }
            var pack = result.Pack!;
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
            packs.Add(pack with
            {
                Trusted = true,
                AdmissionDigest = digest,
                External = true,
            });
        }

        return new PackCatalog(packs, errors, isTrusted: errors.Count == 0);
    }

    private sealed record ExternalDocumentResult(
        PackIndexEntry Entry,
        string? Digest,
        GamePack? Pack,
        string? ParseError,
        string? ReadError);

    /// <summary>Merges an embedded catalog with a separately shipped one. A duplicate id is a
    /// collision, not a silent shadow: only a trusted external pack with a strictly greater
    /// semantic version replaces the embedded pack. Equal or older external bytes, an untrusted
    /// pack or a storage-root conflict all leave the embedded pack in place with a diagnostic.</summary>
    public static PackCatalog Combine(PackCatalog embedded, PackCatalog external)
    {
        ArgumentNullException.ThrowIfNull(embedded);
        ArgumentNullException.ThrowIfNull(external);
        // The common profile has no external feed.
        if (ReferenceEquals(external, EmptyExternal)
            || (external.Packs.Count == 0 && external.Errors.Count == 0))
            return embedded;
        return CombineCore(embedded, external);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static PackCatalog CombineCore(PackCatalog embedded, PackCatalog external)
    {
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
            packs.Values,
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
        return new PackCatalog(packs, errors, isTrusted);
    }

    private static byte[] ReadEmbedded(Assembly assembly, string name)
    {
        using var stream = assembly.GetManifestResourceStream(name)
            ?? throw new InvalidDataException($"The embedded pack resource '{name}' is unavailable.");
        return ReadAllBytes(stream);
    }

    private static byte[]? ReadEmbeddedOrNull(Assembly assembly, string name)
    {
        using var stream = assembly.GetManifestResourceStream(name);
        return stream is null ? null : ReadAllBytes(stream);
    }

    private static byte[] ReadAllBytes(Stream stream)
    {
        if (stream.CanSeek)
        {
            var remaining = stream.Length - stream.Position;
            if (remaining is >= 0 and <= int.MaxValue)
            {
                var bytes = new byte[(int)remaining];
                stream.ReadExactly(bytes);
                return bytes;
            }
        }
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }
}
