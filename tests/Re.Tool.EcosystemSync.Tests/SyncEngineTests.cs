using System.Text.Json;
using FluentAssertions;
using Re.GameFamilies.Content;
using Re.GameFamilies.Recipes;

namespace Re.Tool.EcosystemSync.Tests;

public sealed class SyncEngineTests
{
    [Fact]
    public void TheGeneratorConsumesTheFirstPartyProviderRegistries()
    {
        GeneratorProviders.Families.All.Should().NotBeEmpty();
        GeneratorProviders.Families.Find("bepinex5.loader").Should().NotBeNull();
        GeneratorProviders.Families.Find("melonloader.loader").Should().NotBeNull();
        GeneratorProviders.Sources.Descriptors.Should().ContainSingle(descriptor =>
            descriptor.Kind == "thunderstore");
        GeneratorProviders.Sources.Entries.Should().OnlyContain(entry =>
            entry.Owner == "ecosystem-sync");
    }

    private const string Sha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    [Fact]
    public void BuildsASteamHandoffPackWithoutInventingStorage()
    {
        var result = Build(Snapshot(), Loaders(), Overrides());

        result.PackCount.Should().Be(1);
        result.CuratedCount.Should().Be(0);
        result.CatalogOnlyCount.Should().Be(0);
        result.Warnings.Should().BeEmpty();
        var pack = ParsePack(result.Packs["valheim"]);
        pack.Id.Should().Be("valheim");
        pack.Version.Should().Be("1.0.0");
        pack.Upstream.Revision.Should().Be("2026-12-08");
        pack.Launch.Default.Should().Be("steam-handoff");
        pack.Storage.Should().BeNull();
        pack.Requires.Primitives.Should().NotContain("unity.local-low");
        pack.Loader.RootFolder.Should().Be("BepInExPack_Valheim");
        pack.Game.Executables.Should().Equal("valheim.exe");
        GeneratorProviders.Vocabulary.Validate(pack).Should().BeEmpty();
        pack.Art.Should().NotBeNull();
        pack.Art!.Kind.Should().Be(PackArt.KindName);
        pack.Art.Width.Should().Be(32);
        pack.Art.Height.Should().Be(32);
        Convert.FromBase64String(pack.Art.Data).Should().NotBeEmpty();

        var catalog = PackageGameCatalog.Parse(result.Catalog, GeneratorProviders.Source);
        catalog.Errors.Should().BeEmpty();
        catalog.Games.Should().ContainSingle(game =>
            game.Id == "valheim"
            && game.Support == PackageCatalogGame.SupportPack
            && game.PackId == "valheim");
        catalog.Games.Single().Stores.Should().Contain("steam", "892970");
        var state = Json.Parse<StateDocument>(result.State, "state");
        state.Find("valheim")!.Version.Should().Be("1.0.0");
        state.Find("valheim")!.Revision.Should().Be("2026-12-08");
    }

    [Fact]
    public void GeneratedArtIsDeterministicAndDistinctPerGame()
    {
        var first = ParsePack(Build(Snapshot(), Loaders(), Overrides()).Packs["valheim"]);
        var second = ParsePack(Build(Snapshot(), Loaders(), Overrides()).Packs["valheim"]);
        var snapshot = Snapshot() with
        {
            Games = [Game("other"), Game("valheim")],
        };
        var other = ParsePack(Build(snapshot, Loaders(), Overrides()).Packs["other"]);

        first.Art!.Data.Should().Be(second.Art!.Data);
        first.Art.Sha256.Should().Be(second.Art.Sha256);
        first.Art.Data.Should().NotBe(other.Art!.Data);
    }

