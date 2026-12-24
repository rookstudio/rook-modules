using System.IO.Compression;
using System.Security.Cryptography;
using FluentAssertions;
using Re.GameFamilies.Loaders;
using Re.GameFamilies.Recipes;
using Re.GameFamilies.Thunderstore;
using Re.GameKit;
using Re.Module.Loaders;
using Re.Module.Sdk;
using Re.Platform;
using Re.Platform.Local;
using Re.Product;

namespace Re.Module.Recipes.Tests;

/// <summary>A deterministic Thunderstore client: every version, archive and search page is
/// supplied by the test, so no operation reaches the network.</summary>
internal sealed class FakeThunderstoreClient : IThunderstoreClient
{
    private readonly Dictionary<string, List<ThunderstorePackageVersion>> _versions =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _latest = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, byte[]> _archives = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<ThunderstorePackageSummary> _search = [];

    public Exception? Failure { get; set; }

    public FakeThunderstoreClient Add(
        string @namespace,
        string name,
        string version,
        byte[] archive,
        bool latest = true,
        params string[] dependencies)
    {
        var key = $"{@namespace}/{name}";
        if (!_versions.TryGetValue(key, out var versions))
            _versions[key] = versions = [];
        var package = new ThunderstorePackageVersion(
            @namespace,
            name,
            version,
            $"{name} {version}",
            "https://example.invalid/" + key,
            dependencies,
            null);
        versions.Add(package);
        _archives[$"{key}@{version}"] = archive;
        if (latest)
            _latest[key] = version;
        return this;
    }

    public FakeThunderstoreClient WithSearch(params ThunderstorePackageSummary[] packages)
    {
        _search.AddRange(packages);
        return this;
    }

    public Task<ThunderstoreSearchPage> SearchAsync(
        string query,
        int limit,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ThrowIfFailed();
        var hits = _search
            .Where(package => package.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                || package.Namespace.Contains(query, StringComparison.OrdinalIgnoreCase))
            .Take(limit)
            .ToArray();
        return Task.FromResult(new ThunderstoreSearchPage(hits, hits.Length));
    }

    public Task<ThunderstorePackageVersion> GetLatestAsync(
        string @namespace,
        string name,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ThrowIfFailed();
        var key = $"{@namespace}/{name}";
        if (_latest.TryGetValue(key, out var version))
            return Task.FromResult(Find(key, version));
        if (_versions.TryGetValue(key, out var versions) && versions.Count > 0)
            return Task.FromResult(versions.MaxBy(
                package => package.Version, Comparer<string>.Create(
                    RecipePackageService.CompareVersions))!);
        throw new ThunderstoreNotFoundException($"{key} does not exist.");
    }

    public Task<ThunderstorePackageVersion> GetVersionAsync(
        string @namespace,
        string name,
        string version,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ThrowIfFailed();
        return Task.FromResult(Find($"{@namespace}/{name}", version));
    }

    public Task<ThunderstoreDownload> DownloadAsync(
        ThunderstorePackageVersion version,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ThrowIfFailed();
        var bytes = _archives[$"{version.Key}@{version.Version}"];
        return Task.FromResult(new ThunderstoreDownload(
            bytes,
            Convert.ToHexStringLower(SHA256.HashData(bytes)),
            bytes.LongLength,
            version.DownloadUrl));
    }

    private void ThrowIfFailed()
    {
        if (Failure is not null)
            throw Failure;
    }

    private ThunderstorePackageVersion Find(string key, string version) =>
        _versions.TryGetValue(key, out var versions)
            ? versions.FirstOrDefault(package => string.Equals(
                package.Version, version, StringComparison.Ordinal))
                ?? throw new ThunderstoreNotFoundException($"{key} {version} does not exist.")
            : throw new ThunderstoreNotFoundException($"{key} does not exist.");
}

internal static class RecipeTestRuntime
{
    public static RecipeRuntime Create(
        string root,
        HttpClient http,
        Func<GamePack, IThunderstoreClient>? clientFactory = null,
        Re.Product.IPackAdmission? admission = null,
        LoaderFamilyRegistry? families = null,
        IReadOnlyDictionary<string, string>? configuration = null,
        StoreIntegrationRegistry? stores = null,
        IProcessQuery? processes = null,
        bool? allowEffects = null)
    {
        var vocabulary = families is null
            ? RecipeTestProviders.Vocabulary
            : new PackVocabulary(families, RecipeTestProviders.Sources);
        var catalog = PackCatalog.LoadEmbedded(
            typeof(RecipesModule).Assembly,
            vocabulary);
        var options = new ModuleOptions(
            false, null, configuration ?? new Dictionary<string, string>());
        if (configuration is { Count: > 0 })
            options = options.WithSettings(configuration.Keys.ToArray());
        return new RecipeRuntime(
            new ProductPaths(
                Path.Combine(root, "data"),
                Path.Combine(root, "config"),
                Path.Combine(root, "cache")),
            options,
            catalog,
            vocabulary,
            http,
            processes: processes,
            allowEffects: allowEffects ?? catalog.IsTrusted,
            admission: admission,
            sourceFactory: clientFactory is null
                ? null
                : pack => RecipeTestProviders.Source(clientFactory(pack)),
            stores: stores ?? RecipeTestProviders.Stores(
                configuration?.GetValueOrDefault("RL_STEAM_ROOT")));
    }

