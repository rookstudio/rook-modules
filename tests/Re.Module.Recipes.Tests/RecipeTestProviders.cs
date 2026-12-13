using Re.GameFamilies.Content;
using Re.GameFamilies.Loaders;
using Re.GameFamilies.Thunderstore;
using Re.Module.Loaders;
using Re.Module.Thunderstore;

namespace Re.Module.Recipes.Tests;

/// <summary>The first-party providers a recipe test composes deliberately, plus the adapter that
/// lets a fake Thunderstore client satisfy the neutral package-source contract.</summary>
internal static class RecipeTestProviders
{
    public static LoaderFamilyRegistry Families { get; } =
        FirstPartyLoaderFamilies.CreateRegistry("recipes-tests");

    public static PackageSourceRegistry Sources { get; } =
        PackageSourceRegistry.FromProviders(
            "recipes-tests",
            new ThunderstorePackageSourceProvider(
                ThunderstorePackageSourceProvider.DefaultDescriptor,
                PackageGameCatalog.Empty()));

    public static PackVocabulary Vocabulary { get; } = new(Families, Sources);

    public static PackageSourceRegistry SourcesWithEmbeddedCatalog =>
        PackageSourceRegistry.FromProviders(
            "recipes-tests",
            new ThunderstorePackageSourceProvider(
                ThunderstorePackageSourceProvider.DefaultDescriptor,
                ThunderstorePackageSourceProvider.LoadEmbeddedCatalog()));

    public static PackVocabulary WithCatalog(PackageGameCatalog catalog) =>
        new(
            Families,
            PackageSourceRegistry.FromProviders(
                "recipes-tests",
                new ThunderstorePackageSourceProvider(
                    ThunderstorePackageSourceProvider.DefaultDescriptor,
                    catalog)));

    public static IPackageSource Source(IThunderstoreClient client) =>
        new ThunderstorePackageSource("test", client);
}
