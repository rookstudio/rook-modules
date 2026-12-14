using System.Text;
using System.Text.Json;
using FluentAssertions;
using Re.GameFamilies.Content;
using Re.GameFamilies.Loaders;
using Re.GameFamilies.Recipes;
using Re.Module.Sdk;
using Re.Module.Thunderstore;
using Re.Platform.Local;

namespace Re.Module.Recipes.Tests;

/// <summary>A non-BepInEx provider proves the recipes service uses the provider's install chain,
/// persisted mod type and activation file instead of a family switch.</summary>
public sealed class CustomLoaderProviderTests
{
    [Fact]
    public async Task A_custom_family_rule_requires_and_records_its_choice_and_order_file()
    {
        using var root = new TempRoot();
        using var http = new HttpClient();
        var family = CustomFamily();
        var vocabulary = new PackVocabulary(
            LoaderFamilyRegistry.FromProviders("test", new Provider([family])),
            RecipeTestProviders.Sources);
        var source = RecipeTestProviders.Sources.Descriptors.Single();
        var basePack = RecipeTestRuntime.Pack(
            RecipeTestRuntime.Create(root.Path, http));
        var pack = basePack with
        {
            Family = family.Family,
            Requires = new PackRequires
            {
                MinRuntime = 1,
                Primitives =
                [
                    "steam.discover",
                    "steam.handoff",
                    source.Primitive,
                    family.Primitive,
                    family.ProfilePrimitive,
                ],
            },
            Loader = new PackLoader
            {
                Primitive = family.Primitive,
                Package = basePack.Loader.Package,
                RootFolder = string.Empty,
                TopLevelFiles = ["proxy.dll"],
                AllowedPaths = ["proxy.dll", family.Preloader],
            },
            Profile = new PackProfile { Primitive = family.ProfilePrimitive },
            Storage = null,
        };
        var catalog = PackCatalog.LoadDocuments(
            [("custom.json", JsonSerializer.Serialize(basePack with
            {
                Family = pack.Family,
                Requires = pack.Requires,
                Loader = pack.Loader,
                Profile = pack.Profile,
                Storage = null,
            }, GamePackJson.Options))],
            vocabulary);
        catalog.Errors.Should().BeEmpty();
        var runtime = new RecipeRuntime(
            new ProductPaths(
                Path.Combine(root.Path, "data"),
                Path.Combine(root.Path, "config"),
                Path.Combine(root.Path, "cache")),
            new ModuleOptions(false, null, new Dictionary<string, string>()),
            catalog,
            vocabulary,
            http,
            processes: null,
            allowEffects: true);
        var runtimePack = runtime.Packs.Single();
        var client = new FakeThunderstoreClient().Add(
            "Author", "Mod", "1.0.0",
            RecipeTestRuntime.Archive(("payload.dll", "bytes")));
        var service = new RecipePackageService(
            runtime, _ => RecipeTestProviders.Source(client));

        var first = await service.ApplyExactAsync(
            runtimePack,
            "shared",
            [new RecipePackagePin("Author", "Mod", "1.0.0", true)],
            replace: true,
            CancellationToken.None);

        first.Succeeded.Should().BeFalse();
        first.Code.Should().Be(RecipePackageCodes.InstallPlan);
        first.Detail.Should().Contain("variant");
        first.Detail.Should().Contain("a|b");

        var second = await service.ApplyExactAsync(
            runtimePack,
            "shared",
            [new RecipePackagePin("Author", "Mod", "1.0.0", true)],
            replace: true,
            CancellationToken.None,
            new Dictionary<string, string> { ["variant"] = "b" });

        second.Succeeded.Should().BeTrue(second.Detail);
        var context = runtime.InspectContext(runtimePack);
        var document = context.Profiles.Read("shared");
        var package = document.Packages.Single();
        package.InstallRule.Should().Be("custom.choice");
        package.ModType.Should().Be("custom.mod");
        package.InstallChoices.Should().Equal("variant=b");
        File.Exists(Path.Combine(
            context.Layout.ProfileRoot("shared"), "Custom/Mods/Mod-b.dll"))
            .Should().BeTrue();
        File.ReadAllText(Path.Combine(
            context.Layout.ProfileRoot("shared"), "order.txt"))
            .Should().Be("Author/Mod");
    }

    private static LoaderFamily CustomFamily() =>
        new(
            "custom.loader",
            "custom/v1",
            "custom.profile",
            null,
            "Custom",
            "Custom/core/loader.dll",
            ["Custom"],
            ["Custom/log.txt"],
            ["Custom/config"],
            (_, _, _, _, _) => [])
        {
            ProfileContentRoot = "Custom",
            ProfileContentDirectories = ["Mods"],
            SupportsLoadOrder = true,
            ActivationWrites = document =>
            {
                var order = ProfileOrder.Effective(document);
                return order.Count == 0
                    ? []
                    : [
                        new ProfileFileWrite(
                            $"profiles/{document.Name}/order.txt",
                            Encoding.UTF8.GetBytes(string.Join('\n', order))),
                    ];
            },
            InstallRules =
            [
                new LoaderInstallRule(
                    "custom.choice",
                    "custom.mod",
                    100,
                    (_, request, _) =>
                    {
                        if (!request.Choices.TryGetValue("variant", out var variant))
                        {
                            return new LoaderInstallPlan(
                                "custom.choice",
                                "custom.mod",
                                [],
                                [
                                    new InstallChoiceGroup(
                                        "variant",
                                        "Variant",
                                        [
                                            new InstallChoiceOption("a", "A"),
                                            new InstallChoiceOption("b", "B"),
                                        ]),
                                ],
                                []);
                        }
                        return new LoaderInstallPlan(
                            "custom.choice",
                            "custom.mod",
                            [new PackageFile($"Custom/Mods/{request.Name}-{variant}.dll", [1])],
                            [],
                            []);
                    }),
            ],
        };

    private sealed class Provider(IReadOnlyList<LoaderFamily> families) : ILoaderFamilyProvider
    {
        public IReadOnlyList<LoaderFamily> Families { get; } = families;
    }

    private sealed class TempRoot : IDisposable
    {
        public TempRoot()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "rook-recipes-custom-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Path))
                    Directory.Delete(Path, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