    public static GamePack Pack(RecipeRuntime runtime) =>
        runtime.Packs.First(pack => pack.Id == "repo");

    public static RecipeCommandSource Commands(
        RecipeRuntime runtime,
        IGameLaunchGate? launchGate = null) =>
        new(runtime, launchGate: launchGate);

    public static void Activate(RecipeRuntime runtime, GamePack pack, string name)
    {
        var layout = runtime.InspectContext(pack).Layout;
        Directory.CreateDirectory(layout.LauncherRoot);
        File.WriteAllText(layout.ActiveProfileFile, name);
    }

    public static byte[] Archive(params (string Path, string Text)[] files)
    {
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, text) in files)
            {
                var entry = archive.CreateEntry(path);
                using var stream = entry.Open();
                using var writer = new StreamWriter(stream);
                writer.Write(text);
            }
        }
        return buffer.ToArray();
    }
}

public sealed class RecipePackageServiceTests
{
    [Fact]
    public async Task SearchMapsTheThunderstorePage()
    {
        using var root = new TempRoot();
        using var http = new HttpClient();
        var runtime = RecipeTestRuntime.Create(root.Path, http);
        var pack = RecipeTestRuntime.Pack(runtime);
        var client = new FakeThunderstoreClient().WithSearch(
            new ThunderstorePackageSummary("Author", "Mod", "A mod", 12, null, false, null));
        var service = new RecipePackageService(runtime, _ => RecipeTestProviders.Source(client));

        var rows = await service.SearchAsync(pack, "Mod", 10, CancellationToken.None);

        rows.Should().ContainSingle();
        rows[0].FullName.Should().Be("Author-Mod");
        rows[0].Downloads.Should().Be(12);
        rows[0].Deprecated.Should().BeFalse();
    }

    [Fact]
    public async Task ApplyExactCreatesTheProfileAndWritesTheExactVersion()
    {
        using var root = new TempRoot();
        using var http = new HttpClient();
        var runtime = RecipeTestRuntime.Create(root.Path, http);
        var pack = RecipeTestRuntime.Pack(runtime);
        var client = new FakeThunderstoreClient().Add(
            "Author", "Mod", "1.0.0",
            RecipeTestRuntime.Archive(("plugins/mod.dll", "version-one")));
        var service = new RecipePackageService(runtime, _ => RecipeTestProviders.Source(client));

        var change = await service.ApplyExactAsync(
            pack,
            "shared",
            [new RecipePackagePin("Author", "Mod", "1.0.0", true)],
            replace: true,
            CancellationToken.None);

        change.Succeeded.Should().BeTrue(change.Detail);
        var context = runtime.InspectContext(pack);
        var document = context.Profiles.Read("shared");
        var package = document.Packages.Should().ContainSingle().Which;
        package.FullVersion.Should().Be("Author-Mod-1.0.0");
        package.ModType.Should().Be("bepinex.plugin");
        package.InstallRule.Should().Be("bepinex.package");
        var file = Path.Combine(
            context.Layout.ProfileRoot("shared"), "BepInEx/plugins/Author-Mod/mod.dll");
        File.ReadAllText(file).Should().Be("version-one");
    }

    [Fact]
    public async Task UpdatePreservesAnEditedConfigFile()
    {
        using var root = new TempRoot();
        using var http = new HttpClient();
        var runtime = RecipeTestRuntime.Create(root.Path, http);
        var pack = RecipeTestRuntime.Pack(runtime);
        var client = new FakeThunderstoreClient()
            .Add("Author", "Mod", "1.0.0",
                RecipeTestRuntime.Archive(
                    ("plugins/mod.dll", "one"),
                    ("BepInEx/config/mod.cfg", "default-one")),
                latest: false)
            .Add("Author", "Mod", "1.1.0",
                RecipeTestRuntime.Archive(
                    ("plugins/mod.dll", "two"),
                    ("BepInEx/config/mod.cfg", "default-two")));
        var service = new RecipePackageService(runtime, _ => RecipeTestProviders.Source(client));
        (await service.ApplyExactAsync(
            pack,
            "shared",
            [new RecipePackagePin("Author", "Mod", "1.0.0", true)],
            replace: true,
            CancellationToken.None)).Succeeded.Should().BeTrue();
        RecipeTestRuntime.Activate(runtime, pack, "shared");
        var context = runtime.InspectContext(pack);
        var config = Path.Combine(
            context.Layout.ProfileRoot("shared"), "BepInEx/config/mod.cfg");
        File.WriteAllText(config, "user-edit");

        var change = await service.UpdateAsync(
            pack, ["Author/Mod"], all: false, CancellationToken.None);

        change.Succeeded.Should().BeTrue(change.Detail);
        File.ReadAllText(config).Should().Be("user-edit");
        File.ReadAllText(Path.Combine(
                context.Layout.ProfileRoot("shared"), "BepInEx/plugins/Author-Mod/mod.dll"))
            .Should().Be("two");
    }

