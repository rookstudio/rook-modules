using Re.Module.Thunderstore;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Re.Module.Recipes;
using Re.Module.Sdk;
using Re.Platform;
using Re.Platform.Local;

namespace Re.Module.Recipes.Tests;

public sealed class PackCatalogTests
{
    [Fact]
    public void EmbeddedPacksLoadAndValidate()
    {
        var catalog = PackCatalog.LoadEmbedded(typeof(RecipesModule).Assembly, RecipeTestProviders.Vocabulary);

        catalog.Errors.Should().BeEmpty();
        catalog.IsTrusted.Should().BeTrue();
        catalog.Packs.Select(pack => pack.Id).Should().Contain(["repo", "valheim"]);
        var repo = catalog.Find("repo")!;
        repo.Family.Should().Be("bepinex-thunderstore/v1");
        RecipeTestProviders.Vocabulary.IsEffectfulSupported(repo).Should().BeTrue();
        repo.Loader.AllowedPaths.Should().Contain("BepInEx/core/BepInEx.Preloader.dll");
        repo.Loader.AllowedPaths.Should().NotContain("REPO.exe");
        repo.Game.StorageKey.Should().Be("repo");
        var valheim = catalog.Find("valheim")!;
        RecipeTestProviders.Vocabulary.IsEffectfulSupported(valheim).Should().BeTrue();
        valheim.Game.StorageKey.Should().Be("valheim");
        valheim.Launch.Script.Should().Be("start_game_bepinex.sh");
    }

    [Fact]
    public void LookupsResolveEverySortedPackAndRegistration()
    {
        var valid = ValidPack();
        GamePack Pack(string id) => valid with
        {
            Id = id,
            Game = valid.Game with { StorageKey = id },
        };
        var catalog = PackCatalog.LoadDocuments(
        [
            ("z.json", JsonSerializer.Serialize(Pack("z"), GamePackJson.Options)),
            ("a.json", JsonSerializer.Serialize(Pack("a"), GamePackJson.Options)),
            ("m.json", JsonSerializer.Serialize(Pack("m"), GamePackJson.Options)),
        ],
        RecipeTestProviders.Vocabulary);

        catalog.Packs.Select(pack => pack.Id).Should().Equal("a", "m", "z");
        catalog.Registrations.Select(registration => registration.Id).Should().Equal("a", "m", "z");
        foreach (var id in new[] { "a", "m", "z" })
        {
            catalog.Find(id)!.Id.Should().Be(id);
            catalog.FindRegistration(id)!.Id.Should().Be(id);
        }
        catalog.Find("missing").Should().BeNull();
        catalog.FindRegistration("missing").Should().BeNull();
    }

    [Fact]
    public void CuratedPacksCarryAValidatedSignedIcon()
    {
        var catalog = PackCatalog.LoadEmbedded(typeof(RecipesModule).Assembly, RecipeTestProviders.Vocabulary);
        foreach (var id in new[] { "repo", "valheim" })
        {
            var art = catalog.Find(id)!.Art;
            art.Should().NotBeNull();
            art!.Validate().Should().BeEmpty();
            art.Kind.Should().Be(PackArt.KindName);
            art.Data.Should().NotBeNullOrWhiteSpace();
        }
    }

    [Fact]
    public void EmbeddedPackIgnoresExternalAdmissionRevocation()
    {
        var catalog = PackCatalog.LoadEmbedded(typeof(RecipesModule).Assembly, RecipeTestProviders.Vocabulary);
        var runtime = new RecipeRuntime(
            new ProductPaths("data", "config", "cache"),
            new ModuleOptions(false, null, new Dictionary<string, string>()),
            catalog,
            RecipeTestProviders.WithCatalog(
                ThunderstorePackageSourceProvider.LoadEmbeddedCatalog()),
            new HttpClient(),
            processes: null,
            allowEffects: true,
            admission: new RevokingAdmission(),
            stores: RecipeTestProviders.Stores());
        var repo = catalog.Find("repo")!;

        runtime.EffectfulRefusal(repo).Should().BeNull();

        var external = repo with
        {
            Trusted = true,
            External = true,
            AdmissionDigest = new string('a', 64),
        };
        runtime.EffectfulRefusal(external).Should().Contain("revoked");
    }

