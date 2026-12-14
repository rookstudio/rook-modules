using FluentAssertions;
using Re.GameFamilies.Content;
using Re.GameFamilies.Loaders;

namespace Re.Module.Recipes.Tests;

/// <summary>A composition chooses provider families; a pack is validated against those
/// registries instead of a closed source or loader list.</summary>
public sealed class ProviderContractTests
{
    [Fact]
    public void A_custom_package_source_kind_is_accepted_and_not_special_cased()
    {
        var descriptor = new PackageSourceDescriptor(
            "custom-store",
            "custom-store.source",
            "custom-store-ecosystem",
            "Custom store",
            "Package metadata",
            "https://store.example.invalid",
            "custom-store-catalog",
            []);
        var sources = PackageSourceRegistry.FromProviders(
            "test",
            new SourceProvider(descriptor));
        var vocabulary = new PackVocabulary(RecipeTestProviders.Families, sources);

        var pack = Pack(descriptor.Kind, descriptor.Primitive, descriptor.UpstreamSource);

        vocabulary.Validate(pack).Should().BeEmpty();
        vocabulary.IsEffectfulSupported(pack).Should().BeTrue();
        vocabulary.Source(pack).Should().BeSameAs(descriptor);
    }

    [Fact]
    public void A_custom_loader_family_is_accepted_and_not_special_cased()
    {
        var family = new LoaderFamily(
            "custom.loader",
            "custom-store/v1",
            "custom.content-profile",
            null,
            "Custom loader",
            "Custom/core/loader.dll",
            ["Custom"],
            ["Custom/loader.log"],
            ["Custom/config"],
            (_, _, _, _, _) => [])
        {
            ProfileContentRoot = "Custom",
            ProfileContentDirectories = ["Mods"],
            ConfigRelativePath = "Custom/config/settings.cfg",
        };
        var families = LoaderFamilyRegistry.FromProviders(
            "test",
            new LoaderFamilyProvider([family]));
        var sources = PackageSourceRegistry.FromProviders(
            "test",
            new SourceProvider(RecipeTestProviders.Sources.Descriptors[0]));
        var vocabulary = new PackVocabulary(families, sources);
        var pack = Pack(
            RecipeTestProviders.Sources.Descriptors[0].Kind,
            RecipeTestProviders.Sources.Descriptors[0].Primitive,
            RecipeTestProviders.Sources.Descriptors[0].UpstreamSource,
            family);

        vocabulary.Validate(pack).Should().BeEmpty();
        vocabulary.IsEffectfulSupported(pack).Should().BeTrue();
        vocabulary.Families.Require("custom.loader").ProfileContentDirectories
            .Should().Equal("Mods");
    }

    [Fact]
    public void A_missing_provider_is_a_diagnostic_not_a_crash()
    {
        var vocabulary = PackVocabulary.Empty;
        var pack = Pack("custom-store", "custom-store.source", "custom-store-ecosystem");

        vocabulary.ProviderErrors().Should().Contain(error => error.Contains("loader-family"));
        vocabulary.ProviderErrors().Should().Contain(error => error.Contains("package-source"));
        vocabulary.Validate(pack).Should().Contain(error =>
            error.Contains("not a registered package source kind"));
        vocabulary.Validate(pack).Should().Contain(error =>
            error.Contains("not a supported family"));
        vocabulary.IsEffectfulSupported(pack).Should().BeFalse();

        var catalog = PackCatalog.LoadEmbedded(
            typeof(RecipesModule).Assembly,
            vocabulary);
        catalog.Packs.Should().NotBeEmpty("packs stay visible for a diagnostic");
        catalog.Errors.Should().Contain(error => error.Contains("loader-family"));
        catalog.IsTrusted.Should().BeFalse();
    }