    [Fact]
    public async Task ApplyExactShadowsAContestedPathAndMaterializesOneWinner()
    {
        using var root = new TempRoot();
        using var http = new HttpClient();
        var runtime = RecipeTestRuntime.Create(root.Path, http);
        var pack = RecipeTestRuntime.Pack(runtime);
        var client = new FakeThunderstoreClient()
            .Add("One", "First", "1.0.0",
                RecipeTestRuntime.Archive(("patchers/shared.dll", "one")))
            .Add("Two", "Second", "1.0.0",
                RecipeTestRuntime.Archive(("patchers/shared.dll", "two")));
        var service = new RecipePackageService(runtime, _ => RecipeTestProviders.Source(client));

        var change = await service.ApplyExactAsync(
            pack,
            "shared",
            [
                new RecipePackagePin("One", "First", "1.0.0", true),
                new RecipePackagePin("Two", "Second", "1.0.0", true),
            ],
            replace: true,
            CancellationToken.None);

        change.Succeeded.Should().BeTrue(change.Detail);
        var context = runtime.InspectContext(pack);
        var document = context.Profiles.Read("shared");
        var first = document.Packages.Single(package => package.Key == "One/First");
        var second = document.Packages.Single(package => package.Key == "Two/Second");
        const string target = "BepInEx/patchers/shared.dll";
        second.Files.Single().ShadowPath.Should().BeEmpty();
        first.Files.Single().ShadowPath.Should().Be(
            ProfileFileOwners.ShadowPath(first, target));
        var profileRoot = context.Layout.ProfileRoot("shared");
        File.ReadAllText(Path.Combine(profileRoot, target)).Should().Be("two");
        File.ReadAllText(Path.Combine(profileRoot, first.Files.Single().ShadowPath))
            .Should().Be("one");
    }

    [Fact]
    public async Task ApplyExactRollsBackEarlierFilesWhenALaterTargetFails()
    {
        using var root = new TempRoot();
        using var http = new HttpClient();
        var runtime = RecipeTestRuntime.Create(root.Path, http);
        var pack = RecipeTestRuntime.Pack(runtime);
        var client = new FakeThunderstoreClient()
            .Add("Author", "Mod", "1.0.0",
                RecipeTestRuntime.Archive(("plugins/a.dll", "old")),
                latest: false)
            .Add("Author", "Mod", "2.0.0",
                RecipeTestRuntime.Archive(
                    ("plugins/a.dll", "new"),
                    ("plugins/z.dll", "blocked")));
        var service = new RecipePackageService(runtime, _ => RecipeTestProviders.Source(client));
        (await service.ApplyExactAsync(
            pack,
            "shared",
            [new RecipePackagePin("Author", "Mod", "1.0.0", true)],
            replace: true,
            CancellationToken.None)).Succeeded.Should().BeTrue();
        var context = runtime.InspectContext(pack);
        var profileRoot = context.Layout.ProfileRoot("shared");
        var retained = Path.Combine(profileRoot, "BepInEx/plugins/Author-Mod/a.dll");
        var blocker = Path.Combine(profileRoot, "BepInEx/plugins/Author-Mod/z.dll");
        Directory.CreateDirectory(blocker);

        var change = await service.ApplyExactAsync(
            pack,
            "shared",
            [new RecipePackagePin("Author", "Mod", "2.0.0", true)],
            replace: true,
            CancellationToken.None);
        change.Succeeded.Should().BeFalse(
            "a directory in the way must fail the package write instead of replacing it");
        context = runtime.InspectContext(pack);
        context.Profiles.Read("shared").Packages.Single().Version.Should().Be("1.0.0");
        File.ReadAllText(retained).Should().Be("old");
        Directory.Exists(blocker).Should().BeTrue();
    }

