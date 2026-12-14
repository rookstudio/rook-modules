using FluentAssertions;
using Re.GameFamilies.Loaders;
using Re.Module.Loaders;
using Re.Module.Thunderstore;

namespace Re.Module.Recipes.Tests;

public sealed class LoaderFamilyTests
{
    [Fact]
    public void EveryFirstPartyDescriptorPrimitiveIsAcceptedByPackValidation()
    {
        foreach (var family in RecipeTestProviders.Families.All)
        {
            RecipeTestProviders.Vocabulary.Validate(FamilyPack(family)).Should().BeEmpty(
                $"the pack for '{family.Primitive}' must accept its descriptor facts");
        }
    }

    [Fact]
    public void A_custom_provider_family_validates_end_to_end()
    {
        var custom = new LoaderFamily(
            "future.loader",
            "future-thunderstore/v1",
            "future.content-profile",
            null,
            "Future",
            "Future/core/Future.dll",
            ["Future"],
            ["Future/log.txt"],
            ["Future/config"],
            (_, _, _, _, _) => []);
        var vocabulary = new PackVocabulary(
            LoaderFamilyRegistry.FromProviders("test", new Provider([custom])),
            RecipeTestProviders.Sources);

        var pack = FamilyPack(custom);

        vocabulary.Validate(pack).Should().BeEmpty();
        vocabulary.IsEffectfulSupported(pack).Should().BeTrue();
        vocabulary.Families.Require(custom.Primitive).Should().BeSameAs(custom);
    }

    [Fact]
    public void PackVocabularyTracksTheRegisteredFamilyDescriptors()
    {
        var withoutMelon = FirstPartyLoaderFamilies.Providers
            .Where(provider => provider is not MelonLoaderProvider)
            .ToArray();
        var withoutMelonRegistry = LoaderFamilyRegistry.FromProviders("test", withoutMelon);
        var primitives = GamePack.KnownPrimitives(
            withoutMelonRegistry.All,
            RecipeTestProviders.Sources.Descriptors);

        primitives.Should().NotContain(
            RecipeTestProviders.Families.Require("melonloader.loader").Primitive);
        primitives.Should().Contain(
            RecipeTestProviders.Families.Require("bepinex5.loader").Primitive);
        GamePack.IsSupportedFamily(
                RecipeTestProviders.Families.Require("melonloader.loader").Family,
                withoutMelonRegistry.All)
            .Should().BeFalse();
        GamePack.IsSupportedFamily(
                RecipeTestProviders.Families.Require("melonloader.loader").Family,
                RecipeTestProviders.Families.All)
            .Should().BeTrue();
    }

    [Fact]
    public void DescriptorProfileVariantsDriveTheRecursiveLayout()
    {
        var v5 = RecipeTestProviders.Families.Require("bepinex5.loader");
        var v6 = RecipeTestProviders.Families.Require("bepinex6.loader");
        var melon = RecipeTestProviders.Families.Require("melonloader.loader");

        v5.ProfileVariant.Should().BeNull();
        v5.RecursiveProfile.Should().BeFalse();
        v6.ProfileVariant.Should().BeNull();
        v6.RecursiveProfile.Should().BeFalse();
        melon.ProfileVariant.Should().Be("recursive");
        melon.RecursiveProfile.Should().BeTrue();
    }

    private static GamePack FamilyPack(LoaderFamily family) => new()
    {
        Schema = 1,
        Kind = GamePack.KindName,
        Family = family.Family,
        Id = "x",
        Version = "1.0.0",
        DisplayName = "X",
        Upstream = new PackUpstream
        {
            Source = ThunderstorePackageSourceProvider.DefaultDescriptor.UpstreamSource,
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
                ThunderstorePackageSourceProvider.DefaultDescriptor.Primitive,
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
        Source = new PackSource
        {
            Kind = ThunderstorePackageSourceProvider.DefaultDescriptor.Kind,
            Community = "x",
        },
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
            TopLevelFiles = family.Preloader.Contains('/', StringComparison.Ordinal)
                ? ["doorstop.ini"]
                : [family.Preloader, "doorstop.ini"],
            AllowedPaths = [family.Preloader, "doorstop.ini"],
        },
        Profile = new PackProfile
        {
            Primitive = family.ProfilePrimitive,
            Variant = family.ProfileVariant ?? string.Empty,
        },
        Launch = new PackLaunch
        {
            Default = "steam-handoff",
            Modes = ["steam-handoff"],
        },
        Provenance = "official-signed",
        Trusted = true,
    };

    private sealed class Provider(IReadOnlyList<LoaderFamily> families) : ILoaderFamilyProvider
    {
        public IReadOnlyList<LoaderFamily> Families { get; } = families;
    }
}
