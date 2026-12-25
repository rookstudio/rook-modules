using SteamImageFixtures = Re.Module.Steam.Tests.SteamArtImages;
using FluentAssertions;

namespace Re.Steam.Tests;

public sealed class SteamDiscoveryTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "re-steam-tests", Guid.NewGuid().ToString("n"));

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
    public void DiscoversAppsAcrossLibrariesAndWorkshopContent()
    {
        var primary = Path.Combine(_root, "steam");
        var second = Path.Combine(_root, "library");
        Write(@"steamapps/libraryfolders.vdf", $$"""
            "libraryfolders"
            {
                "0" { "path" "{{primary.Replace("\\", "\\\\")}}" }
                "1" { "path" "{{second.Replace("\\", "\\\\")}}" }
            }
            """, primary);
        WriteApp(primary, 1281930, "tModLoader", "tModLoader");
        WriteApp(second, 105600, "Terraria", "Terraria");
        Directory.CreateDirectory(Path.Combine(
            second, "steamapps", "workshop", "content", "1281930", "2562953970", "2026.6"));

        var environment = SteamEnvironment.Discover(
            [105600, 1281930],
            new SteamDiscoveryOptions(Root: primary, Home: _root));

        environment.Should().NotBeNull();
        environment!.FindApp(1281930)!.Name.Should().Be("tModLoader");
        environment.FindApp(1281930)!.FullyInstalled.Should().BeTrue();
        environment.FindApp(105600)!.InstallDirectory.Should().Be(
            Path.Combine(second, "steamapps", "common", "Terraria"));
        environment.WorkshopContent(1281930).Should().Be(
            Path.Combine(second, "steamapps", "workshop", "content", "1281930"));
        environment.WorkshopItem(1281930, 2562953970).Should().NotBeNull();
    }

    [Fact]
    public void DiscoverAllReadsEveryManifestAcrossLibraries()
    {
        var primary = Path.Combine(_root, "steam");
        var second = Path.Combine(_root, "library");
        Write(@"steamapps/libraryfolders.vdf", $$"""
            "libraryfolders"
            {
                "0" { "path" "{{primary.Replace("\\", "\\\\")}}" }
                "1" { "path" "{{second.Replace("\\", "\\\\")}}" }
            }
            """, primary);
        WriteApp(primary, 1281930, "tModLoader", "tModLoader");
        WriteApp(second, 105600, "Terraria", "Terraria");
        File.WriteAllText(
            Path.Combine(second, "steamapps", "appmanifest_620.acf"),
            "\"AppState\" { \"name\" ");

        var environment = SteamEnvironment.DiscoverAll(
            new SteamDiscoveryOptions(Root: primary, Home: _root));

        environment.Should().NotBeNull();
        environment!.Apps.Should().HaveCount(2);
        environment.FindApp(1281930)!.Name.Should().Be("tModLoader");
        environment.FindApp(105600)!.Name.Should().Be("Terraria");
        environment.ManifestIssues.Should().ContainSingle()
            .Which.AppId.Should().Be(620u);
    }

    [Fact]
    public void KeepsOtherAppsWhenOneManifestIsMalformed()
    {
        var root = Path.Combine(_root, "steam");
        WriteApp(root, 1281930, "tModLoader", "tModLoader");
        File.WriteAllText(
            Path.Combine(root, "steamapps", "appmanifest_105600.acf"),
            "\"AppState\" { \"name\" ");
        Directory.CreateDirectory(Path.Combine(root, "steamapps", "common", "tModLoader"));

        var environment = SteamEnvironment.Discover(
            [105600, 1281930], new SteamDiscoveryOptions(Root: root, Home: _root));

        environment!.FindApp(105600).Should().BeNull();
        environment.FindApp(1281930).Should().NotBeNull();
        environment.ManifestIssues.Should().ContainSingle()
            .Which.AppId.Should().Be(105600u);
    }

    [Fact]
    public void ArtworkPrefersTheNamedLogoAndFallsBackToACachedIcon()
    {
        var root = Path.Combine(_root, "steam");
        WriteApp(root, 105600, "Terraria", "Terraria");
        WriteApp(root, 440, "Team Fortress 2", "Team Fortress 2");
        WriteApp(root, 620, "Portal 2", "Portal 2");
        var terraria = Path.Combine(root, "appcache", "librarycache", "105600");
        var tf2 = Path.Combine(root, "appcache", "librarycache", "440");
        var portal = Path.Combine(root, "appcache", "librarycache", "620");
        var terrariaArt = Path.Combine(terraria, "content-hash");
        Directory.CreateDirectory(tf2);
        Directory.CreateDirectory(portal);
        SteamImageFixtures.WritePng(Path.Combine(terraria, "header.jpg"), 460, 215);
        SteamImageFixtures.WritePng(Path.Combine(terraria, "library_600x900.jpg"), 300, 450);
        SteamImageFixtures.WritePng(
            Path.Combine(terrariaArt, "logo.png"), 640, 360, SteamImageFixtures.Pattern.Wordmark);
        SteamImageFixtures.WritePng(Path.Combine(terrariaArt, "library_hero.jpg"), 640, 206);
        SteamImageFixtures.WritePng(Path.Combine(terrariaArt, "library_hero_blur.jpg"), 192, 62);
        SteamImageFixtures.WriteJpeg(Path.Combine(terraria, "0f1e2d3c.jpg"), 32, 32);
        SteamImageFixtures.WriteJpeg(Path.Combine(tf2, "0f1e2d3c.jpg"), 32, 32);
        SteamImageFixtures.WritePng(Path.Combine(tf2, "hero_blur.jpg"), 192, 62);
        SteamImageFixtures.WritePng(
            Path.Combine(portal, "logo.png"), 640, 360, SteamImageFixtures.Pattern.Wordmark);

        var environment = SteamEnvironment.DiscoverAll(
            new SteamDiscoveryOptions(Root: root, Home: _root));

        var artworks = environment!.Artworks(105600);
        artworks.Select(artwork => artwork.Kind).Should().Equal(
            SteamArtworkKind.Logo,
            SteamArtworkKind.Capsule,
            SteamArtworkKind.Header,
            SteamArtworkKind.Hero,
            SteamArtworkKind.Icon);
        var logo = environment.Artwork(105600);
        logo.Should().NotBeNull();
        logo!.Kind.Should().Be(SteamArtworkKind.Logo);
        logo.Path.Should().Be(Path.Combine(terrariaArt, "logo.png"));
        artworks.Single(artwork => artwork.Kind == SteamArtworkKind.Hero).Path.Should()
            .Be(Path.Combine(terrariaArt, "library_hero.jpg"));
        artworks.Any(artwork => artwork.Path.EndsWith("hero_blur.jpg", StringComparison.Ordinal))
            .Should().BeFalse();

        var icon = environment.Artwork(440);
        icon.Should().NotBeNull();
        icon!.Kind.Should().Be(SteamArtworkKind.Icon);
        icon.Path.Should().EndWith("0f1e2d3c.jpg");

        environment.Artworks(620).Select(artwork => artwork.Kind).Should()
            .Equal(SteamArtworkKind.Logo);
        environment.Artwork(999).Should().BeNull();
    }

    [Fact]
    public void ArtworkSkipsPlaceholdersCheckerboardsAndMismatchedShapes()
    {
        var root = Path.Combine(_root, "steam");
        WriteApp(root, 105600, "Terraria", "Terraria");
        var cache = Path.Combine(root, "appcache", "librarycache", "105600");
        Directory.CreateDirectory(cache);
        SteamImageFixtures.WritePng(
            Path.Combine(cache, "header.jpg"), 460, 215, SteamImageFixtures.Pattern.Solid);
        SteamImageFixtures.WritePng(
            Path.Combine(cache, "library_hero.jpg"), 480, 155, SteamImageFixtures.Pattern.Checkerboard);
        SteamImageFixtures.WritePng(
            Path.Combine(cache, "logo.png"), 640, 360, SteamImageFixtures.Pattern.Transparent);
        SteamImageFixtures.WritePng(
            Path.Combine(cache, "library_header.jpg"), 300, 300);
        SteamImageFixtures.WritePng(
            Path.Combine(cache, "unrelated.jpg"), 460, 215);
        SteamImageFixtures.WritePng(Path.Combine(cache, "library_capsule.jpg"), 300, 450);
        SteamImageFixtures.WriteJpeg(Path.Combine(cache, "square-icon.jpg"), 32, 32);

        var environment = SteamEnvironment.DiscoverAll(
            new SteamDiscoveryOptions(Root: root, Home: _root));

        environment!.Artworks(105600).Select(artwork => artwork.Kind).Should().Equal(
            SteamArtworkKind.Capsule,
            SteamArtworkKind.Icon);
    }

    [Fact]
    public void ArtworkReadsLegacyFlatCacheNames()
    {
        var root = Path.Combine(_root, "steam");
        WriteApp(root, 105600, "Terraria", "Terraria");
        var cache = Path.Combine(root, "appcache", "librarycache");
        Directory.CreateDirectory(cache);
        SteamImageFixtures.WritePng(
            Path.Combine(cache, "105600_logo.png"), 640, 360, SteamImageFixtures.Pattern.Wordmark);
        SteamImageFixtures.WritePng(Path.Combine(cache, "105600_header.jpg"), 460, 215);
        SteamImageFixtures.WritePng(Path.Combine(cache, "105600_library_hero.jpg"), 640, 206);
        SteamImageFixtures.WriteJpeg(Path.Combine(cache, "105600_icon.jpg"), 32, 32);

        var environment = SteamEnvironment.DiscoverAll(
            new SteamDiscoveryOptions(Root: root, Home: _root));

        environment!.Artworks(105600).Select(artwork => artwork.Kind).Should().Equal(
            SteamArtworkKind.Logo,
            SteamArtworkKind.Header,
            SteamArtworkKind.Hero,
            SteamArtworkKind.Icon);
    }

    [Fact]
    public void AcceptsACallerPointingAtSteamApps()
    {
        var root = Path.Combine(_root, "steam");
        Directory.CreateDirectory(Path.Combine(root, "steamapps"));

        SteamEnvironment.FindRoot(new SteamDiscoveryOptions(
            Root: Path.Combine(root, "steamapps"), Home: _root)).Should().Be(root);
    }

    [Fact]
    public void FindsTheCommonLinuxHomeRoot()
    {
        var home = Path.Combine(_root, "home");
        Directory.CreateDirectory(Path.Combine(home, ".steam", "steam", "steamapps"));

        SteamEnvironment.FindRoot(new SteamDiscoveryOptions(
            Home: home, XdgDataHome: Path.Combine(_root, "data"))).Should()
            .Be(Path.Combine(home, ".steam", "steam"));
    }

    [Fact]
    public void FindsTheFlatpakSteamRoot()
    {
        var home = Path.Combine(_root, "home");
        Directory.CreateDirectory(Path.Combine(
            home, ".var", "app", "com.valvesoftware.Steam", ".local", "share", "Steam",
            "steamapps"));

        SteamEnvironment.FindRoot(new SteamDiscoveryOptions(
            Home: home, XdgDataHome: Path.Combine(_root, "data"))).Should()
            .Be(Path.Combine(
                home, ".var", "app", "com.valvesoftware.Steam", ".local", "share", "Steam"));
    }

    [Fact]
    public void FindsTheSnapSteamRoot()
    {
        var home = Path.Combine(_root, "home");
        Directory.CreateDirectory(Path.Combine(
            home, "snap", "steam", "common", ".local", "share", "Steam", "steamapps"));

        SteamEnvironment.FindRoot(new SteamDiscoveryOptions(
            Home: home, XdgDataHome: Path.Combine(_root, "data"))).Should()
            .Be(Path.Combine(
                home, "snap", "steam", "common", ".local", "share", "Steam"));
    }

    [Fact]
    public void DoesNotDuplicateALibraryReachedThroughASymlink()
    {
        if (OperatingSystem.IsWindows())
            return;
        var real = Path.Combine(_root, "real-steam");
        var link = Path.Combine(_root, "steam-link");
        Directory.CreateDirectory(Path.Combine(real, "steamapps"));
        Directory.CreateSymbolicLink(link, real);
        Directory.CreateDirectory(Path.Combine(real, "steamapps", "common", "Game"));
        File.WriteAllText(
            Path.Combine(real, "steamapps", "appmanifest_1.acf"),
            """
            "AppState" { "name" "Game" "StateFlags" "4" "installdir" "Game" }
            """);
        File.WriteAllText(
            Path.Combine(real, "steamapps", "libraryfolders.vdf"),
            $$"""
            "libraryfolders" { "0" { "path" "{{real.Replace("\\", "\\\\")}}" } }
            """);

        var environment = SteamEnvironment.DiscoverAll(
            new SteamDiscoveryOptions(Root: link, Home: _root));

        environment!.Libraries.Should().ContainSingle();
        environment.FindApp(1)!.InstallDirectory.Should().Be(Path.Combine(real, "steamapps", "common", "Game"));
        SteamEnvironment.FindRoot(new SteamDiscoveryOptions(Root: Path.Combine(link, "steamapps")))
            .Should().Be(real);
    }

    [Fact]
    public void DiscoveryReport_NamesTheSearchedRootsWhenSteamIsAbsent()
    {
        var home = Path.Combine(_root, "empty-home");
        var report = SteamEnvironment.Describe(new SteamDiscoveryOptions(
            Home: home, XdgDataHome: Path.Combine(_root, "empty-data")));

        report.Root.Should().BeNull();
        report.Searched.Should().Contain(Path.Combine(home, ".steam", "steam"));
        report.Searched.Should().Contain(Path.Combine(
            home, "snap", "steam", "common", ".local", "share", "Steam"));
        report.Detail.Should().Contain("not found").And.Contain("searched");
    }

    [Fact]
    public void DiscoveryReport_NamesTheChosenRootAndLibraries()
    {
        var root = Path.Combine(_root, "steam");
        Directory.CreateDirectory(Path.Combine(root, "steamapps"));

        var report = SteamEnvironment.Describe(new SteamDiscoveryOptions(
            Root: root, Home: _root));

        report.Root.Should().Be(root);
        report.Libraries.Should().Equal(root);
        report.Detail.Should().Contain(root);
    }

    [Fact]
    public void FindsTheMacApplicationSupportRoot()
    {
        var home = Path.Combine(_root, "home");
        Directory.CreateDirectory(Path.Combine(
            home, "Library", "Application Support", "Steam", "steamapps"));

        SteamEnvironment.FindRoot(new SteamDiscoveryOptions(
            Home: home, XdgDataHome: Path.Combine(_root, "data"))).Should()
            .Be(Path.Combine(home, "Library", "Application Support", "Steam"));
    }

    [Fact]
    public void FindsAConfiguredProgramFilesRoot()
    {
        var programs = Path.Combine(_root, "program-files");
        Directory.CreateDirectory(Path.Combine(programs, "Steam", "steamapps"));

        SteamEnvironment.FindRoot(new SteamDiscoveryOptions(
            Home: Path.Combine(_root, "empty-home"),
            XdgDataHome: Path.Combine(_root, "empty-data"),
            ProgramFiles: programs)).Should().Be(Path.Combine(programs, "Steam"));
    }

    [Fact]
    public void RejectsAManifestInstallDirectoryThatEscapesTheLibrary()
    {
        var root = Path.Combine(_root, "steam");
        WriteApp(root, 1281930, "tModLoader", "../../outside");
        Directory.CreateDirectory(Path.Combine(_root, "outside"));

        var environment = SteamEnvironment.Discover(
            [1281930], new SteamDiscoveryOptions(Root: root, Home: _root));

        environment!.FindApp(1281930)!.FullyInstalled.Should().BeFalse();
        environment.FindApp(1281930)!.InstallDirectory.Should().Be(
            Path.GetFullPath(Path.Combine(root, "steamapps", "common")));
    }

    [Fact]
    public void ParsesTransferCountersAndTargetBuildFromTheManifest()
    {
        var root = Path.Combine(_root, "steam");
        Write(@"steamapps/appmanifest_105600.acf", """
            "AppState"
            {
                "appid" "105600"
                "name" "Terraria"
                "StateFlags" "256"
                "installdir" "Terraria"
                "buildid" "100"
                "TargetBuildID" "200"
                "SizeOnDisk" "4096"
                "BytesToDownload" "1024"
                "BytesDownloaded" "256"
                "BytesToStage" "2048"
                "BytesStaged" "512"
            }
            """, root);
        Directory.CreateDirectory(Path.Combine(root, "steamapps", "common", "Terraria"));

        var app = SteamEnvironment.Discover(
            [105600], new SteamDiscoveryOptions(Root: root, Home: _root))!.FindApp(105600)!;

        app.TargetBuildId.Should().Be("200");
        app.SizeOnDisk.Should().Be(4096);
        app.Transfer.Should().NotBeNull();
        app.Transfer!.CompletedBytes.Should().Be(768);
        app.Transfer.TotalBytes.Should().Be(3072);
        app.Transfer.Percent.Should().Be(25);
        app.Transfer.IsActive.Should().BeTrue();
    }

    [Fact]
    public void IgnoresAZeroTargetBuildAndAnEmptyTransfer()
    {
        var root = Path.Combine(_root, "steam");
        Write(@"steamapps/appmanifest_105600.acf", """
            "AppState"
            {
                "appid" "105600"
                "name" "Terraria"
                "StateFlags" "4"
                "installdir" "Terraria"
                "buildid" "100"
                "TargetBuildID" "0"
                "BytesToDownload" "0"
                "BytesDownloaded" "0"
                "BytesToStage" "0"
                "BytesStaged" "0"
            }
            """, root);
        Directory.CreateDirectory(Path.Combine(root, "steamapps", "common", "Terraria"));

        var app = SteamEnvironment.Discover(
            [105600], new SteamDiscoveryOptions(Root: root, Home: _root))!.FindApp(105600)!;

        app.TargetBuildId.Should().BeNull();
        app.Transfer.Should().BeNull();
    }

    [Fact]
    public void ParsesInstalledDepotsSharedDepotsAndDlcIds()
    {
        var root = Path.Combine(_root, "steam");
        Write(@"steamapps/appmanifest_203770.acf", """
            "AppState"
            {
                "appid" "203770"
                "name" "Stellaris"
                "StateFlags" "4"
                "installdir" "Stellaris"
                "buildid" "100"
                "InstalledDepots"
                {
                    "203771" { "manifest" "7320328967989843853" "size" "2367427154" }
                    "210897" { "manifest" "5398874466109349620" "size" "725987329" "dlcappid" "210897" }
                    "592800" { "manifest" "7911971495937246008" "size" "1700659" "dlcappid" "592800" }
                    "592801" { "manifest" "4" "dlcappid" "210897" }
                    "not-a-depot" { "manifest" "5" }
                }
                "SharedDepots"
                {
                    "228986" "228980"
                    "228988" "228980"
                    "228989" "not-an-app"
                    "not-a-depot" "228980"
                }
            }
            """, root);
        Directory.CreateDirectory(Path.Combine(root, "steamapps", "common", "Stellaris"));

        var app = SteamEnvironment.Discover(
            [203770], new SteamDiscoveryOptions(Root: root, Home: _root))!.FindApp(203770)!;

        app.InstalledDepots.Should().BeEquivalentTo(
        [
            new SteamDepot(203771, "7320328967989843853", 2367427154, null),
            new SteamDepot(210897, "5398874466109349620", 725987329, 210897),
            new SteamDepot(592800, "7911971495937246008", 1700659, 592800),
            new SteamDepot(592801, "4", null, 210897),
        ]);
        app.SharedDepots.Should().BeEquivalentTo(
        [
            new SteamSharedDepot(228986, 228980),
            new SteamSharedDepot(228988, 228980),
        ]);
        app.DlcAppIds.Should().Equal(210897u, 592800u);
    }

    [Fact]
    public void ParsesBetaKeyFromUserConfigAndKeepsExistingFields()
    {
        var root = Path.Combine(_root, "steam");
        Write(@"steamapps/appmanifest_1281930.acf", """
            "AppState"
            {
                "appid" "1281930"
                "name" "tModLoader"
                "StateFlags" "4"
                "installdir" "tModLoader"
                "buildid" "123"
                "LastUpdated" "1795704300"
                "UserConfig"
                {
                    "BetaKey" "preview-v2026.1"
                }
            }
            """, root);
        Directory.CreateDirectory(Path.Combine(root, "steamapps", "common", "tModLoader"));

        var environment = SteamEnvironment.Discover(
            [1281930], new SteamDiscoveryOptions(Root: root, Home: _root));
        var app = environment!.FindApp(1281930)!;

        app.AppId.Should().Be(1281930u);
        app.Name.Should().Be("tModLoader");
        app.InstallDirectory.Should().Be(
            Path.GetFullPath(Path.Combine(root, "steamapps", "common", "tModLoader")));
        app.LibraryRoot.Should().Be(root);
        app.BuildId.Should().Be("123");
        app.LastUpdated.Should().Be(DateTimeOffset.FromUnixTimeSeconds(1795704300));
        app.FullyInstalled.Should().BeTrue();
        app.StateFlags.Should().Be(4);
        app.BetaKey.Should().Be("preview-v2026.1");
        environment.ManifestIssues.Should().BeEmpty();
    }

    [Fact]
    public void MissingOrEmptyBetaKeyIsReadAsStable()
    {
        var root = Path.Combine(_root, "steam");
        Write(@"steamapps/appmanifest_1281930.acf", """
            "AppState"
            {
                "appid" "1281930"
                "name" "tModLoader"
                "StateFlags" "4"
                "installdir" "tModLoader"
            }
            """, root);
        Write(@"steamapps/appmanifest_105600.acf", """
            "AppState"
            {
                "appid" "105600"
                "name" "Terraria"
                "StateFlags" "4"
                "installdir" "Terraria"
                "UserConfig"
                {
                    "BetaKey" ""
                }
            }
            """, root);
        Directory.CreateDirectory(Path.Combine(root, "steamapps", "common", "tModLoader"));
        Directory.CreateDirectory(Path.Combine(root, "steamapps", "common", "Terraria"));

        var environment = SteamEnvironment.Discover(
            [1281930, 105600], new SteamDiscoveryOptions(Root: root, Home: _root));

        environment!.FindApp(1281930)!.BetaKey.Should().BeNull();
        environment.FindApp(105600)!.BetaKey.Should().BeNull();
    }

    private void WriteApp(string root, uint id, string name, string installDir)
    {
        Write($@"steamapps/appmanifest_{id}.acf", $$"""
            "AppState"
            {
                "appid" "{{id}}"
                "name" "{{name}}"
                "StateFlags" "4"
                "installdir" "{{installDir}}"
                "buildid" "123"
                "LastUpdated" "1795704300"
            }
            """, root);
        Directory.CreateDirectory(Path.Combine(root, "steamapps", "common", installDir));
    }

    private static void Write(string relative, string contents, string? root = null)
    {
        var path = Path.Combine(root ?? string.Empty, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, contents);
    }
}