    [Fact]
    public async Task DisablingTheWinnerRestoresTheShadowedLoserAndReenablingRestoresIt()
    {
        using var root = new TempRoot();
        using var http = new HttpClient();
        var runtime = RecipeTestRuntime.Create(root.Path, http);
        var pack = RecipeTestRuntime.Pack(runtime);
        var client = new FakeThunderstoreClient()
            .Add("One", "First", "1.0.0",
                RecipeTestRuntime.Archive(("patchers/shared.dll", "one")))
            .Add("Two", "Second", "1.0.0",
                RecipeTestRuntime.Archive(("patchers/shared.dll", "two")));
        var service = new RecipePackageService(runtime, _ => RecipeTestProviders.Source(client));
        (await service.ApplyExactAsync(
            pack,
            "shared",
            [
                new RecipePackagePin("One", "First", "1.0.0", true),
                new RecipePackagePin("Two", "Second", "1.0.0", true),
            ],
            replace: true,
            CancellationToken.None)).Succeeded.Should().BeTrue();
        RecipeTestRuntime.Activate(runtime, pack, "shared");
        var context = runtime.InspectContext(pack);
        var target = Path.Combine(
            context.Layout.ProfileRoot("shared"), "BepInEx/patchers/shared.dll");

        var disabled = await service.SetEnabledAsync(
            pack, ["Two/Second"], enabled: false, force: true, CancellationToken.None);
        disabled.Succeeded.Should().BeTrue(disabled.Detail);
        File.ReadAllText(target).Should().Be("one");
        var document = context.Profiles.Read("shared");
        document.Packages.Single(package => package.Key == "One/First")
            .Files.Single().ShadowPath.Should().BeEmpty();

        var enabled = await service.SetEnabledAsync(
            pack, ["Two/Second"], enabled: true, force: false, CancellationToken.None);
        enabled.Succeeded.Should().BeTrue(enabled.Detail);
        File.ReadAllText(target).Should().Be("two");

        var removed = context.Profiles.Remove(["Two/Second"], force: true);
        removed.Removed.Should().Contain("Two/Second");
        File.ReadAllText(target).Should().Be("one");
    }

    [Fact]
    public async Task UpdateKeepsEnabledStateAndRemovesOnlyOwnedStaleFiles()
    {
        using var root = new TempRoot();
        using var http = new HttpClient();
        var runtime = RecipeTestRuntime.Create(root.Path, http);
        var pack = RecipeTestRuntime.Pack(runtime);
        var client = new FakeThunderstoreClient();
        client
            .Add("Author", "Mod", "1.0.0", RecipeTestRuntime.Archive(
                ("plugins/mod.dll", "one"),
                ("plugins/old.dll", "old")))
            .Add("Author", "Mod", "2.0.0", RecipeTestRuntime.Archive(
                ("plugins/mod.dll", "two")));
        var service = new RecipePackageService(runtime, _ => RecipeTestProviders.Source(client));
        var apply = await service.ApplyExactAsync(
            pack,
            "shared",
            [new RecipePackagePin("Author", "Mod", "1.0.0", false)],
            replace: true,
            CancellationToken.None);
        apply.Succeeded.Should().BeTrue(apply.Detail);
        RecipeTestRuntime.Activate(runtime, pack, "shared");
        var context = runtime.InspectContext(pack);
        var profileRoot = context.Layout.ProfileRoot("shared");

        var change = await service.UpdateAsync(pack, ["Author/Mod"], all: false, CancellationToken.None);

        change.Succeeded.Should().BeTrue(change.Detail);
        change.Packages.Should().Equal("Author/Mod");
        var document = runtime.InspectContext(pack).Profiles.Read("shared");
        document.Packages.Single().Version.Should().Be("2.0.0");
        document.Packages.Single().Enabled.Should().BeFalse();
        File.ReadAllText(Path.Combine(
            profileRoot, "BepInEx/plugins/Author-Mod/mod.dll")).Should().Be("two");
        File.Exists(Path.Combine(
            profileRoot, "BepInEx/plugins/Author-Mod/old.dll")).Should().BeFalse();
    }

    [Fact]
    public async Task UpdateNeverDowngradesToAnOlderLatest()
    {
        using var root = new TempRoot();
        using var http = new HttpClient();
        var runtime = RecipeTestRuntime.Create(root.Path, http);
        var pack = RecipeTestRuntime.Pack(runtime);
        var client = new FakeThunderstoreClient();
        client.Add("Author", "Mod", "1.0.0",
            RecipeTestRuntime.Archive(("plugins/mod.dll", "one")));
        client.Add("Author", "Mod", "2.0.0",
            RecipeTestRuntime.Archive(("plugins/mod.dll", "two")), latest: false);
        var service = new RecipePackageService(runtime, _ => RecipeTestProviders.Source(client));
        var apply = await service.ApplyExactAsync(
            pack,
            "shared",
            [new RecipePackagePin("Author", "Mod", "2.0.0", true)],
            replace: true,
            CancellationToken.None);
        apply.Succeeded.Should().BeTrue(apply.Detail);
        RecipeTestRuntime.Activate(runtime, pack, "shared");

        var change = await service.UpdateAsync(pack, [], all: true, CancellationToken.None);

        change.Succeeded.Should().BeTrue();
        change.Warnings.Should().Contain(warning => warning.Contains("older"));
        runtime.InspectContext(pack).Profiles.Read("shared").Packages.Single().Version
            .Should().Be("2.0.0");
    }