    private sealed class RevokingAdmission : Re.Product.IPackAdmission
    {
        public string? VerifyDocument(byte[] document, string? signatureBase64) => null;

        public string? RevocationReason(string id, string version, string sha256) =>
            "is revoked by the test fixture";
    }

    [Fact]
    public void DirectLaunchEnvironmentExcludesLoaderHooks()
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["PATH"] = "/usr/bin",
            ["HOME"] = "/home/tester",
            ["LD_PRELOAD"] = "/tmp/evil.so",
            ["BASH_ENV"] = "/tmp/evil.sh",
            ["DYLD_INSERT_LIBRARIES"] = "/tmp/evil.dylib",
            ["PYTHONPATH"] = "/tmp/evil",
        };

        var safe = RecipeRuntime.SafeEnvironment(name => values.GetValueOrDefault(name));

        safe.Should().Contain("PATH", "/usr/bin");
        safe.Should().Contain("HOME", "/home/tester");
        safe.Keys.Should().NotContain(["LD_PRELOAD", "BASH_ENV", "DYLD_INSERT_LIBRARIES", "PYTHONPATH"]);
    }

    [Fact]
    public void ValheimDirectScriptPlanUsesTheLoaderScript()
    {
        var catalog = PackCatalog.LoadEmbedded(typeof(RecipesModule).Assembly, RecipeTestProviders.Vocabulary);
        var valheim = catalog.Find("valheim")!;
        var executable = OperatingSystem.IsWindows() ? "valheim.exe" : "valheim.x86_64";
        var directory = Path.Combine("games", "valheim");

        var store = RecipeTestProviders.SteamStore();
        var app = RecipeTestProviders.SteamAppFor(valheim, directory);
        var plan = RecipeRuntime.PlanDirect(
            valheim, directory, loaderInstalled: true, ["-nographics"], store, app);

        plan.Should().NotBeNull();
        plan!.Mode.Should().Be("direct-script");
        plan.Program.Should().Be(Path.Combine(directory, "start_game_bepinex.sh"));
        plan.Arguments.Should().Equal(executable, "-nographics");
        plan.WorkingDirectory.Should().Be(directory);
        plan.Environment["SteamAppId"].Should().Be("892970");
        plan.Environment["SteamGameId"].Should().Be("892970");
        plan.Command.Should().Be($"{plan.Program} {executable} -nographics");

        var plain = RecipeRuntime.PlanDirect(
            valheim, directory, loaderInstalled: false, store: store, app: app);
        plain.Should().NotBeNull();
        plain!.Mode.Should().Be("direct");
        plain.Program.Should().Be(Path.Combine(directory, executable));
        plain.Arguments.Should().BeEmpty();
    }

    [Fact]
    public void NorthstarSchemaLaunchesItsOwnLoader()
    {
        var family = RecipeTestProviders.Families.Require("northstar.loader");
        var pack = ValidPack() with
        {
            Family = family.Family,
            Requires = new PackRequires
            {
                MinRuntime = 1,
                Primitives =
                [
                    "steam.discover",
                    "steam.handoff",
                    "thunderstore.source",
                    "northstar.loader",
                    "northstar.content-profile",
                    "launch.direct",
                ],
            },
            Game = new PackGame
            {
                Stores = [new PackStore { Kind = "steam", AppId = 1237970 }],
                ProcessNames = ["Titanfall2"],
                Executables = ["Titanfall2.exe"],
                UserDataFolder = "Titanfall2",
                StorageKey = "northstar",
            },
            Loader = new PackLoader
            {
                Primitive = "northstar.loader",
                Package = new PackLoaderPackage
                {
                    Owner = "northstar",
                    Name = "Northstar",
                    Version = "1.31.16",
                    Sha256 = new string('a', 64),
                },
                RootFolder = string.Empty,
                Launcher = "Northstar/NorthstarLauncher.exe",
                TopLevelFiles = [],
                AllowedPaths =
                [
                    "Northstar/NorthstarLauncher.exe",
                    "Northstar/R2Northstar/Northstar.dll",
                ],
            },
            Profile = new PackProfile { Primitive = "northstar.content-profile" },
            Storage = null,
            Launch = new PackLaunch { Default = "loader", Modes = ["loader"] },
        };
        RecipeTestProviders.Vocabulary.Validate(pack).Should().BeEmpty();
        pack.Loader.Launcher.Should().Be("Northstar/NorthstarLauncher.exe");

        var withLoader = RecipeRuntime.PlanDirect(
            pack,
            "/games/titanfall2",
            loaderInstalled: true,
            ["-novid"],
            RecipeTestProviders.SteamStore(),
            RecipeTestProviders.SteamAppFor(pack, "/games/titanfall2"));
        withLoader.Should().NotBeNull();
        withLoader!.Mode.Should().Be("loader");
        withLoader.Program.Should().Be(Path.Combine(
            "/games/titanfall2", "Northstar/NorthstarLauncher.exe"));
        withLoader.Arguments.Should().Equal("-novid");

        var undeclared = pack with
        {
            Loader = pack.Loader with { Launcher = "Other.exe" },
        };
        RecipeTestProviders.Vocabulary.Validate(undeclared).Should().Contain(
            error => error.Contains("not in allowedPaths"));

        var missing = pack with
        {
            Loader = pack.Loader with { Launcher = null },
        };
        RecipeTestProviders.Vocabulary.Validate(missing).Should().Contain(
            error => error.Contains("loader launch requires loader.launcher"));
    }

    [Fact]
    public void NorthstarPackUsesMergedProfileContent()
    {
        var catalog = PackCatalog.LoadEmbedded(typeof(RecipesModule).Assembly, RecipeTestProviders.Vocabulary);
        catalog.Errors.Should().BeEmpty();
        var northstar = catalog.Find("northstar");
        northstar.Should().NotBeNull();
        RecipeTestProviders.Vocabulary.IsEffectfulSupported(northstar!).Should().BeTrue();
        northstar!.Launch.Default.Should().Be("loader");
        northstar.Loader.Launcher.Should().Be("Northstar/NorthstarLauncher.exe");
        northstar.Profile.Primitive.Should().Be("northstar.content-profile");
        RecipeTestProviders.Families.Require("northstar.loader")
            .MergeProfileContent.Should().BeTrue();
    }

    [Fact]
    public void WebfishingPackUsesTheGdWeaveProxy()
    {
        var catalog = PackCatalog.LoadEmbedded(typeof(RecipesModule).Assembly, RecipeTestProviders.Vocabulary);
        var webfishing = catalog.Find("webfishing");
        webfishing.Should().NotBeNull();
        RecipeTestProviders.Vocabulary.IsEffectfulSupported(webfishing!).Should().BeTrue();
        webfishing!.Family.Should().Be("gdweave/v1");
        webfishing.Loader.TopLevelFiles.Should().Equal("winmm.dll");
        webfishing.Loader.AllowedPaths.Should().Contain("GDWeave/core/GDWeave.dll");
        webfishing.Profile.Primitive.Should().Be("gdweave.content-profile");
    }

    [Fact]
    public void UnknownPackFieldIsRefused()
    {
        const string json = """
        {
          "schema": 1,
          "kind": "game-pack",
          "family": "bepinex-thunderstore/v1",
          "id": "x",
          "version": "1.0.0",
          "displayName": "X",
          "unknown": true
        }
        """;
        Action parse = () => System.Text.Json.JsonSerializer.Deserialize<GamePack>(
            json, GamePackJson.Options);
        parse.Should().Throw<System.Text.Json.JsonException>();
    }

    [Fact]
    public void ValidationRefusesAGameExecutableInTheLoaderAllowlist()
    {
        var pack = new GamePack
        {
            Schema = 1,
            Kind = GamePack.KindName,
            Family = RecipeTestProviders.Families.Require("bepinex5.loader").Family,
            Id = "x",
            Version = "1.0.0",
            DisplayName = "X",
            Requires = new PackRequires { MinRuntime = 1, Primitives = ["bepinex5.loader"] },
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
                Primitive = "bepinex5.loader",
                Package = new PackLoaderPackage
                {
                    Owner = "Owner",
                    Name = "Loader",
                    Version = "1.0.0",
                    Sha256 = new string('a', 64),
                },
                TopLevelFiles = ["x.exe"],
                AllowedPaths = ["x.exe"],
            },
            Profile = new PackProfile { Primitive = "bepinex.content-profile" },
            Storage = new PackStorage
            {
                Primitive = "unity.local-low",
                Company = "Co",
                Product = "Game",
            },
            Launch = new PackLaunch { Default = "steam-handoff", Modes = ["steam-handoff"] },
            Provenance = "official-signed",
        };

        RecipeTestProviders.Vocabulary.Validate(pack).Should().Contain(error => error.Contains("x.exe"));
    }

    [Fact]
    public void ValidationRefusesANonExeGameBinaryInTheLoaderAllowlist()
    {
        var pack = ValidPack();
        pack = pack with
        {
            Game = pack.Game with { Executables = ["game.x86_64"] },
            Loader = pack.Loader with
            {
                TopLevelFiles = ["game.x86_64"],
                AllowedPaths = ["game.x86_64"],
            },
        };

        RecipeTestProviders.Vocabulary.Validate(pack).Should().Contain(error => error.Contains("game executable"));
    }

    [Fact]
    public void LaunchScriptMustBeAnAllowlistedLoaderFile()
    {
        var pack = ValidPack() with
        {
            Launch = new PackLaunch
            {
                Default = "direct-script",
                Modes = ["direct", "direct-script"],
                Script = "start.sh",
            },
        };

        RecipeTestProviders.Vocabulary.Validate(pack).Should().Contain(error => error.Contains("launch.script 'start.sh'"));

        var allowed = pack with
        {
            Launch = pack.Launch with { Script = "doorstop.ini" },
        };
        RecipeTestProviders.Vocabulary.Validate(allowed).Should().NotContain(error => error.Contains("launch.script"));
    }

    [Fact]
    public void LaunchScriptIsRefusedForASteamHandoffDefault()
    {
        var pack = ValidPack() with
        {
            Loader = ValidPack().Loader with
            {
                TopLevelFiles = ["doorstop.ini", "start.sh"],
                AllowedPaths = ["doorstop.ini", "start.sh"],
            },
            Launch = new PackLaunch
            {
                Default = "steam-handoff",
                Modes = ["steam-handoff", "direct"],
                Script = "start.sh",
            },
        };

        RecipeTestProviders.Vocabulary.Validate(pack).Should().Contain(
            error => error.Contains("launch.script requires a direct"));
    }

    [Fact]
    public void AGeneratedPackMayOmitStorage()
    {
        var pack = ValidPack() with
        {
            Storage = null,
            Requires = ValidPack().Requires with
            {
                Primitives =
                [
                    .. ValidPack().Requires.Primitives
                        .Where(primitive => primitive != "unity.local-low"),
                ],
            },
        };

        RecipeTestProviders.Vocabulary.Validate(pack).Should().BeEmpty();
    }

    [Fact]
    public void StorageWithoutThePrimitiveIsRefused()
    {
        var pack = ValidPack() with
        {
            Requires = ValidPack().Requires with
            {
                Primitives =
                [
                    .. ValidPack().Requires.Primitives
                        .Where(primitive => primitive != "unity.local-low"),
                ],
            },
        };

        RecipeTestProviders.Vocabulary.Validate(pack).Should().Contain(
            error => error.Contains("storage requires the unity.local-low primitive"));
    }

    [Fact]
    public void TheLoaderWrapperMayDifferFromThePackageName()
    {
        var pack = ValidPack() with
        {
            Loader = ValidPack().Loader with { RootFolder = "BepInExPack" },
        };

        RecipeTestProviders.Vocabulary.Validate(pack).Should().NotContain(error => error.Contains("loader.rootFolder"));

        var unsafePack = pack with
        {
            Loader = pack.Loader with { RootFolder = "a/b" },
        };
        RecipeTestProviders.Vocabulary.Validate(unsafePack).Should().Contain(
            error => error.Contains("loader.rootFolder"));
    }

    [Fact]
    public void ValidationReportsMissingSectionsWithoutThrowing()
    {
        var pack = ValidPack() with { Loader = null! };

        RecipeTestProviders.Vocabulary.Validate(pack).Should().Contain("pack is missing one or more required sections");
    }

    [Fact]
    public void ParallelLoadKeepsDeterministicDiagnosticsAndDuplicatePrecedence()
    {
        var valid = ValidPack();
        var unknownPrimitive = valid with
        {
            Id = "y",
            Game = valid.Game with { StorageKey = "y" },
            Source = valid.Source with { Community = "y" },
            Requires = valid.Requires with
            {
                Primitives = [.. valid.Requires.Primitives, "unknown.primitive"],
            },
        };
        var documents = new (string Name, string Json)[]
        {
            ("a.json", JsonSerializer.Serialize(valid, GamePackJson.Options)),
            ("b.json", "not json"),
            ("c.json", JsonSerializer.Serialize(valid with { DisplayName = "Second" }, GamePackJson.Options)),
            ("d.json", JsonSerializer.Serialize(unknownPrimitive, GamePackJson.Options)),
            ("e.json", JsonSerializer.Serialize(valid with
            {
                Id = "z",
                Game = valid.Game with { StorageKey = "z" },
                Source = valid.Source with { Community = "z" },
            }, GamePackJson.Options)),
        };

        var baseline = PackCatalog.LoadDocuments(documents, RecipeTestProviders.Vocabulary);
        baseline.Packs.Select(pack => pack.Id).Should().Equal("x", "z");
        baseline.Packs[0].DisplayName.Should().Be("X");
        baseline.Errors.Should().HaveCount(3);
        baseline.Errors[0].Should().StartWith("b.json:");
        baseline.Errors[1].Should().Contain("c.json: duplicate pack id 'x'.");
        baseline.Errors[2].Should().Contain("d.json:")
            .And.Contain("unknown primitive 'unknown.primitive'");

        for (var attempt = 0; attempt < 16; attempt++)
        {
            var loaded = PackCatalog.LoadDocuments(documents, RecipeTestProviders.Vocabulary);
            loaded.Errors.Should().Equal(baseline.Errors);
            loaded.Packs.Select(pack => pack.Id).Should().Equal(baseline.Packs.Select(pack => pack.Id));
        }
    }

    [Fact]
    public void MalformedPackDoesNotHideAValidPack()
    {
        var catalog = PackCatalog.LoadDocuments(
        [
            ("bad", """{"schema":1,"kind":"game-pack","loader":null}"""),
            ("good", JsonSerializer.Serialize(ValidPack(), GamePackJson.Options)),
        ],
        RecipeTestProviders.Vocabulary);

        catalog.Packs.Should().ContainSingle(pack => pack.Id == "x");
        catalog.Errors.Should().Contain(error => error.Contains("bad"));
    }

    [Fact]
    public void TrustedPackIndexEnablesEffectfulPacks()
    {
        var catalog = PackCatalog.LoadEmbedded(typeof(RecipesModule).Assembly, RecipeTestProviders.Vocabulary);
        using var http = new HttpClient();
        var runtime = new RecipeRuntime(
            new ProductPaths("/tmp/recipes-data", "/tmp/recipes-config", "/tmp/recipes-cache"),
            new ModuleOptions(false, null, new Dictionary<string, string>())
            {
                Configuration = new Dictionary<string, string>(),
            },
            catalog,
            RecipeTestProviders.WithCatalog(
                ThunderstorePackageSourceProvider.LoadEmbeddedCatalog()),
            http,
            processes: null,
            allowEffects: catalog.IsTrusted,
            stores: RecipeTestProviders.Stores());

        runtime.EffectfulRefusal(catalog.Find("repo")!).Should().BeNull();
    }

    [Fact]
    public void PackDigestMismatchDisablesTheEffectfulGate()
    {
        var json = JsonSerializer.Serialize(ValidPack(), GamePackJson.Options);
        var index = JsonSerializer.Serialize(
            new PackIndex
            {
                Schema = PackIndex.SupportedSchema,
                Packs = [new PackIndexEntry
                {
                    Id = "x",
                    Version = "1.0.0",
                    Sha256 = new string('0', 64),
                }],
            },
            PackIndexJson.Options);

        var catalog = PackCatalog.LoadDocumentsWithIndex([("x", json)], index, RecipeTestProviders.Vocabulary);

        catalog.IsTrusted.Should().BeFalse();
        catalog.Errors.Should().Contain(error => error.Contains("digest"));
        catalog.Packs.Should().BeEmpty();
    }

    [Fact]
    public void AnUnindexedPackDisablesTheEffectfulGate()
    {
        var json = JsonSerializer.Serialize(ValidPack(), GamePackJson.Options);
        var index = JsonSerializer.Serialize(
            new PackIndex
            {
                Schema = PackIndex.SupportedSchema,
                Packs = [new PackIndexEntry
                {
                    Id = "other",
                    Version = "1.0.0",
                    Sha256 = new string('0', 64),
                }],
            },
            PackIndexJson.Options);

        var catalog = PackCatalog.LoadDocumentsWithIndex([("x", json)], index, RecipeTestProviders.Vocabulary);

        catalog.IsTrusted.Should().BeFalse();
        catalog.Errors.Should().Contain(error => error.Contains("not listed"));
        catalog.Packs.Should().BeEmpty();
    }

    private static GamePack ValidPack() => new()
    {
        Schema = 1,
        Kind = GamePack.KindName,
        Family = RecipeTestProviders.Families.Require("bepinex5.loader").Family,
        Id = "x",
        Version = "1.0.0",
        DisplayName = "X",
        Upstream = new PackUpstream
        {
            Source = "thunderstore-ecosystem",
            Revision = "2026-12-05",
            Label = "x",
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
                "unity.local-low",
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
            Primitive = "bepinex5.loader",
            Package = new PackLoaderPackage
            {
                Owner = "Owner",
                Name = "Loader",
                Version = "1.0.0",
                Sha256 = new string('a', 64),
            },
            TopLevelFiles = ["doorstop.ini"],
            AllowedPaths = ["BepInEx/core/BepInEx.Preloader.dll", "doorstop.ini"],
        },
        Profile = new PackProfile { Primitive = "bepinex.content-profile" },
        Storage = new PackStorage
        {
            Primitive = "unity.local-low",
            Company = "Co",
            Product = "Game",
        },
        Launch = new PackLaunch { Default = "steam-handoff", Modes = ["steam-handoff"] },
        Provenance = "official-signed",
    };
}

