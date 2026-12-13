using Re.GameFamilies.Content;

namespace Re.GameFamilies.Thunderstore;

/// <summary>The Thunderstore spelling of a package identity. Parsing is owned by the neutral
/// package-spec contract so a second package grammar cannot drift from it.</summary>
public sealed record ThunderstorePackageSpec(
    string Namespace,
    string Name,
    string? Version,
    string Raw)
{
    /// <summary>The canonical <c>Namespace/Name</c> key.</summary>
    public string Key => $"{Namespace}/{Name}";

    /// <summary>The canonical <c>Namespace-Name</c> full name.</summary>
    public string FullName => $"{Namespace}-{Name}";

    /// <summary>Parses one package spelling, or throws with an actionable diagnostic.</summary>
    public static ThunderstorePackageSpec Parse(string? text)
    {
        if (TryParse(text, out var spec))
            return spec;
        throw new FormatException(
            $"'{text}' is not a Thunderstore package. Use Namespace/Name, Namespace-Name, "
            + "or Namespace/Name@version.");
    }

    /// <summary>Tries to parse one package spelling without a search fallback.</summary>
    public static bool TryParse(string? text, out ThunderstorePackageSpec spec)
    {
        if (PackageSpec.TryParse(text, out var neutral))
        {
            spec = new ThunderstorePackageSpec(
                neutral.Namespace, neutral.Name, neutral.Version, neutral.Raw);
            return true;
        }
        spec = null!;
        return false;
    }

    /// <summary>The neutral package spec this identity maps to.</summary>
    public PackageSpec ToNeutral() => new(Namespace, Name, Version, Raw);
}