    [Fact]
    public async Task OutdatedReportsOnlyNewerReleases()
    {
        using var root = new TempRoot();
        using var http = new HttpClient();
        var runtime = RecipeTestRuntime.Create(root.Path, http);
        var pack = RecipeTestRuntime.Pack(runtime);
        var client = new FakeThunderstoreClient();
        client
            .Add("Author", "Mod", "1.0.0",
                RecipeTestRuntime.Archive(("plugins/mod.dll", "one")))
            .Add("Author", "Mod", "2.0.0",
                RecipeTestRuntime.Archive(("plugins/mod.dll", "two")));
        var service = new RecipePackageService(runtime, _ => RecipeTestProviders.Source(client));
        await service.ApplyExactAsync(
            pack,
            "shared",
            [new RecipePackagePin("Author", "Mod", "1.0.0", true)],
            replace: true,
            CancellationToken.None);
        RecipeTestRuntime.Activate(runtime, pack, "shared");

        var rows = await service.OutdatedAsync(pack, CancellationToken.None);

        rows.Should().ContainSingle();
        rows[0].Installed.Should().Be("1.0.0");
        rows[0].Latest.Should().Be("2.0.0");
    }

    [Fact]
    public async Task DisableRefusesToOrphanEnabledDependentsUnlessForced()
    {
        using var root = new TempRoot();
        using var http = new HttpClient();
        var runtime = RecipeTestRuntime.Create(root.Path, http);
        var pack = RecipeTestRuntime.Pack(runtime);
        var client = new FakeThunderstoreClient();
        client
            .Add("Author", "Base", "1.0.0",
                RecipeTestRuntime.Archive(("plugins/base.dll", "base")))
            .Add("Author", "Top", "1.0.0",
                RecipeTestRuntime.Archive(("plugins/top.dll", "top")),
                dependencies: "Author/Base@1.0.0");
        var service = new RecipePackageService(runtime, _ => RecipeTestProviders.Source(client));
        var apply = await service.ApplyExactAsync(
            pack,
            "shared",
            [
                new RecipePackagePin("Author", "Base", "1.0.0", true),
                new RecipePackagePin("Author", "Top", "1.0.0", true),
            ],
            replace: true,
            CancellationToken.None);
        apply.Succeeded.Should().BeTrue(apply.Detail);

        var refused = await service.SetEnabledAsync(
            pack, ["Author/Base"], enabled: false, force: false, CancellationToken.None);

        refused.Succeeded.Should().BeFalse();
        refused.Code.Should().Be(RecipePackageCodes.PackageConflict);
        var forced = await service.SetEnabledAsync(
            pack, ["Author/Base"], enabled: false, force: true, CancellationToken.None);
        forced.Succeeded.Should().BeTrue(forced.Detail);
        var document = runtime.InspectContext(pack).Profiles.Read("shared");
        document.Packages.Single(package => package.Key == "Author/Base").Enabled
            .Should().BeFalse();
        document.Packages.Single(package => package.Key == "Author/Top").Enabled
            .Should().BeFalse();
    }