public sealed class LoaderFamilyValidationTests
{
    [Fact]
    public void FamilyLoaderAndProfileMustAgree()
    {
        var v5 = ValidPack();

        var wrongFamily = v5 with { Family = RecipeTestProviders.Families.Require("melonloader.loader").Family };
        RecipeTestProviders.Vocabulary.Validate(wrongFamily).Should().Contain(error => error.Contains("does not match loader"));

        var wrongProfile = v5 with
        {
            Profile = v5.Profile with { Primitive = "melonloader.content-profile" },
        };
        RecipeTestProviders.Vocabulary.Validate(wrongProfile).Should().Contain(error => error.Contains("profile.primitive"));

        var wrongVariant = v5 with
        {
            Profile = v5.Profile with { Variant = "recursive" },
        };
        RecipeTestProviders.Vocabulary.Validate(wrongVariant).Should().Contain(error => error.Contains("profile.variant"));
    }

    [Fact]
    public void ABepInEx6PackOwnsDotnetAndItsPreloader()
    {
        var v5 = ValidPack();
        var pack = v5 with
        {
            Requires = v5.Requires with
            {
                Primitives = v5.Requires.Primitives
                    .Select(primitive => primitive == "bepinex5.loader" ? "bepinex6.loader" : primitive)
                    .ToArray(),
            },
            Loader = v5.Loader with
            {
                Primitive = "bepinex6.loader",
                AllowedPaths =
                [
                    "BepInEx/core/BepInEx.Preloader.Core.dll",
                    "dotnet/hostpolicy.dll",
                    "doorstop.ini",
                ],
            },
        };

        RecipeTestProviders.Vocabulary.Validate(pack).Should().BeEmpty();

        var withoutPreloader = pack with
        {
            Loader = pack.Loader with
            {
                AllowedPaths = ["dotnet/hostpolicy.dll", "doorstop.ini"],
            },
        };
        RecipeTestProviders.Vocabulary.Validate(withoutPreloader).Should().Contain(
            error => error.Contains("BepInEx.Preloader.Core.dll"));
    }

