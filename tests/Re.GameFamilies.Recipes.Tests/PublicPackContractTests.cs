using System.Text.Json;
using FluentAssertions;
using Re.Product;

namespace Re.GameFamilies.Recipes.Tests;

/// <summary>The pack contract is consumable by a project that references only the shared
/// library: no Recipes module, no generator, no internal friend assembly.</summary>
public sealed class PublicPackContractTests
{
    [Fact]
    public void AContractOnlyProjectCanBuildValidateAndSerializeAPack()
    {
        var source = new TestSourceProvider();
        var vocabulary = new PackVocabulary(
            new LoaderFamilyRegistry([Family()], "test"),
            PackageSourceRegistry.FromProviders("test", source));

        var pack = Pack();
        vocabulary.Validate(pack).Should().BeEmpty();
        vocabulary.IsEffectfulSupported(pack).Should().BeTrue();

        var json = JsonSerializer.Serialize(pack, GamePackJson.Options);
        var parsed = JsonSerializer.Deserialize<GamePack>(json, GamePackJson.Options);

        parsed.Should().NotBeNull();
        parsed!.Id.Should().Be("public-contract");
        parsed.Source.Kind.Should().Be(TestSourceProvider.Descriptor.Kind);
        typeof(GamePack).Assembly.GetName().Name.Should().Be("Re.GameFamilies.Recipes");
    }

    private static LoaderFamily Family() => new(
        "test.loader",
        "test/v1",
        "test.profile",
        null,
        "Test loader",
        "Loader/preloader.dll",
        ["Loader"],
        ["Loader/loader.log"],
        ["Loader/config"],
        (_, _, _, _, _) => []) { ConfigRelativePath = "Loader/config/settings.cfg" };

    private static GamePack Pack() => new()
    {
        Schema = GamePack.SupportedSchema,
        Kind = GamePack.KindName,
        Family = "test/v1",
        Id = "public-contract",
        Version = "1.0.0",
        DisplayName = "Public contract",
        Upstream = new PackUpstream
        {
            Source = TestSourceProvider.Descriptor.UpstreamSource,
            Revision = "1",
            Label = "test",
        },
        Requires = new PackRequires
        {
            MinRuntime = GamePack.SupportedRuntime,
            Primitives = ["test.loader", "test.profile", "test.source", "steam.handoff"],
        },
        Game = new PackGame
        {
            Stores = [new PackStore { Kind = "steam", AppId = 1 }],
            ProcessNames = ["public-contract"],
            Executables = ["public-contract.exe"],
            UserDataFolder = "public-contract_Data",
            StorageKey = "public-contract",
        },
        Source = new PackSource { Kind = "test", Community = "public-contract" },
        Loader = new PackLoader
        {
            Primitive = "test.loader",
            Package = new PackLoaderPackage
            {
                Owner = "owner",
                Name = "loader",
                Version = "1.0.0",
                Sha256 = new string('a', 64),
            },
            TopLevelFiles = ["doorstop.ini"],
            AllowedPaths = ["doorstop.ini", "Loader/preloader.dll"],
        },
        Profile = new PackProfile { Primitive = "test.profile" },
        Launch = new PackLaunch { Default = "steam-handoff", Modes = ["steam-handoff"] },
        Provenance = "official-signed",
        Trusted = true,
    };

    private sealed class TestSourceProvider : IPackageSourceProvider
    {
        public static readonly PackageSourceDescriptor Descriptor = new(
            "test",
            "test.source",
            "test/v1",
            "Test source",
            "Test source",
            "https://example.invalid",
            "test-catalog",
            []);

        public PackageGameCatalog Catalog => PackageGameCatalog.Empty();

        public IPackageSource? Open(string community) => null;

        PackageSourceDescriptor IPackageSourceProvider.Descriptor => Descriptor;
    }
}