    [Fact]
    public async Task UpdateReplaysEachPackagesOwnChoicesAndPlanHash()
    {
        const string fomod = """
            <config>
              <moduleName>Choice</moduleName>
              <installSteps>
                <installStep name="Main">
                  <optionalFileGroups>
                    <group name="variant" type="SelectExactlyOne">
                      <plugins>
                        <plugin name="a">
                          <files><file source="A/a.esp" destination="a.esp" /></files>
                        </plugin>
                        <plugin name="b">
                          <files><file source="B/b.esp" destination="b.esp" /></files>
                        </plugin>
                      </plugins>
                    </group>
                  </optionalFileGroups>
                </installStep>
              </installSteps>
            </config>
            """;
        using var root = new TempRoot();
        using var http = new HttpClient();
        var families = FirstPartyLoaderFamilies.CreateRegistry("recipes-tests");
        var bepinex = families.Find("bepinex5.loader")!;
        families.Remove("bepinex5.loader");
        families.Register(bepinex with
        {
            InstallRules =
            [
                ProviderInstallRules.FomodInstallRule(
                    "bepinex.fomod",
                    "bepinex.plugin",
                    100,
                    gameVersion: "1.0",
                    mapDestination: destination => $"BepInEx/plugins/{destination}"),
            ],
        }, "recipes-tests");
        var firstArchive = RecipeTestRuntime.Archive(
            ("fomod/ModuleConfig.xml", fomod),
            ("A/a.esp", "first-a"),
            ("B/b.esp", "first-b"));
        var secondArchive = RecipeTestRuntime.Archive(
            ("fomod/ModuleConfig.xml", fomod),
            ("A/a.esp", "second-a"),
            ("B/b.esp", "second-b"));
        var runtime = RecipeTestRuntime.Create(root.Path, http, families: families);
        var pack = RecipeTestRuntime.Pack(runtime);
        var client = new FakeThunderstoreClient();
        client
            .Add("Author", "First", "1.0.0", firstArchive, latest: false)
            .Add("Author", "First", "2.0.0", secondArchive)
            .Add("Author", "Second", "1.0.0", firstArchive, latest: false)
            .Add("Author", "Second", "2.0.0", secondArchive);
        var service = new RecipePackageService(runtime, _ => RecipeTestProviders.Source(client));

        var apply = await service.ApplyExactAsync(
            pack,
            "shared",
            [
                new RecipePackagePin("Author", "First", "1.0.0", true)
                {
                    Choices = ["variant=a"],
                },
                new RecipePackagePin("Author", "Second", "1.0.0", true)
                {
                    Choices = ["variant=b"],
                },
            ],
            replace: true,
            CancellationToken.None);
        apply.Succeeded.Should().BeTrue(apply.Detail);
        RecipeTestRuntime.Activate(runtime, pack, "shared");
        var context = runtime.InspectContext(pack);
        var profileRoot = context.Layout.ProfileRoot("shared");
        File.ReadAllText(Path.Combine(profileRoot, "BepInEx/plugins/a.esp"))
            .Should().Be("first-a");
        File.ReadAllText(Path.Combine(profileRoot, "BepInEx/plugins/b.esp"))
            .Should().Be("first-b");

        var change = await service.UpdateAsync(
            pack, [], all: true, CancellationToken.None);

        change.Succeeded.Should().BeTrue(change.Detail);
        var document = runtime.InspectContext(pack).Profiles.Read("shared");
        var first = document.Packages.Single(package => package.Name == "First");
        var second = document.Packages.Single(package => package.Name == "Second");
        first.Version.Should().Be("2.0.0");
        second.Version.Should().Be("2.0.0");
        first.InstallChoices.Should().Equal("variant=a");
        second.InstallChoices.Should().Equal("variant=b");
        first.InstallPlanHash.Should().Be(ContentFomodPlanner.Plan(
            secondArchive,
            "1.0",
            new ContentInstallChoices(
                new Dictionary<string, string> { ["variant"] = "a" })).PlanHash);
        second.InstallPlanHash.Should().Be(ContentFomodPlanner.Plan(
            secondArchive,
            "1.0",
            new ContentInstallChoices(
                new Dictionary<string, string> { ["variant"] = "b" })).PlanHash);
        File.ReadAllText(Path.Combine(profileRoot, "BepInEx/plugins/a.esp"))
            .Should().Be("second-a");
        File.ReadAllText(Path.Combine(profileRoot, "BepInEx/plugins/b.esp"))
            .Should().Be("second-b");
    }

