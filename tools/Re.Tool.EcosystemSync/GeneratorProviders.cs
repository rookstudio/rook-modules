using Re.GameFamilies.Content;
using Re.GameFamilies.Loaders;
using Re.Module.Loaders;
using Re.GameFamilies.Recipes;
using Re.Module.Thunderstore;

namespace Re.Tool.EcosystemSync;

/// <summary>The providers the generator deliberately composes. It may name first-party providers;
/// it never reads a closed static list or a recipe internal.</summary>
internal static class GeneratorProviders
{
    public static LoaderFamilyRegistry Families { get; } =
        FirstPartyLoaderFamilies.CreateRegistry("ecosystem-sync");

    public static PackageSourceRegistry Sources { get; } =
        PackageSourceRegistry.FromProviders(
            "ecosystem-sync",
            new ThunderstorePackageSourceProvider(
                ThunderstorePackageSourceProvider.DefaultDescriptor,
                PackageGameCatalog.Empty()));

    public static PackageSourceDescriptor Source { get; } =
        ThunderstorePackageSourceProvider.DefaultDescriptor;

    public static PackVocabulary Vocabulary { get; } = new(Families, Sources);
}
