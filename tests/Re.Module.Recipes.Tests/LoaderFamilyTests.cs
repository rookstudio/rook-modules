using FluentAssertions;
using Re.GameFamilies.Loaders;
using Re.Module.Recipes;

namespace Re.Module.Recipes.Tests;

public sealed class LoaderFamilyTests
{
    [Fact]
    public void EveryDescriptorPrimitiveIsAcceptedByPackValidation()
    {
        foreach (var family in LoaderFamilies.All)
        {
            FamilyPack(family).Validate().Should().BeEmpty(
                $"the pack for '{family.Primitive}' must accept its descriptor facts");
        }
    }

    [Fact]
    public void PackVocabularyTracksTheLoaderFamilyDescriptorSet()
    {
        var withoutMelon = LoaderFamilies.All
            .Where(family => !ReferenceEquals(family, LoaderFamilies.MelonLoader))
            .ToArray();
        var withoutMelonPrimitives = GamePack.KnownPrimitives(withoutMelon);
        withoutMelonPrimitives.Should().NotContain(LoaderFamilies.MelonLoader.Primitive);
        withoutMelonPrimitives.Should().NotContain(LoaderFamilies.MelonLoader.ProfilePrimitive);
        withoutMelonPrimitives.Should().Contain(LoaderFamilies.BepInEx5.Primitive);
        GamePack.IsSupportedFamily(LoaderFamilies.MelonLoader.Family, withoutMelon)
            .Should().BeFalse();
        GamePack.IsSupportedFamily(LoaderFamilies.MelonLoader.Family).Should().BeTrue();

        var added = new LoaderFamily(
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
        var withAdded = LoaderFamilies.All.Append(added).ToArray();
        var withAddedPrimitives = GamePack.KnownPrimitives(withAdded);
        withAddedPrimitives.Should().Contain(added.Primitive);
        withAddedPrimitives.Should().Contain(added.ProfilePrimitive);
        GamePack.IsSupportedFamily(added.Family, withAdded).Should().BeTrue();
    }

    [Fact]
    public void DescriptorProfileVariantsDriveTheRecursiveLayout()
    {
        LoaderFamilies.BepInEx5.ProfileVariant.Should().BeNull();
        LoaderFamilies.BepInEx5.RecursiveProfile.Should().BeFalse();
        LoaderFamilies.BepInEx6.ProfileVariant.Should().BeNull();
        LoaderFamilies.BepInEx6.RecursiveProfile.Should().BeFalse();
        LoaderFamilies.MelonLoader.ProfileVariant.Should().Be("recursive");
        LoaderFamilies.MelonLoader.RecursiveProfile.Should().BeTrue();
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
            Source = "thunderstore-ecosystem",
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
                "thunderstore.source",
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
        Source = new PackSource { Kind = "thunderstore", Community = "x" },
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
            Variant = family.ProfileVariant ?? string.Empty,
        },
        Launch = new PackLaunch
        {
            Default = "steam-handoff",
            Modes = ["steam-handoff"],
        },
        Provenance = "official-signed",
    };
}
