using FluentAssertions;

namespace Re.Steam.Tests;

public sealed class SteamInstallStateTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "re-steam-state-tests", Guid.NewGuid().ToString("n"));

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

    [Theory]
    [InlineData(0, false, SteamInstallState.NotInstalled)]
    [InlineData(1, false, SteamInstallState.NotInstalled)]
    [InlineData(4, true, SteamInstallState.Installed)]
    [InlineData(4, false, SteamInstallState.FilesCorrupt)]
    [InlineData(2, true, SteamInstallState.UpdatePending)]
    [InlineData(6, true, SteamInstallState.UpdatePending)]
    [InlineData(2, false, SteamInstallState.NotInstalled)]
    [InlineData(6, false, SteamInstallState.NotInstalled)]
    [InlineData(8, false, SteamInstallState.Queued)]
    [InlineData(12, true, SteamInstallState.Queued)]
    [InlineData(256, false, SteamInstallState.Installing)]
    [InlineData(131072, false, SteamInstallState.Installing)]
    [InlineData(32, true, SteamInstallState.FilesCorrupt)]
    [InlineData(128, true, SteamInstallState.FilesCorrupt)]
    [InlineData(16, true, SteamInstallState.Unknown)]
    public void MapsStateFlagsToStableTokens(int flags, bool fullyInstalled, string expected)
    {
        SteamInstallState.FromStateFlags(flags, fullyInstalled).Should().Be(expected);
    }

    [Fact]
    public void StableTokensKeepTheirWireNames()
    {
        SteamInstallState.Unknown.Should().Be("unknown");
        SteamInstallState.Unavailable.Should().Be("unavailable");
        SteamInstallState.NotInstalled.Should().Be("not-installed");
        SteamInstallState.Queued.Should().Be("queued");
        SteamInstallState.Installing.Should().Be("installing");
        SteamInstallState.UpdatePending.Should().Be("update-pending");
        SteamInstallState.Installed.Should().Be("installed");
        SteamInstallState.FilesCorrupt.Should().Be("files-corrupt");
    }

    [Fact]
    public void ReadsStateFlagsFromManifestAndExposesTheMapping()
    {
        var app = Discover(105600, flags: "256", createDirectory: false);

        app.StateFlags.Should().Be(256);
        app.FullyInstalled.Should().BeFalse();
        app.InstallState.Should().Be(SteamInstallState.Installing);
    }

    [Fact]
    public void FullyInstalledAppWithItsDirectoryMapsToInstalled()
    {
        var app = Discover(105600, flags: "4", createDirectory: true);

        app.StateFlags.Should().Be(4);
        app.FullyInstalled.Should().BeTrue();
        app.InstallState.Should().Be(SteamInstallState.Installed);
    }

    [Fact]
    public void FullyInstalledFlagWithoutDirectoryMapsToCorruptFiles()
    {
        var app = Discover(105600, flags: "4", createDirectory: false);

        app.StateFlags.Should().Be(4);
        app.FullyInstalled.Should().BeFalse();
        app.InstallState.Should().Be(SteamInstallState.FilesCorrupt);
    }

    [Fact]
    public void MissingStateFlagsReadAsZeroAndNotInstalled()
    {
        var app = Discover(105600, flags: null, createDirectory: false);

        app.StateFlags.Should().Be(0);
        app.FullyInstalled.Should().BeFalse();
        app.InstallState.Should().Be(SteamInstallState.NotInstalled);
    }

    private SteamApp Discover(uint id, string? flags, bool createDirectory)
    {
        var root = Path.Combine(_root, "steam");
        Directory.CreateDirectory(Path.Combine(root, "steamapps"));
        var stateFlags = flags is null
            ? string.Empty
            : $@"""StateFlags"" ""{flags}""";
        File.WriteAllText(
            Path.Combine(root, "steamapps", $"appmanifest_{id}.acf"),
            $$"""
            "AppState"
            {
                "name" "Terraria"
                {{stateFlags}}
                "installdir" "Terraria"
                "buildid" "123"
            }
            """);
        if (createDirectory)
            Directory.CreateDirectory(Path.Combine(root, "steamapps", "common", "Terraria"));

        var environment = SteamEnvironment.Discover(
            [id], new SteamDiscoveryOptions(Root: root, Home: _root));
        return environment!.FindApp(id)!;
    }
}
