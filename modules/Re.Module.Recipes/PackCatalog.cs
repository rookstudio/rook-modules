using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Re.Module.Recipes;

/// <summary>The validated set of packs embedded in this module. A malformed pack is a diagnostic,
/// not a reason to hide the other packs. The embedded digest index binds every effectful pack to
/// bytes covered by the module signature; a missing, stale or mismatched index makes the catalog
/// read-only.</summary>
internal sealed class PackCatalog
{
    private readonly Dictionary<string, GamePack> _byId;

    private PackCatalog(
        IReadOnlyList<GamePack> packs,
        IReadOnlyList<string> errors,
        bool isTrusted)
    {
        Packs = packs;
        Errors = errors;
        IsTrusted = isTrusted;
        _byId = packs.ToDictionary(pack => pack.Id, StringComparer.Ordinal);
    }

    public IReadOnlyList<GamePack> Packs { get; }

    public IReadOnlyList<string> Errors { get; }

    /// <summary>True only when the module shipped an index and every indexed pack matched its
    /// id, version and SHA-256 exactly. The module signature covers both files.</summary>
    public bool IsTrusted { get; }

    public GamePack? Find(string id) =>
        _byId.TryGetValue(id, out var pack) ? pack : null;

    public static PackCatalog LoadEmbedded(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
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
        return Load(documents, indexJson, requireIndex: true);
    }

    /// <summary>Loads pack documents without an index. Exposed to tests so malformed-pack
    /// isolation is exercised without mutating the module assembly; the resulting catalog is
    /// never trusted for effects.</summary>
    internal static PackCatalog LoadDocuments(
        IEnumerable<(string Name, string Json)> documents) =>
        Load(
            documents.Select(document => (
                document.Name,
                Bytes: Encoding.UTF8.GetBytes(document.Json))),
            indexJson: null,
            requireIndex: false);

    /// <summary>Loads pack documents against an explicit index. Exposed to tests for digest,
    /// version and missing-entry refusals.</summary>
    internal static PackCatalog LoadDocumentsWithIndex(
        IEnumerable<(string Name, string Json)> documents,
        string indexJson) =>
        Load(
            documents.Select(document => (
                document.Name,
                Bytes: Encoding.UTF8.GetBytes(document.Json))),
            indexJson,
            requireIndex: true);

    private static PackCatalog Load(
        IEnumerable<(string Name, byte[] Bytes)> documents,
        string? indexJson,
        bool requireIndex)
    {
        var packs = new List<GamePack>();
        var errors = new List<string>();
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

        var expected = index?.Packs?.ToDictionary(entry => entry.Id, StringComparer.Ordinal);
        foreach (var (name, bytes) in documents)
        {
            try
            {
                var json = Encoding.UTF8.GetString(bytes);
                var pack = JsonSerializer.Deserialize<GamePack>(json, GamePackJson.Options)
                    ?? throw new InvalidDataException("The embedded pack is empty.");
                var validation = pack.Validate();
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
                }
                packs.Add(pack);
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
