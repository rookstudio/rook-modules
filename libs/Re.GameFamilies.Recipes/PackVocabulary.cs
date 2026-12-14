using System.Runtime.CompilerServices;
using Re.GameFamilies.Content;
using Re.GameFamilies.Loaders;

[assembly: InternalsVisibleTo("Re.Module.Recipes")]
[assembly: InternalsVisibleTo("Re.Module.Recipes.Tests")]

namespace Re.GameFamilies.Recipes;

/// <summary>One immutable validation view of the provider registries. Building it once avoids
/// re-reading and re-sorting the registries for every pack in a parallel catalog load.</summary>
internal sealed class PackValidationSnapshot
{
    public required IReadOnlyList<LoaderFamily> Families { get; init; }
    public required IReadOnlyList<PackageSourceDescriptor> Sources { get; init; }
    public required IReadOnlyDictionary<string, LoaderFamily> FamilyByPrimitive { get; init; }
    public required IReadOnlyDictionary<string, PackageSourceDescriptor> SourceByKind { get; init; }
    public required IReadOnlySet<string> SupportedFamilies { get; init; }
    public required IReadOnlySet<string> KnownPrimitives { get; init; }
    public required IReadOnlyList<string> ProviderErrors { get; init; }
}

/// <summary>The provider catalog every pack is validated against. It is the one place recipes
/// reads loader and package-source facts; a missing provider becomes a diagnostic.</summary>
public sealed record PackVocabulary(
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
    public IReadOnlyList<string> ProviderErrors() => ComputeProviderErrors(Families, Sources);

    internal PackValidationSnapshot CreateValidationSnapshot() =>
        CreateSnapshot(Families, Sources);

    internal static PackValidationSnapshot CreateSnapshot(
        LoaderFamilyRegistry families,
        PackageSourceRegistry sources)
    {
        ArgumentNullException.ThrowIfNull(families);
        ArgumentNullException.ThrowIfNull(sources);
        var familyList = families.All;
        var sourceList = sources.Descriptors;
        var familyByPrimitive = new Dictionary<string, LoaderFamily>(
            familyList.Count, StringComparer.Ordinal);
        var supportedFamilies = new HashSet<string>(StringComparer.Ordinal);
        foreach (var family in familyList)
        {
            familyByPrimitive.TryAdd(family.Primitive, family);
            supportedFamilies.Add(family.Family);
        }

        var sourceByKind = new Dictionary<string, PackageSourceDescriptor>(
            sourceList.Count, StringComparer.Ordinal);
        foreach (var source in sourceList)
            sourceByKind.TryAdd(source.Kind, source);

        return new PackValidationSnapshot
        {
            Families = familyList,
            Sources = sourceList,
            FamilyByPrimitive = familyByPrimitive,
            SourceByKind = sourceByKind,
            SupportedFamilies = supportedFamilies,
            KnownPrimitives = GamePack.KnownPrimitives(familyList, sourceList),
            ProviderErrors = ComputeProviderErrors(
                familyList,
                sourceList,
                families.Rejections,
                sources.Rejections),
        };
    }

    private static IReadOnlyList<string> ComputeProviderErrors(
        LoaderFamilyRegistry families,
        PackageSourceRegistry sources) =>
        ComputeProviderErrors(
            families.All,
            sources.Descriptors,
            families.Rejections,
            sources.Rejections);

    private static IReadOnlyList<string> ComputeProviderErrors(
        IReadOnlyList<LoaderFamily> families,
        IReadOnlyList<PackageSourceDescriptor> sources,
        IReadOnlyList<LoaderFamilyRejection> familyRejections,
        IReadOnlyList<PackageSourceRejection> sourceRejections)
    {
        var errors = new List<string>();
        if (families.Count == 0)
            errors.Add("No loader-family provider is registered; loader primitives cannot be resolved.");
        if (sources.Count == 0)
            errors.Add("No package-source provider is registered; source kinds cannot be resolved.");
        foreach (var rejection in familyRejections)
        {
            errors.Add(
                $"Loader-family provider '{rejection.Primitive}' from '{rejection.Owner}' "
                + $"requires contract {rejection.ActualContractVersion}; this host reads "
                + $"{rejection.ExpectedContractVersion}.");
        }
        foreach (var rejection in sourceRejections)
        {
            errors.Add(
                $"Package-source provider '{rejection.Kind}' from '{rejection.Owner}' "
                + $"requires contract {rejection.ActualContractVersion}; this host reads "
                + $"{rejection.ExpectedContractVersion}.");
        }
        return errors.ToArray();
    }
}
