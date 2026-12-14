using System.IO.Compression;
using System.Security.Cryptography;
using FluentAssertions;
using Re.GameFamilies.Thunderstore;
using Re.Module.Sdk;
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
        Re.Product.IPackAdmission? admission = null)
    {
        var catalog = PackCatalog.LoadEmbedded(
            typeof(RecipesModule).Assembly,
            RecipeTestProviders.Vocabulary);
        return new RecipeRuntime(
            new ProductPaths(
                Path.Combine(root, "data"),
                Path.Combine(root, "config"),
                Path.Combine(root, "cache")),
            new ModuleOptions(false, null, new Dictionary<string, string>()),
            catalog,
            RecipeTestProviders.Vocabulary,
            http,
            processes: null,
            allowEffects: catalog.IsTrusted,
            admission: admission,
            sourceFactory: clientFactory is null
                ? null
                : pack => RecipeTestProviders.Source(clientFactory(pack)));
    }

    public static GamePack Pack(RecipeRuntime runtime) =>
        runtime.Packs.First(pack => pack.Id == "repo");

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
    public async Task ApplyExactRejectsCollidingDestinationsAndWritesNoPackageFiles()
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

        change.Succeeded.Should().BeFalse();
        change.Code.Should().Be(RecipePackageCodes.PackageCollision);
        var path = Path.Combine(
            runtime.InspectContext(pack).Layout.ProfileRoot("shared"),
            "BepInEx/patchers/shared.dll");
        File.Exists(path).Should().BeFalse();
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
