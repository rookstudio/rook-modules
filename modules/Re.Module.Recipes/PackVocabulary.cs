using Re.GameFamilies.Content;
using Re.GameFamilies.Loaders;

namespace Re.Module.Recipes;

/// <summary>The provider catalog every pack is validated against. It is the one place recipes
/// reads loader and package-source facts; a missing provider becomes a diagnostic.</summary>
internal sealed record PackVocabulary(
    LoaderFamilyRegistry Families,
    PackageSourceRegistry Sources)
{
    /// <summary>A vocabulary with no providers, used when the composition did not supply the
    /// first-party modules.</summary>
    public static PackVocabulary Empty { get; } = new(
        new LoaderFamilyRegistry(),
        new PackageSourceRegistry());

    /// <summary>Validates one pack against the registered providers.</summary>
    public IReadOnlyList<string> Validate(GamePack pack)
    {
        ArgumentNullException.ThrowIfNull(pack);
        return pack.Validate(Families, Sources);
    }

    /// <summary>Whether the pack's loader and source families are both registered.</summary>
    public bool IsEffectfulSupported(GamePack pack)
    {
        ArgumentNullException.ThrowIfNull(pack);
        return pack.IsEffectfulSupported(Families, Sources);
    }

    /// <summary>The registered source descriptor a pack selects, or null.</summary>
    public PackageSourceDescriptor? Source(GamePack pack)
    {
        ArgumentNullException.ThrowIfNull(pack);
        return Sources.FindDescriptor(pack.Source.Kind);
    }

    /// <summary>A composition that registered no loader provider is invalid for effectful packs.</summary>
    public IReadOnlyList<string> ProviderErrors()
    {
        var errors = new List<string>();
        if (Families.All.Count == 0)
            errors.Add("No loader-family provider is registered; loader primitives cannot be resolved.");
        if (Sources.Descriptors.Count == 0)
            errors.Add("No package-source provider is registered; source kinds cannot be resolved.");
        return errors;
    }
}