    [Fact]
    public async Task ApplyResolvesFileDependenciesFromTheProfileDocumentAndGameTree()
    {
        const string installedConfig = """
            <config>
              <moduleName>Installed</moduleName>
              <installSteps>
                <installStep name="Main">
                  <optionalFileGroups>
                    <group name="All" type="SelectAll">
                      <plugins>
                        <plugin name="Base">
                          <files><file source="installed.esp" destination="installed.esp" /></files>
                        </plugin>
                      </plugins>
                    </group>
                  </optionalFileGroups>
                </installStep>
              </installSteps>
            </config>
            """;
        const string dependentConfig = """
            <config>
              <moduleName>Dependent</moduleName>
              <installSteps>
                <installStep name="Main">
                  <optionalFileGroups>
                    <group name="All" type="SelectAll">
                      <plugins>
                        <plugin name="Base">
                          <files><file source="base.esp" destination="base.esp" /></files>
                        </plugin>
                      </plugins>
                    </group>
                  </optionalFileGroups>
                </installStep>
              </installSteps>
              <conditionalFileInstalls>
                <patterns>
                  <pattern>
                    <dependencies><fileDependency file="BepInEx/plugins/installed.esp" /></dependencies>
                    <files><file source="extra-profile.esp" destination="extra-profile.esp" /></files>
                  </pattern>
                  <pattern>
                    <dependencies><fileDependency file="Data/game.esp" /></dependencies>
                    <files><file source="extra-game.esp" destination="extra-game.esp" /></files>
                  </pattern>
                  <pattern>
                    <dependencies><fileDependency file="BepInEx/plugins/absent.esp" /></dependencies>
                    <files><file source="never.esp" destination="never.esp" /></files>
                  </pattern>
                </patterns>
              </conditionalFileInstalls>
            </config>
            """;
        using var root = new TempRoot();
        using var http = new HttpClient();
        var steamRoot = Path.Combine(root.Path, "steam");
        var families = FirstPartyLoaderFamilies.CreateRegistry("recipes-tests");
        var bepinex = families.Find("bepinex5.loader")!;
        families.Remove("bepinex5.loader");
        families.Register(bepinex with
        {
            InstallRules =
            [
                ProviderInstallRules.FomodInstallRule(
                    "bepinex.fomod",
                    "bepinex.plugin",
                    100,
                    gameVersion: "1.0",
                    mapDestination: destination => $"BepInEx/plugins/{destination}"),
            ],
        }, "recipes-tests");
        var runtime = RecipeTestRuntime.Create(
            root.Path,
            http,
            families: families,
            configuration: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["RL_STEAM_ROOT"] = steamRoot,
            });
        var pack = RecipeTestRuntime.Pack(runtime);
        var steamApps = Path.Combine(steamRoot, "steamapps");
        var gameDirectory = Path.Combine(steamApps, "common", "repo");
        Directory.CreateDirectory(Path.Combine(gameDirectory, "Data"));
        File.WriteAllText(Path.Combine(gameDirectory, "Data", "game.esp"), "game");
        File.WriteAllText(
            Path.Combine(steamApps, $"appmanifest_{pack.Game.Stores[0].AppId}.acf"),
            $$"""
            "AppState"
            {
                "appid" "{{pack.Game.Stores[0].AppId}}"
                "name" "{{pack.DisplayName}}"
                "StateFlags" "4"
                "installdir" "repo"
            }
            """);
        var client = new FakeThunderstoreClient();
        client
            .Add(
                "Author",
                "Installed",
                "1.0.0",
                RecipeTestRuntime.Archive(
                    ("fomod/ModuleConfig.xml", installedConfig),
                    ("installed.esp", "installed")))
            .Add(
                "Author",
                "Dependent",
                "1.0.0",
                RecipeTestRuntime.Archive(
                    ("fomod/ModuleConfig.xml", dependentConfig),
                    ("base.esp", "base"),
                    ("extra-profile.esp", "profile"),
                    ("extra-game.esp", "game"),
                    ("never.esp", "never")));
        var service = new RecipePackageService(runtime, _ => RecipeTestProviders.Source(client));

        var installed = await service.ApplyExactAsync(
            pack,
            "shared",
            [new RecipePackagePin("Author", "Installed", "1.0.0", true)],
            replace: true,
            CancellationToken.None);
        installed.Succeeded.Should().BeTrue(installed.Detail);

        var dependent = await service.ApplyExactAsync(
            pack,
            "shared",
            [new RecipePackagePin("Author", "Dependent", "1.0.0", true)],
            replace: false,
            CancellationToken.None);

