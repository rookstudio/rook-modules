using FluentAssertions;

namespace Re.Steam.Tests;

public sealed class SteamDiscoveryCacheTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "re-steam-cache-tests", Guid.NewGuid().ToString("n"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
                TestDirectory.Delete(_root);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void SameOptionsAndFilterReuseTheDiscoverySnapshotUntilInvalidated()
    {
        var root = Path.Combine(_root, "steam");
        WriteApp(root, 105600, "Before", "Terraria");
        var options = new SteamDiscoveryOptions(Root: root, Home: _root);

        var first = SteamEnvironment.Discover([105600], options);
        first.Should().NotBeNull();
        WriteApp(root, 105600, "After", "Terraria");
        var second = SteamEnvironment.Discover([105600], options);

        second.Should().BeSameAs(first);
        second!.FindApp(105600)!.Name.Should().Be("Before");

        SteamEnvironment.InvalidateDiscoveryCache(options);
        var third = SteamEnvironment.Discover([105600], options);

        third.Should().NotBeSameAs(first);
        third!.FindApp(105600)!.Name.Should().Be("After");
    }

    [Fact]
    public void DifferentRootsAndAppFiltersDoNotShareCachedEnvironments()
    {
        var firstRoot = Path.Combine(_root, "steam-a");
        var secondRoot = Path.Combine(_root, "steam-b");
        WriteApp(firstRoot, 105600, "First", "Terraria");
        WriteApp(secondRoot, 105600, "Second", "Terraria");
        var firstOptions = new SteamDiscoveryOptions(Root: firstRoot, Home: _root);
        var secondOptions = new SteamDiscoveryOptions(Root: secondRoot, Home: _root);

        var first = SteamEnvironment.Discover([105600], firstOptions);
        var second = SteamEnvironment.Discover([105600], secondOptions);

        first.Should().NotBeSameAs(second);
        first!.FindApp(105600)!.Name.Should().Be("First");
        second!.FindApp(105600)!.Name.Should().Be("Second");

        WriteApp(firstRoot, 777, "Extra", "Extra");
        var all = SteamEnvironment.DiscoverAll(firstOptions);
        var expanded = SteamEnvironment.Discover([105600, 777], firstOptions);

        all.Should().NotBeSameAs(first);
        all!.FindApp(777)!.Name.Should().Be("Extra");
        expanded.Should().NotBeSameAs(first);
        expanded!.FindApp(777)!.Name.Should().Be("Extra");

        SteamEnvironment.Describe(firstOptions).Root.Should().Be(firstRoot);
        SteamEnvironment.Describe(secondOptions).Root.Should().Be(secondRoot);
    }

    [Fact]
    public void NormalizedOptionsShareTheCacheKey()
    {
        var root = Path.Combine(_root, "steam");
        WriteApp(root, 105600, "Normalized", "Terraria");
        var plain = new SteamDiscoveryOptions(Root: root, Home: _root);
        var trailing = new SteamDiscoveryOptions(
            Root: root + Path.DirectorySeparatorChar, Home: _root + Path.DirectorySeparatorChar);

        var first = SteamEnvironment.Discover([105600], plain);
        var second = SteamEnvironment.Discover([105600], trailing);

        second.Should().BeSameAs(first);
    }

    [Fact]
    public void DescribeAndDiscoverShareTheBaseDiscoveryAndInvalidateTogether()
    {
        var primary = Path.Combine(_root, "steam");
        var second = Path.Combine(_root, "library");
        WriteApp(primary, 105600, "Terraria", "Terraria");
        WriteApp(second, 1281930, "tModLoader", "tModLoader");
        Write(primary, "steamapps/libraryfolders.vdf", $$"""
            "libraryfolders"
            {
                "0" { "path" "{{primary.Replace("\\", "\\\\")}}" }
                "1" { "path" "{{second.Replace("\\", "\\\\")}}" }
            }
            """);
        var options = new SteamDiscoveryOptions(Root: primary, Home: _root);

        SteamEnvironment.Discover([105600], options);
        SteamEnvironment.Describe(options).Libraries.Should().HaveCount(2);
        Write(primary, "steamapps/libraryfolders.vdf", $$"""
            "libraryfolders"
            {
                "0" { "path" "{{primary.Replace("\\", "\\\\")}}" }
            }
            """);
        SteamEnvironment.Describe(options).Libraries.Should().HaveCount(2);

        SteamEnvironment.InvalidateDiscoveryCache(options);
        SteamEnvironment.Describe(options).Libraries.Should().ContainSingle()
            .Which.Should().Be(primary);
    }

    private static void WriteApp(string root, uint id, string name, string installDirectory)
    {
        Write(root, $@"steamapps/appmanifest_{id}.acf", $$"""
            "AppState"
            {
                "appid" "{{id}}"
                "name" "{{name}}"
                "StateFlags" "4"
                "installdir" "{{installDirectory}}"
                "buildid" "123"
                "LastUpdated" "1795704300"
            }
            """);
        Directory.CreateDirectory(Path.Combine(root, "steamapps", "common", installDirectory));
    }

    private static void Write(string root, string relative, string contents)
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, contents);
    }
}
