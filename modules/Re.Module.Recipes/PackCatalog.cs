using System.Reflection;
using System.Text;
using System.Text.Json;

namespace Re.Module.Recipes;

/// <summary>The validated set of packs embedded in this module. A malformed pack is a diagnostic,
/// not a reason to hide the other packs.</summary>
internal sealed class PackCatalog
{
    private readonly Dictionary<string, GamePack> _byId;

    private PackCatalog(
        IReadOnlyList<GamePack> packs,
        IReadOnlyList<string> errors)
    {
        Packs = packs;
        Errors = errors;
        _byId = packs.ToDictionary(pack => pack.Id, StringComparer.Ordinal);
    }

    public IReadOnlyList<GamePack> Packs { get; }

    public IReadOnlyList<string> Errors { get; }

    public GamePack? Find(string id) =>
        _byId.TryGetValue(id, out var pack) ? pack : null;

    public static PackCatalog LoadEmbedded(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        var packs = new List<GamePack>();
        var errors = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var resource in assembly.GetManifestResourceNames()
                     .Where(name => name.Contains(".packs.", StringComparison.Ordinal)
                         && name.EndsWith(".json", StringComparison.Ordinal))
                     .Order(StringComparer.Ordinal))
        {
            using var stream = assembly.GetManifestResourceStream(resource);
            if (stream is null)
            {
                errors.Add($"{resource}: the embedded pack stream is unavailable.");
                continue;
            }
            AddPack(stream, resource, packs, errors, seen);
        }

        return Build(packs, errors);
    }

    /// <summary>Loads pack documents from streams. Exposed to tests so malformed-pack isolation
    /// is exercised without mutating the module assembly.</summary>
    internal static PackCatalog LoadDocuments(
        IEnumerable<(string Name, string Json)> documents)
    {
        ArgumentNullException.ThrowIfNull(documents);
        var packs = new List<GamePack>();
        var errors = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (name, json) in documents)
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
            AddPack(stream, name, packs, errors, seen);
        }
        return Build(packs, errors);
    }

    private static void AddPack(
        Stream stream,
        string resource,
        List<GamePack> packs,
        List<string> errors,
        HashSet<string> seen)
    {
        try
        {
            var pack = JsonSerializer.Deserialize<GamePack>(stream, GamePackJson.Options)
                ?? throw new InvalidDataException("The embedded pack is empty.");
            var validation = pack.Validate();
            if (validation.Count > 0)
            {
                errors.Add($"{resource}: {string.Join("; ", validation)}");
                return;
            }
            if (!seen.Add(pack.Id))
            {
                errors.Add($"{resource}: duplicate pack id '{pack.Id}'.");
                return;
            }
            packs.Add(pack);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // A malformed pack is one diagnostic. A pack must never take down the
            // catalog or hide the other packs.
            errors.Add($"{resource}: {exception.Message}");
        }
    }

    private static PackCatalog Build(List<GamePack> packs, List<string> errors)
    {
        if (packs.Count == 0 && errors.Count == 0)
            errors.Add("No embedded game packs were found.");
        return new PackCatalog(
            packs.OrderBy(pack => pack.Id, StringComparer.Ordinal).ToArray(),
            errors);
    }
}