        dependent.Succeeded.Should().BeTrue(dependent.Detail);
        dependent.Warnings.Should().NotContain(warning =>
            warning.Contains("file dependency"));
        dependent.Warnings.Should().NotContain(warning =>
            warning.Contains("installed-file inventory"));
        var profileRoot = runtime.InspectContext(pack).Layout.ProfileRoot("shared");
        File.Exists(Path.Combine(profileRoot, "BepInEx/plugins/installed.esp"))
            .Should().BeTrue();
        File.Exists(Path.Combine(profileRoot, "BepInEx/plugins/base.esp"))
            .Should().BeTrue();
        File.Exists(Path.Combine(profileRoot, "BepInEx/plugins/extra-profile.esp"))
            .Should().BeTrue();
        File.Exists(Path.Combine(profileRoot, "BepInEx/plugins/extra-game.esp"))
            .Should().BeTrue();
        File.Exists(Path.Combine(profileRoot, "BepInEx/plugins/never.esp"))
            .Should().BeFalse();
    }

    [Fact]
    public async Task ApplyReportsUnresolvedFileDependenciesWhenTheGameTreeIsUnavailable()
    {
        const string fomod = """
            <config>
              <moduleName>Unresolved</moduleName>
              <installSteps>
                <installStep name="Main">
                  <optionalFileGroups>
                    <group name="All" type="SelectAll">
                      <plugins>
                        <plugin name="Base">
                          <files><file source="base.esp" destination="base.esp" /></files>
                        </plugin>
                      </plugins>
                    </group>
                  </optionalFileGroups>
                </installStep>
              </installSteps>
              <conditionalFileInstalls>
                <patterns>
                  <pattern>
                    <dependencies><fileDependency file="Data/game.esp" /></dependencies>
                    <files><file source="extra.esp" destination="extra.esp" /></files>
                  </pattern>
                </patterns>
              </conditionalFileInstalls>
            </config>
            """;
        using var root = new TempRoot();
        using var http = new HttpClient();
        var families = FirstPartyLoaderFamilies.CreateRegistry("recipes-tests");
        var bepinex = families.Find("bepinex5.loader")!;
        families.Remove("bepinex5.loader");
        families.Register(bepinex with
        {
            InstallRules =
            [
                ProviderInstallRules.FomodInstallRule(
                    "bepinex.fomod",
                    "bepinex.plugin",
                    100,
                    gameVersion: "1.0",
                    mapDestination: destination => $"BepInEx/plugins/{destination}"),
            ],
        }, "recipes-tests");
        var runtime = RecipeTestRuntime.Create(root.Path, http, families: families);
        var pack = RecipeTestRuntime.Pack(runtime);
        var client = new FakeThunderstoreClient().Add(
            "Author",
            "Mod",
            "1.0.0",
            RecipeTestRuntime.Archive(
                ("fomod/ModuleConfig.xml", fomod),
                ("base.esp", "base"),
                ("extra.esp", "extra")));
        var service = new RecipePackageService(runtime, _ => RecipeTestProviders.Source(client));

        var change = await service.ApplyExactAsync(
            pack,
            "shared",
            [new RecipePackagePin("Author", "Mod", "1.0.0", true)],
            replace: true,
            CancellationToken.None);

        change.Succeeded.Should().BeTrue(change.Detail);
        change.Warnings.Should().Contain(warning =>
            warning.Contains("cannot be resolved from the available installed-file inventory"));
        var profileRoot = runtime.InspectContext(pack).Layout.ProfileRoot("shared");
        File.Exists(Path.Combine(profileRoot, "BepInEx/plugins/base.esp"))
            .Should().BeTrue();
        File.Exists(Path.Combine(profileRoot, "BepInEx/plugins/extra.esp"))
            .Should().BeFalse();
    }

    [Fact]
    public async Task NamedProfileOutdatedUpdateAndToggleLeaveActiveUntouched()
    {
        using var root = new TempRoot();
        using var http = new HttpClient();
        var runtime = RecipeTestRuntime.Create(root.Path, http);
        var pack = RecipeTestRuntime.Pack(runtime);
        var client = new FakeThunderstoreClient();
        client
            .Add("Author", "Mod", "1.0.0",
                RecipeTestRuntime.Archive(("plugins/mod.dll", "one")),
                latest: false)
            .Add("Author", "Mod", "2.0.0",
                RecipeTestRuntime.Archive(("plugins/mod.dll", "two")));
        var service = new RecipePackageService(runtime, _ => RecipeTestProviders.Source(client));
        (await service.ApplyExactAsync(
            pack,
            "active",
            [new RecipePackagePin("Author", "Mod", "1.0.0", true)],
            replace: true,
            CancellationToken.None)).Succeeded.Should().BeTrue();
        (await service.ApplyExactAsync(
            pack,
            "other",
            [new RecipePackagePin("Author", "Mod", "1.0.0", true)],
            replace: true,
            CancellationToken.None)).Succeeded.Should().BeTrue();
        RecipeTestRuntime.Activate(runtime, pack, "active");

        var outdated = await service.OutdatedAsync(pack, "other", CancellationToken.None);

        outdated.Should().ContainSingle();
        var toggle = await service.SetEnabledAsync(
            pack,
            "other",
            ["Author/Mod"],
            enabled: false,
            force: false,
            CancellationToken.None);
        toggle.Succeeded.Should().BeTrue(toggle.Detail);
        var update = await service.UpdateAsync(
            pack,
            "other",
            [],
            all: true,
            CancellationToken.None);

        update.Succeeded.Should().BeTrue(update.Detail);
        var profiles = runtime.InspectContext(pack).Profiles;
        profiles.Read("active").Packages.Single().Version.Should().Be("1.0.0");
        profiles.Read("active").Packages.Single().Enabled.Should().BeTrue();
        profiles.Read("other").Packages.Single().Version.Should().Be("2.0.0");
        profiles.Read("other").Packages.Single().Enabled.Should().BeFalse();
    }

    private sealed class TempRoot : IDisposable
    {
        internal string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "recipes-package-service-" + Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            if (Directory.Exists(Path))
                Directory.Delete(Path, recursive: true);
        }
    }
}
