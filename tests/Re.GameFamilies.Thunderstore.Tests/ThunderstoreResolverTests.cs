namespace Re.GameFamilies.Thunderstore.Tests;

internal sealed class FakeThunderstoreClient : IThunderstoreClient
{
    private readonly IReadOnlyList<ThunderstorePackageVersion> _versions;

    public FakeThunderstoreClient(params ThunderstorePackageVersion[] versions) =>
        _versions = versions;

    public int SearchCount { get; private set; }

    public Task<ThunderstoreSearchPage> SearchAsync(
        string query,
        int limit,
        CancellationToken ct)
    {
        SearchCount++;
        var packages = _versions
            .Where(version => version.Name.Equals(query, StringComparison.OrdinalIgnoreCase))
            .Select(version => new ThunderstorePackageSummary(
                version.Namespace,
                version.Name,
                version.Description,
                0,
                null,
                false,
                version.IconUrl))
            .DistinctBy(package => package.Key)
            .ToArray();
        return Task.FromResult(new ThunderstoreSearchPage(packages, packages.Length));
    }

    public Task<ThunderstorePackageVersion> GetLatestAsync(
        string @namespace,
        string name,
        CancellationToken ct) =>
        Task.FromResult(Get(@namespace, name, version: null));

    public Task<ThunderstorePackageVersion> GetVersionAsync(
        string @namespace,
        string name,
        string version,
        CancellationToken ct) =>
        Task.FromResult(Get(@namespace, name, version));

    public Task<ThunderstoreDownload> DownloadAsync(
        ThunderstorePackageVersion version,
        CancellationToken ct) =>
        throw new NotSupportedException("The resolver never downloads.");

    private ThunderstorePackageVersion Get(string @namespace, string name, string? version)
    {
        var match = _versions.FirstOrDefault(candidate =>
            candidate.Namespace.Equals(@namespace, StringComparison.OrdinalIgnoreCase)
            && candidate.Name.Equals(name, StringComparison.OrdinalIgnoreCase)
            && (version is null || candidate.Version.Equals(version, StringComparison.Ordinal)));
        return match ?? throw new ThunderstoreNotFoundException(
            $"No fixture package {@namespace}/{name}@{version ?? "latest"}.");
    }
}

public sealed class ThunderstoreResolverTests
{
    private static ThunderstorePackageVersion Version(
        string @namespace,
        string name,
        string version,
        params string[] dependencies) =>
        new(@namespace, name, version, null, "https://thunderstore.io/pkg.zip", dependencies, null);

    private static ThunderstoreResolver Resolver(params ThunderstorePackageVersion[] versions) =>
        new(new FakeThunderstoreClient(versions), "BepInEx", "BepInExPack");

    [Fact]
    public async Task ResolvesExactDependencyClosureAndSeparatesLoader()
    {
        var resolver = Resolver(
            Version("Owner", "A", "1.0.0", "Owner/B@1.0.0", "BepInEx-BepInExPack-5.4.0"),
            Version("Owner", "B", "1.0.0", "Owner/C@2.0.0"),
            Version("Owner", "C", "2.0.0"),
            Version("BepInEx", "BepInExPack", "5.4.0"));

        var resolution = await resolver.ResolveAsync(
            ["Owner/A@1.0.0"], CancellationToken.None);

        Assert.Equal(new[] { "Owner-A-1.0.0" }, resolution.Requested.Select(r => r.FullVersion));
        Assert.Equal(
            ["Owner-B-1.0.0", "Owner-C-2.0.0"],
            resolution.Dependencies.Select(r => r.FullVersion));
        Assert.Equal(3, resolution.Versions.Count);
        Assert.DoesNotContain(
            resolution.Versions, version => version.Name == "BepInExPack");
        var loader = Assert.Single(resolution.LoaderRequirements);
        Assert.Equal("BepInEx/BepInExPack", loader.Key);
        Assert.Equal("5.4.0", loader.Version);
        Assert.Empty(resolution.Warnings);
    }

    [Fact]
    public async Task RecordsLoaderTokenAsRequested()
    {
        var resolver = Resolver(Version("BepInEx", "BepInExPack", "5.4.0"));

        var resolution = await resolver.ResolveAsync(
            ["BepInEx/BepInExPack"], CancellationToken.None);

        Assert.Equal(new[] { "BepInEx-BepInExPack-5.4.0" }, resolution.Requested.Select(r => r.FullVersion));
        Assert.Empty(resolution.Dependencies);
        Assert.Single(resolution.Versions);
        Assert.Empty(resolution.LoaderRequirements);
    }

    [Fact]
    public async Task CyclicDependenciesResolveOnce()
    {
        var resolver = Resolver(
            Version("Owner", "A", "1.0.0", "Owner/B@1.0.0"),
            Version("Owner", "B", "1.0.0", "Owner/A@1.0.0"));

        var resolution = await resolver.ResolveAsync(["Owner/A@1.0.0"], CancellationToken.None);

        Assert.Equal(new[] { "Owner-A-1.0.0" }, resolution.Requested.Select(r => r.FullVersion));
        Assert.Equal(new[] { "Owner-B-1.0.0" }, resolution.Dependencies.Select(r => r.FullVersion));
        Assert.Equal(2, resolution.Versions.Count);
        Assert.Empty(resolution.Warnings);
    }

    [Fact]
    public async Task DuplicateExactPinsKeepFirstAndWarn()
    {
        var resolver = Resolver(
            Version("Owner", "A", "1.0.0"),
            Version("Owner", "A", "2.0.0"));

        var resolution = await resolver.ResolveAsync(
            ["Owner/A@1.0.0", "Owner/A@2.0.0"], CancellationToken.None);

        var requested = Assert.Single(resolution.Requested);
        Assert.Equal("1.0.0", requested.Version);
        var warning = Assert.Single(resolution.Warnings);
        Assert.Contains("pinned", warning);
    }

    [Fact]
    public async Task BareDisplayNameFallsBackToSearch()
    {
        var client = new FakeThunderstoreClient(Version("Owner", "A", "1.0.0"));
        var resolver = new ThunderstoreResolver(client, "BepInEx", "BepInExPack");

        var resolution = await resolver.ResolveAsync(["A"], CancellationToken.None);

        Assert.Equal(1, client.SearchCount);
        Assert.Equal(new[] { "Owner-A-1.0.0" }, resolution.Requested.Select(r => r.FullVersion));
    }

    [Fact]
    public async Task WarnsOnUnversionedDependency()
    {
        var resolver = Resolver(
            Version("Owner", "A", "1.0.0", "Owner/B"),
            Version("Owner", "B", "1.0.0"));

        var resolution = await resolver.ResolveAsync(["Owner/A@1.0.0"], CancellationToken.None);

        Assert.Empty(resolution.Dependencies);
        var warning = Assert.Single(resolution.Warnings);
        Assert.Contains("without a version", warning);
    }

    [Fact]
    public async Task RefusesOversizedDependencyGraph()
    {
        var versions = Enumerable.Range(0, ThunderstoreResolver.MaxNodes + 1)
            .Select(index => Version(
                "Owner",
                $"P{index}",
                "1.0.0",
                index < ThunderstoreResolver.MaxNodes
                    ? new[] { $"Owner/P{index + 1}@1.0.0" }
                    : Array.Empty<string>()))
            .ToArray();
        var resolver = Resolver(versions);

        await Assert.ThrowsAsync<ThunderstoreException>(
            () => resolver.ResolveAsync(["Owner/P0@1.0.0"], CancellationToken.None));
    }
}