    [Fact]
    public void ReviewedExtraRootsAreAcceptedAndUnknownOnesAreRefused()
    {
        var v5 = ValidPack();
        var pack = v5 with
        {
            Loader = v5.Loader with
            {
                ExtraRoots = ["mono"],
                AllowedPaths =
                [
                    "BepInEx/core/BepInEx.Preloader.dll",
                    "doorstop.ini",
                    "mono/Managed/mscorlib.dll",
                ],
            },
        };

        RecipeTestProviders.Vocabulary.Validate(pack).Should().BeEmpty();

        var unknown = pack with
        {
            Loader = pack.Loader with
            {
                ExtraRoots = ["elsewhere"],
                AllowedPaths = [.. pack.Loader.AllowedPaths, "elsewhere/file.dll"],
            },
        };
        RecipeTestProviders.Vocabulary.Validate(unknown).Should().Contain(error => error.Contains("elsewhere"));
    }

    [Fact]
    public void AnEmptyRootFolderMeansUnwrapped()
    {
        var v5 = ValidPack();
        var unwrapped = v5 with
        {
            Loader = v5.Loader with { RootFolder = string.Empty },
        };

        RecipeTestProviders.Vocabulary.Validate(unwrapped).Should().BeEmpty();

        var named = unwrapped with
        {
            Loader = unwrapped.Loader with { RootFolder = "BepInExPack" },
        };
        RecipeTestProviders.Vocabulary.Validate(named).Should().BeEmpty();
    }

    private static GamePack ValidPack() => new()
    {
        Schema = 1,
        Kind = GamePack.KindName,
        Family = RecipeTestProviders.Families.Require("bepinex5.loader").Family,
        Id = "x",
        Version = "1.0.0",
        DisplayName = "X",
        Upstream = new PackUpstream
        {
            Source = "thunderstore-ecosystem",
            Revision = "2026-12-08",
            Label = "x",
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
            Stores = [new PackStore { Kind = "steam", AppId = 1 }],
            ProcessNames = ["x"],
            Executables = ["x.exe"],
            UserDataFolder = "x_Data",
            StorageKey = "x",
        },
        Source = new PackSource { Kind = "thunderstore", Community = "x" },
        Loader = new PackLoader
        {
            Primitive = "bepinex5.loader",
            Package = new PackLoaderPackage
            {
                Owner = "Owner",
                Name = "Loader",
                Version = "1.0.0",
                Sha256 = new string('a', 64),
            },
            TopLevelFiles = ["doorstop.ini"],
            AllowedPaths = ["BepInEx/core/BepInEx.Preloader.dll", "doorstop.ini"],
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