    [Fact]
    public void AReviewedArtPngReplacesTheGeneratedSprite()
    {
        var png = PackArtFactory.Create("valheim", "Valheim").Data;
        var bytes = Convert.FromBase64String(png);
        var art = new Dictionary<string, byte[]> { ["valheim"] = bytes };

        var pack = ParsePack(Build(Snapshot(), Loaders(), Overrides(), art: art).Packs["valheim"]);

        pack.Art!.Sha256.Should().Be(
            Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)));
        pack.Art.Data.Should().Be(png);
    }

    [Fact]
    public void AnUnreadableArtCacheIsRefused()
    {
        var art = new Dictionary<string, byte[]>
        {
            ["valheim"] = [137, 80, 78, 71, 13, 10, 26, 10],
        };

        Action build = () => Build(Snapshot(), Loaders(), Overrides(), art: art);

        build.Should().Throw<SyncException>().WithMessage("*art cache PNG*");
    }

    [Fact]
    public void AnUnrelatedSnapshotRevisionKeepsThePackIdentityStable()
    {
        var first = Build(Snapshot(), Loaders(), Overrides());
        var state = Json.Parse<StateDocument>(first.State, "state");
        var moved = Snapshot() with { Revision = "2027-01-02", SchemaVersion = "0.3.1" };

        var second = Build(moved, Loaders(), Overrides(), state: state);

        var pack = ParsePack(second.Packs["valheim"]);
        pack.Version.Should().Be("1.0.0");
        pack.Upstream.Revision.Should().Be("2026-12-08");
        Json.Parse<StateDocument>(second.State, "state")
            .Find("valheim")!.Revision.Should().Be("2026-12-08");
    }

    [Fact]
    public void AChangedFactBumpsThePatchAndTakesTheNewRevision()
    {
        var first = Build(Snapshot(), Loaders(), Overrides());
        var state = Json.Parse<StateDocument>(first.State, "state");
        var changed = Snapshot() with
        {
            Revision = "2027-01-02",
            Games =
            [
                Snapshot().Games![0] with { DisplayName = "Valheim (changed)" },
            ],
        };

        var second = Build(changed, Loaders(), Overrides(), state: state);

        var pack = ParsePack(second.Packs["valheim"]);
        pack.Version.Should().Be("1.0.1");
        pack.Upstream.Revision.Should().Be("2027-01-02");
    }

    [Fact]
    public void CatalogOnlyGamesCarryAReason()
    {
        var pin = Loaders().Packages![0];
        var snapshot = Snapshot() with
        {
            Games =
            [
                Snapshot().Games![0],
                Game("unlisted") with { Listed = false },
                Game("store") with
                {
                    Instances =
                    [
                        Instance() with { SteamAppIds = [] },
                    ],
                },
                Game("facts") with
                {
                    Instances =
                    [
                        Instance() with { DataFolder = null },
                    ],
                },
                Game("loader") with
                {
                    Instances =
                    [
                        Instance() with { Loader = "melonloader" },
                    ],
                },
                Game("no-instances") with { Instances = [] },
                Game("no-package") with { LoaderPackage = null },
            ],
        };
        var loaders = Loaders() with
        {
            Packages =
            [
                pin with
                {
                    PackageId = "BepInEx-BepInExPack_IL2CPP",
                    Owner = "BepInEx",
                    Name = "BepInExPack_IL2CPP",
                    RootFolder = "BepInExPack",
                    Status = LoaderPin.StatusUnsupported,
                    Reason = PackageCatalogGame.ReasonLoaderVersion,
                    TopLevelFiles = [],
                    AllowedPaths = [],
                },
                pin,
            ],
        };
        var allGames = snapshot.Games!
            .Append(Game("unsupported-generation") with
            {
                LoaderPackage = "BepInEx-BepInExPack_IL2CPP",
            })
            .OrderBy(game => game.Id, StringComparer.Ordinal)
            .ToArray();
        snapshot = snapshot with { Games = allGames };

        var result = Build(snapshot, loaders, Overrides());

        var catalog = PackageGameCatalog.Parse(result.Catalog, GeneratorProviders.Source).Games
            .ToDictionary(game => game.Id, StringComparer.Ordinal);
        catalog["unlisted"].Reason.Should().Be(PackageCatalogGame.ReasonUnlisted);
        catalog["store"].Reason.Should().Be(PackageCatalogGame.ReasonStore);
        catalog["facts"].Reason.Should().Be(PackageCatalogGame.ReasonFacts);
        catalog["loader"].Reason.Should().Be(PackageCatalogGame.ReasonInstallRules);
        catalog["no-instances"].Reason.Should().Be(PackageCatalogGame.ReasonInstances);
        catalog["no-package"].Reason.Should().Be(PackageCatalogGame.ReasonLoaderPackage);
        catalog["unsupported-generation"].Reason.Should()
            .Be(PackageCatalogGame.ReasonLoaderVersion);
        catalog["valheim"].Support.Should().Be(PackageCatalogGame.SupportPack);
    }

    [Fact]
    public void BuildsARecursiveMelonLoaderPackFromTheCanonicalPackage()
    {
        var snapshot = Snapshot() with
        {
            Games =
            [
                Game("melon") with
                {
                    Loader = "recursive-melonloader",
                    LoaderPackage = null,
                    Instances =
                    [
                        Instance() with { Loader = "recursive-melonloader" },
                    ],
                },
            ],
        };
        var loaders = Loaders() with { Packages = [MelonPin()] };

        var result = Build(snapshot, loaders, Overrides());

        result.PackCount.Should().Be(1);
        var pack = ParsePack(result.Packs["melon"]);
        pack.Family.Should().Be(GeneratorProviders.Families.Require("melonloader.loader").Family);
        pack.Loader.Primitive.Should().Be("melonloader.loader");
        pack.Loader.RootFolder.Should().BeEmpty();
        $"{pack.Loader.Package.Owner}-{pack.Loader.Package.Name}".Should().Be("LavaGang-MelonLoader");
        pack.Loader.TopLevelFiles.Should().Equal("version.dll");
        pack.Profile.Primitive.Should().Be("melonloader.content-profile");
        pack.Profile.Variant.Should().Be("recursive");
        pack.Requires.Primitives.Should().Contain("melonloader.loader");
        pack.Requires.Primitives.Should().Contain("melonloader.content-profile");
        GeneratorProviders.Vocabulary.Validate(pack).Should().BeEmpty();
        PackageGameCatalog.Parse(result.Catalog, GeneratorProviders.Source).Games.Single().Support
            .Should().Be(PackageCatalogGame.SupportPack);
    }

    [Fact]
    public void AnExcludedGameIsCataloguedWithItsReason()
    {
        var overrides = Overrides() with
        {
            Exclude = new Dictionary<string, string>
            {
                ["valheim"] = PackageCatalogGame.ReasonCompiledModule,
            },
        };

        var result = Build(Snapshot(), Loaders(), overrides);

        result.PackCount.Should().Be(0);
        var game = PackageGameCatalog.Parse(result.Catalog, GeneratorProviders.Source)
            .Games.Single(entry => entry.Id == "valheim");
        game.Support.Should().Be(PackageCatalogGame.SupportCatalog);
        game.Reason.Should().Be(PackageCatalogGame.ReasonCompiledModule);
    }

    [Fact]
    public void ACuratedPackStaysEmbeddedAndIsCounted()
    {
        var curatedPack = Json.Text(Pack(version: "3.0.0", revision: "2026-12-01"));
        var overrides = Overrides() with { Curated = ["valheim"] };

        var result = Build(
            Snapshot(),
            Loaders(),
            overrides,
            curated: new Dictionary<string, string> { ["valheim"] = curatedPack });

        result.PackCount.Should().Be(0);
        result.CuratedCount.Should().Be(1);
        result.Packs.Should().NotContainKey("valheim");
        var game = PackageGameCatalog.Parse(result.Catalog, GeneratorProviders.Source)
            .Games.Single(entry => entry.Id == "valheim");
        game.Support.Should().Be(PackageCatalogGame.SupportCurated);
        game.PackId.Should().Be("valheim");
    }

    [Fact]
    public void ACuratedPackThatDoesNotParseIsRefused()
    {
        var overrides = Overrides() with { Curated = ["valheim"] };

        Action build = () => Build(
            Snapshot(),
            Loaders(),
            overrides,
            curated: new Dictionary<string, string> { ["valheim"] = "{}" });

        build.Should().Throw<SyncException>().WithMessage("*pack is invalid*");
    }

    [Fact]
    public void ALoaderWithoutAPinIsRefusedRatherThanHidden()
    {
        var loaders = Loaders() with { Packages = [] };

        Action build = () => Build(Snapshot(), loaders, Overrides());

        build.Should().Throw<SyncException>().WithMessage("*loader pins*");
    }

    [Fact]
    public void NormalizesAGameThatTheCommunitiesObjectOmits()
    {
        const string schema = """
        {
          "schemaVersion": "0.3.0",
          "games": {
            "valheim": {
              "label": "valheim",
              "meta": { "displayName": "Valheim" },
              "r2modman": [
                {
                  "meta": { "displayName": "Valheim" },
                  "internalFolderName": "Valheim",
                  "dataFolderName": "valheim_Data",
                  "distributions": [
                    { "platform": "steam", "identifier": "892970" }
                  ],
                  "exeNames": ["valheim.exe", "valheim.x86_64"],
                  "gameInstanceType": "game",
                  "packageLoader": "bepinex"
                }
              ]
            }
          },
          "communities": {},
          "modloaderPackages": [
            {
              "packageId": "denikson-BepInExPack_Valheim",
              "rootFolder": "BepInExPack_Valheim",
              "loader": "bepinex"
            }
          ]
        }
        """;
        var document = JsonSerializer.Deserialize<SchemaDocument>(
            schema, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

        var snapshot = SnapshotDocument.Normalize(
            document, "2026-12-08", string.Empty, Sha);

        snapshot.Validate().Should().BeEmpty();
        var game = snapshot.Games!.Single();
        game.Id.Should().Be("valheim");
        game.SteamAppIds.Should().Equal(892970U);
        game.LoaderPackage.Should().BeNull(
            "the live loader joiner runs during a refresh, not in pure normalization");
        game.Instances.Single().Executables.Should().Equal("valheim.exe", "valheim.x86_64");
    }

    [Fact]
    public void WorkspaceCheckFindsADriftedPack()
    {
        var root = Path.Combine(
            Path.GetTempPath(), "re-ecosystem-sync-tests", Guid.NewGuid().ToString("n"));
        try
        {
            var workspace = new Workspace(root);
            Directory.CreateDirectory(workspace.PacksDirectory);
            Directory.CreateDirectory(workspace.CatalogDirectory);
            File.WriteAllText(workspace.PackIndexPath, "{}");
            var result = Build(Snapshot(), Loaders(), Overrides());

            workspace.Apply(result, previousState: null, curated: [], TextWriter.Null);
            workspace.Check(result, previousState: null, curated: []).Should().BeEmpty();

            var path = workspace.PackPath("valheim");
            File.WriteAllText(path, File.ReadAllText(path) + " ");
            workspace.Check(result, previousState: null, curated: [])
                .Should().Contain(line => line.Contains("valheim.json"));
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    private static SyncResult Build(
        SnapshotDocument snapshot,
        LoaderDocument loaders,
        OverridesDocument overrides,
        StateDocument? state = null,
        IReadOnlyDictionary<string, string>? curated = null,
        IReadOnlyDictionary<string, byte[]>? art = null) =>
        SyncEngine.Build(
            snapshot,
            loaders,
            overrides,
            curated ?? new Dictionary<string, string>(),
            state,
            art);

    private static GamePack ParsePack(string json) =>
        JsonSerializer.Deserialize<GamePack>(json, GamePackJson.Options)!;

    private static SnapshotDocument Snapshot() => new()
    {
        Schema = SnapshotDocument.SupportedSchema,
        Source = SnapshotDocument.SourceName,
        Url = SnapshotDocument.DefaultUrl,
        Revision = "2026-12-08",
        SchemaVersion = "0.3.0",
        LastModified = "2026-12-08",
        Sha256 = Sha,
        Games = [Game("valheim")],
        Loaders =
        [
            new SnapshotLoader
            {
                PackageId = "denikson-BepInExPack_Valheim",
                Owner = "denikson",
                Name = "BepInExPack_Valheim",
                Loader = "bepinex",
                RootFolder = "BepInExPack_Valheim",
            },
        ],
    };

    private static SnapshotGame Game(string id) => new()
    {
        Id = id,
        DisplayName = id == "valheim" ? "Valheim" : id,
        Listed = true,
        SteamAppIds = [892970],
        AutolistPackageIds = [],
        LoaderPackage = "denikson-BepInExPack_Valheim",
        Loader = "bepinex",
        Instances = [Instance()],
    };

    private static SnapshotInstance Instance() => new()
    {
        Type = "game",
        DisplayName = "Valheim",
        Loader = "bepinex",
        SteamAppIds = [892970],
        Executables = ["valheim.exe"],
        DataFolder = "valheim_Data",
        InternalFolder = "Valheim",
    };

    private static LoaderDocument Loaders() => new()
    {
        Schema = LoaderDocument.SupportedSchema,
        Packages =
        [
            new LoaderPin
            {
                PackageId = "denikson-BepInExPack_Valheim",
                Owner = "denikson",
                Name = "BepInExPack_Valheim",
                Version = "5.4.2360",
                Sha256 = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
                RootFolder = "BepInExPack_Valheim",
                Primitive = "bepinex5.loader",
                Preloader = "BepInEx/core/BepInEx.Preloader.dll",
                TopLevelFiles = ["doorstop_config.ini"],
                AllowedPaths =
                [
                    "BepInEx/core/BepInEx.Preloader.dll",
                    "doorstop_config.ini",
                ],
            },
        ],
    };

    private static LoaderPin MelonPin() => new()
    {
        PackageId = "LavaGang-MelonLoader",
        Owner = "LavaGang",
        Name = "MelonLoader",
        Version = "0.7.3",
        Sha256 = "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc",
        RootFolder = string.Empty,
        Primitive = "melonloader.loader",
        Preloader = "MelonLoader/net6/MelonLoader.dll",
        TopLevelFiles = ["version.dll"],
        AllowedPaths =
        [
            "MelonLoader/net6/MelonLoader.dll",
            "version.dll",
        ],
    };

    private static OverridesDocument Overrides() => new()
    {
        Schema = OverridesDocument.SupportedSchema,
        Curated = [],
        Exclude = new Dictionary<string, string>(),
        Loaders = new Dictionary<string, string>(),
        Storage = new Dictionary<string, StorageOverride>(),
    };

    private static GamePack Pack(string version, string revision) => new()
    {
        Schema = GamePack.SupportedSchema,
        Kind = GamePack.KindName,
        Family = GeneratorProviders.Families.Require("bepinex5.loader").Family,
        Id = "valheim",
        Version = version,
        DisplayName = "Valheim",
        Upstream = new PackUpstream
        {
            Source = SnapshotDocument.SourceName,
            Revision = revision,
            Label = "valheim",
        },
        Requires = new PackRequires
        {
            MinRuntime = 1,
            Primitives =
            [
                "steam.discover",
                "steam.handoff",
                "bepinex5.loader",
                "thunderstore.source",
                "bepinex.content-profile",
            ],
        },
        Game = new PackGame
        {
            Stores = [new PackStore { Kind = "steam", AppId = 892970 }],
            ProcessNames = ["valheim.exe"],
            Executables = ["valheim.exe"],
            UserDataFolder = "valheim_Data",
            StorageKey = "valheim",
        },
        Source = new PackSource { Kind = "thunderstore", Community = "valheim" },
        Loader = new PackLoader
        {
            Primitive = "bepinex5.loader",
            Package = new PackLoaderPackage
            {
                Owner = "denikson",
                Name = "BepInExPack_Valheim",
                Version = "5.4.2360",
                Sha256 = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
            },
            RootFolder = "BepInExPack_Valheim",
            TopLevelFiles = ["doorstop_config.ini"],
            AllowedPaths =
            [
                "BepInEx/core/BepInEx.Preloader.dll",
                "doorstop_config.ini",
            ],
        },
        Profile = new PackProfile { Primitive = "bepinex.content-profile" },
        Launch = new PackLaunch
        {
            Default = "steam-handoff",
            Modes = ["steam-handoff"],
        },
        Provenance = "official-signed",
    };
}
