using FluentAssertions;
using Re.GameFamilies.Loaders;
using Re.GameFamilies.Content;
using Re.GameFamilies.Thunderstore;
using Re.Module.Sdk;
using Re.Platform.Local;
using Re.Product;

namespace Re.Module.Recipes.Tests;

/// <summary>One pack card publishes the platform instance model and the recipe facts a surface
/// groups on, and the runtime accepts a hermetic package client.</summary>
public sealed class RecipeCapabilitiesTests
{
    [Fact]
    public async Task TheCardPublishesOneInstallInstanceAndRecipeFacts()
    {
        using var temp = new TempRoot();
        var runtime = Runtime(temp.Path);
        var pack = runtime.Find("repo")!;
        pack.Should().NotBeNull();

        var status = await new RecipeGameStatus(runtime, pack).InspectAsync();

        status.SelectedInstanceId.Should().Be(ContentInstanceIds.Single);
        status.Instances.Should().ContainSingle();
        var instance = status.Instances[0];
        instance.Id.Should().Be(ContentInstanceIds.Single);
        instance.GameId.Should().Be(pack.EcosystemId);
        instance.Name.Should().Be(pack.DisplayName);
        instance.Selected.Should().BeTrue();
        instance.Installed.Should().BeFalse();
        instance.Facts.Should().ContainKeys(
            "loader", "loaderVersion", "packVersion", "profile", "enabledMods", "steamAppId");
        instance.Facts["loader"].Should().Be("BepInEx");
        instance.Facts["packVersion"].Should().Be(pack.Version);

        status.Capabilities.ContributesInstances.Should().BeTrue();
        status.Capabilities.ManagesLaunch.Should().BeFalse();
        status.Facts["source"].Should().Be("recipe");
        status.Facts["kind"].Should().Be("recipe");
        status.Facts["packId"].Should().Be("repo");
        status.Facts["family"].Should().Be(pack.Family);
        status.Facts.Should().ContainKeys(
            "steamAppId", "packId", "packVersion", "family", "launchModes",
            "loaderIntegrity", "loader", "profile", "enabledMods");
        status.Facts["launchModes"].Should().Be("steam-handoff");
    }

    [Fact]
    public async Task ADirectPackManagesItsOwnLaunch()
    {
        using var temp = new TempRoot();
        var runtime = Runtime(temp.Path);
        var pack = runtime.Find("valheim")!;
        pack.Should().NotBeNull();
        pack.Launch.Default.Should().Be("direct");

        var status = await new RecipeGameStatus(runtime, pack).InspectAsync();

        status.Capabilities.ManagesLaunch.Should().BeTrue();
        status.Capabilities.ContributesInstances.Should().BeTrue();
        status.Instances.Should().ContainSingle();
    }

    [Fact]
    public void TheRuntimeUsesAnInjectedSourceFactory()
    {
        using var temp = new TempRoot();
        var client = new TestThunderstoreClient([]);
        var source = RecipeTestProviders.Source(client);
        var runtime = Runtime(temp.Path, sourceFactory: _ => source);
        var pack = runtime.Find("repo")!;
        pack.Should().NotBeNull();

        runtime.CreateSource(pack).Should().BeSameAs(source);
    }

    [Fact]
    public async Task TheDoctorProbeReportsCatalogLevelFactsOnly()
    {
        using var temp = new TempRoot();
        var runtime = Runtime(temp.Path, allowEffects: false);

        var findings = await new RecipeDoctorProbe(runtime).InspectAsync();

        new RecipeDoctorProbe(runtime).Id.Should().Be("recipes.packs");
        new RecipeDoctorProbe(runtime).Area.Should().Be(
            Re.Application.Doctor.DoctorArea.Ecosystem);
        findings.Should().Contain(finding => finding.Code == "recipes.effects-disabled");
        findings.Should().NotContain(finding => finding.Code == "recipes.packs-empty");
    }

    [Fact]
    public async Task TheDoctorProbeReportsAnEmptyUntrustedCatalog()
    {
        using var temp = new TempRoot();
        var catalog = PackCatalog.LoadDocuments([], RecipeTestProviders.Vocabulary);
        var runtime = new RecipeRuntime(
            new ProductPaths(
                Path.Combine(temp.Path, "data"),
                Path.Combine(temp.Path, "config"),
                Path.Combine(temp.Path, "cache")),
            Options(temp.Path),
            catalog,
            RecipeTestProviders.Vocabulary,
            new HttpClient(),
            processes: null,
            allowEffects: false);

        var findings = await new RecipeDoctorProbe(runtime).InspectAsync();

        findings.Should().Contain(finding => finding.Code == "recipes.packs-empty");
        findings.Should().Contain(finding => finding.Code == "recipes.index-untrusted");
    }

    internal static RecipeRuntime Runtime(
        string root,
        bool allowEffects = false,
        Func<GamePack, IPackageSource>? sourceFactory = null)
    {
        var catalog = PackCatalog.LoadEmbedded(
            typeof(RecipesModule).Assembly,
            RecipeTestProviders.Vocabulary);
        return new RecipeRuntime(
            new ProductPaths(
                Path.Combine(root, "data"),
                Path.Combine(root, "config"),
                Path.Combine(root, "cache")),
            Options(root),
            catalog,
            RecipeTestProviders.Vocabulary,
            new HttpClient(),
            processes: null,
            allowEffects: allowEffects,
            sourceFactory: sourceFactory);
    }

    private static ModuleOptions Options(string root) =>
        new ModuleOptions(
            false,
            null,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["RL_STEAM_ROOT"] = Path.Combine(root, "absent-steam"),
            })
            .WithSettings(["RL_STEAM_ROOT"]);

    internal sealed class TempRoot : IDisposable
    {
        internal string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "recipes-runtime-tests-" + Guid.NewGuid().ToString("N"));

        public TempRoot() => Directory.CreateDirectory(Path);

        public void Dispose()
        {
            if (Directory.Exists(Path))
                Directory.Delete(Path, recursive: true);
        }
    }
}