    [Fact]
    public void A_provider_contract_mismatch_is_a_diagnostic_not_a_half_read_registry()
    {
        var family = new LoaderFamily(
            "future.loader",
            "future/v1",
            "future.profile",
            null,
            "Future loader",
            "Future/preloader.dll",
            ["Future"],
            ["Future/loader.log"],
            ["Future/config"],
            (_, _, _, _, _) => []);
        var descriptor = new PackageSourceDescriptor(
            "future-store",
            "future-store.source",
            "future-ecosystem",
            "Future store",
            "Package metadata",
            "https://store.example.invalid",
            "future-catalog",
            []);
        var families = LoaderFamilyRegistry.FromProviders(
            "test",
            new LoaderFamilyProvider([family], contractVersion: 2));
        var sources = PackageSourceRegistry.FromProviders(
            "test",
            new SourceProvider(descriptor, contractVersion: 2));
        var vocabulary = new PackVocabulary(families, sources);

        families.All.Should().BeEmpty();
        sources.Descriptors.Should().BeEmpty();
        families.Rejections.Should().ContainSingle()
            .Which.Primitive.Should().Be("future.loader");
        sources.Rejections.Should().ContainSingle()
            .Which.Kind.Should().Be("future-store");
        vocabulary.ProviderErrors().Should().Contain(error =>
            error.Contains("future.loader", StringComparison.Ordinal)
            && error.Contains("contract 2", StringComparison.Ordinal));
        vocabulary.ProviderErrors().Should().Contain(error =>
            error.Contains("future-store", StringComparison.Ordinal)
            && error.Contains("contract 2", StringComparison.Ordinal));
    }

    private static GamePack Pack(
        string sourceKind,
        string sourcePrimitive,
        string upstream,
        LoaderFamily? family = null)
    {
        family ??= RecipeTestProviders.Families.Require("bepinex5.loader");
        return new GamePack
        {
            Schema = 1,
            Kind = GamePack.KindName,
            Family = family.Family,
            Id = "x",
            Version = "1.0.0",
            DisplayName = "X",
            Upstream = new PackUpstream
            {
                Source = upstream,
                Revision = "2026-12-13",
                Label = "x",
            },
            Requires = new PackRequires
            {
                MinRuntime = 1,
                Primitives =
                [
                    "steam.discover",
                    "steam.handoff",
                    sourcePrimitive,
                    family.Primitive,
                    family.ProfilePrimitive,
                ],
            },
            Game = new PackGame
            {
                Stores = [new PackStore { Kind = "steam", AppId = 1 }],
                ProcessNames = ["x"],
                Executables = ["x.exe"],
                UserDataFolder = "x_Data",
                StorageKey = "x",
            },
            Source = new PackSource { Kind = sourceKind, Community = "x" },
            Loader = new PackLoader
            {
                Primitive = family.Primitive,
                Package = new PackLoaderPackage
                {
                    Owner = "Owner",
                    Name = "Loader",
                    Version = "1.0.0",
                    Sha256 = new string('a', 64),
                },
                TopLevelFiles = ["doorstop.ini"],
                AllowedPaths = [family.Preloader, "doorstop.ini"],
            },
            Profile = new PackProfile
            {
                Primitive = family.ProfilePrimitive,
                Variant = string.Empty,
            },
            Launch = new PackLaunch
            {
                Default = "steam-handoff",
                Modes = ["steam-handoff"],
            },
            Provenance = "official-signed",
            Trusted = true,
        };
    }

    private sealed class LoaderFamilyProvider(
        IReadOnlyList<LoaderFamily> families,
        int contractVersion = LoaderFamilyRegistry.SupportedContractVersion)
        : ILoaderFamilyProvider
    {
        public IReadOnlyList<LoaderFamily> Families { get; } = families;

        public int ContractVersion => contractVersion;
    }

    private sealed class SourceProvider(
        PackageSourceDescriptor descriptor,
        int contractVersion = PackageSourceRegistry.SupportedContractVersion)
        : IPackageSourceProvider
    {
        public PackageSourceDescriptor Descriptor { get; } = descriptor;

        public int ContractVersion => contractVersion;

        public PackageGameCatalog Catalog { get; } = PackageGameCatalog.Empty();

        public IPackageSource? Open(string community) => null;
    }
}
