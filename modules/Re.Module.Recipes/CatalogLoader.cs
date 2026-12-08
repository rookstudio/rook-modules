using System.Reflection;
using System.Text;
using Re.GameFamilies.Thunderstore;

namespace Re.Module.Recipes;

/// <summary>Reads the embedded Thunderstore game catalog. A missing or malformed catalog is a
/// diagnostic; it never hides packs or blocks a command tree.</summary>
internal static class CatalogLoader
{
    private const string ResourceSuffix = ".catalog.thunderstore.json";

    public static ThunderstoreCatalog LoadEmbedded(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        var name = assembly.GetManifestResourceNames()
            .FirstOrDefault(resource => resource.EndsWith(
                ResourceSuffix, StringComparison.Ordinal));
        if (name is null)
        {
            return ThunderstoreCatalog.Empty(
                "The embedded Thunderstore game catalog is missing.");
        }
        using var stream = assembly.GetManifestResourceStream(name);
        if (stream is null)
        {
            return ThunderstoreCatalog.Empty(
                $"The embedded Thunderstore game catalog '{name}' is unavailable.");
        }
        using var reader = new StreamReader(
            stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false);
        return ThunderstoreCatalog.Parse(reader.ReadToEnd());
    }
}
