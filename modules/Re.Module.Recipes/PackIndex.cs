using System.Text.Json;
using System.Text.Json.Serialization;
using Re.GameKit;

namespace Re.Module.Recipes;

/// <summary>The digest index embedded beside the official packs. The index and the packs it names
/// are both covered by the module manifest's signature, so the loader accepts an effectful pack
/// only when its bytes match the index that the signed module shipped.</summary>
internal sealed record PackIndex
{
    public const int SupportedSchema = 1;

    public int Schema { get; init; }
    public IReadOnlyList<PackIndexEntry>? Packs { get; init; }

    public IReadOnlyList<string> Validate(bool requireFile = false)
    {
        var errors = new List<string>();
        if (Schema != SupportedSchema)
            errors.Add($"pack index schema {Schema} is not {SupportedSchema}");
        if (Packs is null || Packs.Count == 0)
        {
            errors.Add("pack index lists no packs");
            return errors;
        }
        if (Packs.Count > 1024)
            errors.Add("pack index lists too many packs");

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in Packs)
        {
            if (entry is null)
            {
                errors.Add("pack index contains a null entry");
                continue;
            }
            if (!GamePack.IsSlug(entry.Id))
                errors.Add($"pack index id '{entry.Id}' is not a lowercase pack id");
            if (!GamePack.IsVersion(entry.Version))
                errors.Add($"pack index version '{entry.Version}' is not semantic version text");
            if (!IsSha256(entry.Sha256))
                errors.Add($"pack index digest for '{entry.Id}' is not lowercase SHA-256");
            if (requireFile
                && (string.IsNullOrWhiteSpace(entry.File)
                    || !PathSafety.TryFileStem(entry.File, 128, out _)))
            {
                errors.Add($"pack index file for '{entry.Id}' is not a safe basename");
            }
            if (!seen.Add(entry.Id))
                errors.Add($"pack index lists '{entry.Id}' more than once");
        }

        return errors;
    }

    private static bool IsSha256(string value) =>
        value.Length == 64
        && value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');
}

internal sealed record PackIndexEntry
{
    public string Id { get; init; } = string.Empty;
    public string Version { get; init; } = string.Empty;
    public string Sha256 { get; init; } = string.Empty;

    /// <summary>The pack document's basename for a separately shipped feed. Embedded packs are
    /// resources and leave it empty.</summary>
    public string? File { get; init; }
}

internal static class PackIndexJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        ReadCommentHandling = JsonCommentHandling.Disallow,
        AllowTrailingCommas = false,
    };
}
