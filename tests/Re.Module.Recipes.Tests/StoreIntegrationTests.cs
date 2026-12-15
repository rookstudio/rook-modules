using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Re.Contracts.Commands;
using Re.GameFamilies.Recipes;
using Re.Module.Sdk;
using Re.Platform.Local;
using Re.Product;

namespace Re.Module.Recipes.Tests;

/// <summary>A second, non-Steam store integration drives the same generic recipes seam: discovery,
/// launch handoff, direct-launch environment, capture roots, external identity, refusal when the
/// adapter is absent, and registry duplicate/blank validation.</summary>
public sealed class StoreIntegrationTests
{
    private const string ExampleKind = "example-store";
    private const string ExampleIdentityKind = "example-app";

    [Fact]
    public void ASecondStoreDrivesStatusCardCaptureEnvironmentAndHandoff()
    {
        using var root = new TempRoot();
        var install = Path.Combine(root.Path, "apps", "42");
        var captures = Path.Combine(root.Path, "captures");
        Directory.CreateDirectory(install);
        Directory.CreateDirectory(captures);

        var store = new ExampleStore(root.Path, install, captures);
        var registry = new StoreIntegrationRegistry();
        registry.Add(store);
        var (runtime, pack) = RuntimeWithPack(root.Path, registry, ExampleKind, "app-42");

        var status = runtime.Inspect(pack);
        status.StoreFound.Should().BeTrue();
        status.StoreRoot.Should().Be(store.Root);
        status.App.Should().NotBeNull();
        status.App!.Id.Should().Be("app-42");
        status.App.Installed.Should().BeTrue();

        var card = new RecipeGameStatus(runtime, pack).InspectAsync().GetAwaiter().GetResult();
        card.Capabilities.ExternalStores.Should().Equal(ExampleKind);
        card.OwningStore.Should().Be(ExampleKind);
        card.ExternalIdentity.Should().Be(
            new GameExternalIdentity(ExampleIdentityKind, "app-42"));
        card.InstallDetail.Should().Be("Example manifest app-42");
        card.InstallEvidence!.Source.Should().Be("example-manifest");
        card.Facts["storeKind"].Should().Be(ExampleKind);
        card.Facts["storeId"].Should().Be("app-42");
        card.Instances[0].Facts["storeKind"].Should().Be(ExampleKind);
        card.Instances[0].Facts["storeId"].Should().Be("app-42");

        var captureRoots = RecipeContent.CaptureRoots(runtime, pack, null, null);
        captureRoots.Should().ContainSingle();
        captureRoots[0].Id.Should().Be("example-captures");
        captureRoots[0].Path.Should().Be(captures);

        var planPack = pack with
        {
            Game = pack.Game with
            {
                Executables = [OperatingSystem.IsWindows() ? "example.exe" : "example-game"],
            },
        };
        var plan = RecipeRuntime.PlanDirect(
            planPack,
            install,
            loaderInstalled: false,
            store: store,
            app: status.App);
        plan.Should().NotBeNull();
        plan!.Environment["EXAMPLE_APP_ID"].Should().Be("app-42");

        store.OnLaunch = request => new StoreLaunchResult(true);
        var commands = RecipeTestRuntime.Commands(runtime);
        var played = commands.ExecuteAsync(new DynamicCommandInvocation(
            "recipe/recipe.play",
            new Dictionary<string, object?>
            {
                ["id"] = pack.Id,
                ["allow-launch"] = true,
                ["args"] = "--windowed",
            },
            [],
            false)).AsTask().GetAwaiter().GetResult();
        var view = played.Should().BeAssignableTo<RecipePlayView>().Subject;
        view.Started.Should().BeTrue(view.Error);
        view.Mode.Should().Be("external-handoff");
        view.Command.Should().Be("example-cli launch app-42 --windowed");
        store.Launches.Should().ContainSingle();
        store.Launches[0].AppId.Should().Be("app-42");
        store.Launches[0].Arguments.Should().Equal("--windowed");
    }

    [Fact]
    public async Task AMissingStoreAdapterIsRefusedWithoutCrashingOrHidingTheCatalog()
    {
        using var root = new TempRoot();
        var registry = new StoreIntegrationRegistry();
        var (runtime, pack) = RuntimeWithPack(root.Path, registry, "missing-store", "app-77");

        var status = await new RecipeGameStatus(runtime, pack).InspectAsync();

        status.Capabilities.ExternalStores.Should().Equal("missing-store");
        status.OwningStore.Should().Be("missing-store");
        status.ExternalIdentity.Should().BeNull();
        status.Facts["storeKind"].Should().Be("missing-store");
        status.Facts["storeId"].Should().Be("app-77");
        status.Next.Should().Contain("no store integration provider");

        runtime.EffectfulRefusal(pack).Should().Contain("no store integration provider");
        var commands = RecipeTestRuntime.Commands(runtime);
        var played = await commands.ExecuteAsync(new DynamicCommandInvocation(
            "recipe/recipe.play",
            new Dictionary<string, object?>
            {
                ["id"] = pack.Id,
                ["allow-launch"] = true,
            },
            [],
            false));
        var failure = played.Should().BeAssignableTo<RecipeActionResult>().Subject;
        failure.Succeeded.Should().BeFalse();
        failure.Error.Should().Contain("no store integration provider");

        var catalog = await commands.ExecuteAsync(new DynamicCommandInvocation(
            "recipe/recipe.packs.list",
            new Dictionary<string, object?>(),
            [],
            false));
        catalog.Should().BeAssignableTo<RecipePackRow[]>();
    }

    [Fact]
    public void RegistryRejectsBlankAndDuplicateStoreKinds()
    {
        var registry = new StoreIntegrationRegistry();
        registry.Add(new ExampleStore());

        var duplicate = () => registry.Add(new ExampleStore());
        duplicate.Should().Throw<InvalidOperationException>();
        var blank = () => registry.Add(new ExampleStore { KindValue = " " });
        blank.Should().Throw<ArgumentException>();
        registry.Find(ExampleKind).Should().NotBeNull();
    }

    private static (RecipeRuntime Runtime, GamePack Pack) RuntimeWithPack(
        string root,
        StoreIntegrationRegistry stores,
        string storeKind,
        string storeId)
    {
        var embedded = PackCatalog.LoadEmbedded(
            typeof(RecipesModule).Assembly,
            RecipeTestProviders.Vocabulary);
        var baseline = embedded.Find("repo")!;
        var pack = baseline with
        {
            Requires = baseline.Requires with
            {
                Primitives =
                [
                    .. baseline.Requires.Primitives
                        .Where(primitive => primitive is not (
                            "steam.discover" or "steam.handoff")),
                    $"{storeKind}.discover",
                    $"{storeKind}.handoff",
                ],
            },
            Game = baseline.Game with
            {
                Stores = [new PackStore { Kind = storeKind, AppId = storeId }],
            },
            Launch = new PackLaunch
            {
                Default = "store-handoff",
                Modes = ["store-handoff"],
            },
        };
        var json = JsonSerializer.Serialize(pack, GamePackJson.Options);
        var digest = Convert.ToHexStringLower(
            SHA256.HashData(Encoding.UTF8.GetBytes(json)));
        var index = JsonSerializer.Serialize(
            new
            {
                schema = 1,
                packs = new[]
                {
                    new
                    {
                        id = pack.Id,
                        version = pack.Version,
                        sha256 = digest,
                    },
                },
            },
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var catalog = PackCatalog.LoadDocumentsWithIndex(
            [("example.json", json)],
            index,
            RecipeTestProviders.Vocabulary);
        catalog.Errors.Should().BeEmpty();
        catalog.IsTrusted.Should().BeTrue();
        var trusted = catalog.Find(pack.Id)!;
        var runtime = new RecipeRuntime(
            new ProductPaths(
                Path.Combine(root, "data"),
                Path.Combine(root, "config"),
                Path.Combine(root, "cache")),
            new ModuleOptions(false, null, new Dictionary<string, string>()),
            catalog,
            RecipeTestProviders.Vocabulary,
            new HttpClient(),
            processes: null,
            allowEffects: true,
            stores: stores);
        return (runtime, trusted);
    }

    private sealed class ExampleStore : IStoreIntegration
    {
        private readonly string? _root;
        private readonly string? _install;
        private readonly string? _captures;

        public ExampleStore() { }

        public ExampleStore(string root, string install, string captures)
        {
            _root = root;
            _install = install;
            _captures = captures;
        }

        public string KindValue { get; init; } = ExampleKind;

        public string Kind => KindValue;

        public string DisplayName => "Example Store";

        public string InstallEvidenceKind => "example-manifest";

        public bool IsAvailable => _root is not null;

        public string? Root => _root;

        public Func<StoreLaunchRequest, StoreLaunchResult>? OnLaunch { get; set; }

        public List<StoreLaunchRequest> Launches { get; } = [];

        public IReadOnlyList<StoreApp> Discover(IReadOnlyCollection<string> appIds) =>
            appIds.Contains("app-42", StringComparer.Ordinal) ? [App()] : [];

        public StoreApp? FindApp(string appId) =>
            appId == "app-42" ? App() : null;

        public StoreLaunchCommand BuildLaunchCommand(StoreLaunchRequest request)
        {
            var arguments = new List<string> { "launch", request.AppId };
            if (request.Arguments is not null)
                arguments.AddRange(request.Arguments);
            return new StoreLaunchCommand("example-cli", arguments);
        }

        public Task<StoreLaunchResult> LaunchAsync(
            StoreLaunchRequest request,
            CancellationToken ct = default)
        {
            Launches.Add(request);
            return Task.FromResult(OnLaunch?.Invoke(request)
                ?? new StoreLaunchResult(
                    true,
                    ErrorCode: null,
                    Error: null));
        }

        public IReadOnlyDictionary<string, string> LaunchEnvironment(StoreApp app) =>
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["EXAMPLE_APP_ID"] = app.Id,
            };

        public string? CompatibilityPrefix(StoreApp app)
        {
            var root = _root;
            return root is null ? null : Path.Combine(root, "prefix");
        }

        public IReadOnlyList<CaptureRoot> CaptureRoots(string appId, string? instanceId = null)
        {
            var captures = _captures;
            if (captures is null)
                return [];
            return [new CaptureRoot("example-captures", instanceId, captures, [".png"])];
        }

        public GameExternalIdentity ExternalIdentity(string appId) =>
            new(ExampleIdentityKind, appId);

        public string DescribeInstall(StoreApp? app) =>
            app is null ? "Example manifest" : $"Example manifest {app.Id}";

        private StoreApp App() => new(
            ExampleKind,
            "app-42",
            "Example Game",
            true,
            _install,
            _root,
            false,
            "7",
            DateTimeOffset.FromUnixTimeSeconds(1700000000))
        {
            InstallState = "installed",
        };
    }

    private sealed class TempRoot : IDisposable
    {
        internal string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "recipes-store-tests-" + Guid.NewGuid().ToString("N"));

        public TempRoot() => Directory.CreateDirectory(Path);

        public void Dispose()
        {
            if (Directory.Exists(Path))
                Directory.Delete(Path, recursive: true);
        }
    }
}
