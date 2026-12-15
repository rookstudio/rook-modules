using FluentAssertions;

namespace Re.Steam.Tests;

public sealed class SteamLaunchConfigurationTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "re-steam-launch-config-tests", Guid.NewGuid().ToString("n"));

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
    public void ReadsLaunchOptionsAndACustomCompatibilityTool()
    {
        WriteConfig(
            """
            "InstallConfigStore"
            {
                "Software"
                {
                    "Valve"
                    {
                        "Steam"
                        {
                            "CompatToolMapping"
                            {
                                "4508340"
                                {
                                    "name" "DW-Proton Latest"
                                    "config" ""
                                    "priority" "250"
                                }
                            }
                        }
                    }
                }
            }
            """);
        WriteUserConfig(
            "477198179",
            """
            "UserLocalConfigStore"
            {
                "Software"
                {
                    "Valve"
                    {
                        "Steam"
                        {
                            "apps"
                            {
                                "4508340"
                                {
                                    "LaunchOptions" "NO_GAMESCOPE=1 game-run %command%"
                                }
                            }
                        }
                    }
                }
            }
            """,
            new DateTime(2026, 11, 20, 10, 0, 0, DateTimeKind.Utc));
        var tool = Path.Combine(_root, "compatibilitytools.d", "DW-Proton Latest");
        Directory.CreateDirectory(tool);
        File.WriteAllText(Path.Combine(tool, "version"), "1794582524 dwproton-11.0-17");

        var configuration = SteamLaunchConfigurationProbe.Inspect(_root, 4508340);

        configuration.UserId.Should().Be("477198179");
        configuration.LaunchOptions.Should().Be("NO_GAMESCOPE=1 game-run %command%");
        configuration.HasLaunchOptions.Should().BeTrue();
        configuration.CompatTool.Should().Be("DW-Proton Latest");
        configuration.CompatPriority.Should().Be(250);
        configuration.CompatToolInstalled.Should().BeTrue();
        configuration.CompatToolVersion.Should().Be("dwproton-11.0-17");
        configuration.Detail.Should().Contain("dwproton-11.0-17");
        configuration.Detail.Should().Contain("game-run");
    }

    [Fact]
    public void PrefersTheNewestUserThatRecordedTheApp()
    {
        WriteUserConfig(
            "111",
            """
            "UserLocalConfigStore" { "Software" { "Valve" { "Steam" { "apps" {
                "4508340" { "LaunchOptions" "old %command%" } } } } } }
            """,
            new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        WriteUserConfig(
            "222",
            """
            "UserLocalConfigStore" { "Software" { "Valve" { "Steam" { "apps" {
                "4508340" { "LaunchOptions" "new %command%" } } } } } }
            """,
            new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc));

        var configuration = SteamLaunchConfigurationProbe.Inspect(_root, 4508340);

        configuration.UserId.Should().Be("222");
        configuration.LaunchOptions.Should().Be("new %command%");
    }

    [Fact]
    public void UsesTheGlobalCompatibilityDefaultWhenTheAppHasNoMapping()
    {
        WriteConfig(
            """
            "InstallConfigStore" { "Software" { "Valve" { "Steam" { "CompatToolMapping" {
                "0" { "name" "proton_experimental" "priority" "250" } } } } } }
            """);
        Directory.CreateDirectory(Path.Combine(
            _root, "steamapps", "common", "Proton - Experimental"));

        var configuration = SteamLaunchConfigurationProbe.Inspect(_root, 4508340);

        configuration.CompatTool.Should().Be("proton_experimental");
        configuration.CompatToolIsGlobal.Should().BeTrue();
        configuration.CompatPriority.Should().Be(250);
        configuration.CompatToolInstalled.Should().BeTrue();
        configuration.Detail.Should().Contain("global default");
    }

    [Fact]
    public void APerAppMappingWinsOverTheGlobalDefault()
    {
        WriteConfig(
            """
            "InstallConfigStore"
            {
                "Software"
                {
                    "Valve"
                    {
                        "Steam"
                        {
                            "CompatToolMapping"
                            {
                                "0" { "name" "proton_experimental" }
                                "4508340" { "name" "DW-Proton Latest" "priority" "250" }
                            }
                        }
                    }
                }
            }
            """);

        var configuration = SteamLaunchConfigurationProbe.Inspect(_root, 4508340);

        configuration.CompatTool.Should().Be("DW-Proton Latest");
        configuration.CompatToolIsGlobal.Should().BeFalse();
        configuration.CompatPriority.Should().Be(250);
    }

    [Fact]
    public void AMissingGlobalCompatibilityToolIsReportedAsNotInstalled()
    {
        WriteConfig(
            """
            "InstallConfigStore" { "Software" { "Valve" { "Steam" { "CompatToolMapping" {
                "0" { "name" "GE-Proton" } } } } } }
            """);

        var configuration = SteamLaunchConfigurationProbe.Inspect(_root, 4508340);

        configuration.CompatTool.Should().Be("GE-Proton");
        configuration.CompatToolIsGlobal.Should().BeTrue();
        configuration.CompatToolInstalled.Should().BeFalse();
        configuration.Detail.Should().Contain("global compatibility tool")
            .And.Contain("not installed");
    }

    [Fact]
    public void AMappedToolThatIsAbsentIsReportedAsNotInstalled()
    {
        WriteConfig(
            """
            "InstallConfigStore" { "Software" { "Valve" { "Steam" { "CompatToolMapping" {
                "4508340" { "name" "DW-Proton Latest" } } } } } }
            """);

        var configuration = SteamLaunchConfigurationProbe.Inspect(_root, 4508340);

        configuration.CompatToolInstalled.Should().BeFalse();
        configuration.Detail.Should().Contain("mapped but not installed");
    }

    [Fact]
    public void FindsABuiltInProtonToolInASecondaryLibrary()
    {
        var secondary = Path.Combine(_root, "library");
        Directory.CreateDirectory(Path.Combine(secondary, "steamapps", "common", "Proton - Experimental"));
        Directory.CreateDirectory(Path.Combine(_root, "steamapps"));
        Directory.CreateDirectory(Path.Combine(_root, "config"));
        File.WriteAllText(
            Path.Combine(_root, "steamapps", "libraryfolders.vdf"),
            $$"""
            "libraryfolders"
            {
                "0" { "path" "{{_root.Replace("\\", "\\\\")}}" }
                "1" { "path" "{{secondary.Replace("\\", "\\\\")}}" }
            }
            """);
        File.WriteAllText(
            Path.Combine(_root, "config", "config.vdf"),
            """
            "InstallConfigStore" { "Software" { "Valve" { "Steam" { "CompatToolMapping" {
                "4508340" { "name" "proton_experimental" } } } } } }
            """);

        var environment = SteamEnvironment.Discover(
            [4508340], new SteamDiscoveryOptions(Root: _root, Home: _root))!;
        var configuration = environment.LaunchConfiguration(4508340);

        configuration.CompatTool.Should().Be("proton_experimental");
        configuration.CompatToolInstalled.Should().BeTrue();
    }

    [Fact]
    public void MissingAndMalformedFilesAreEvidenceNotErrors()
    {
        var absent = SteamLaunchConfigurationProbe.Inspect(_root, 4508340);
        absent.HasCompatTool.Should().BeFalse();
        absent.HasLaunchOptions.Should().BeFalse();
        absent.Detail.Should().Contain("No compatibility tool");

        Directory.CreateDirectory(Path.Combine(_root, "config"));
        File.WriteAllText(Path.Combine(_root, "config", "config.vdf"), "\"InstallConfigStore\" {");
        var malformed = SteamLaunchConfigurationProbe.Inspect(_root, 4508340);
        malformed.HasCompatTool.Should().BeFalse();
        malformed.Detail.Should().Contain("unreadable");
    }

    [Fact]
    public void TheEnvironmentExposesTheSameProbe()
    {
        WriteConfig(
            """
            "InstallConfigStore" { "Software" { "Valve" { "Steam" { "CompatToolMapping" {
                "4508340" { "name" "proton_experimental" "priority" "250" } } } } } }
            """);
        Directory.CreateDirectory(Path.Combine(_root, "steamapps", "common", "Proton - Experimental"));

        var environment = SteamEnvironment.Discover(
            [4508340],
            new SteamDiscoveryOptions(Root: _root, Home: _root))!;

        var configuration = environment.LaunchConfiguration(4508340);

        configuration.CompatTool.Should().Be("proton_experimental");
        configuration.CompatToolInstalled.Should().BeTrue();
    }

    [Fact]
    public void RereadsAConfigAfterItsStampChanges()
    {
        WriteConfig(
            """
            "InstallConfigStore" { "Software" { "Valve" { "Steam" { "CompatToolMapping" {
                "4508340" { "name" "proton_experimental" } } } } } }
            """);
        SteamLaunchConfigurationProbe.Inspect(_root, 4508340)
            .CompatTool.Should().Be("proton_experimental");

        WriteConfig(
            """
            "InstallConfigStore" { "Software" { "Valve" { "Steam" { "CompatToolMapping" {
                "4508340" { "name" "proton_hotfix" } } } } } }
            """);
        File.SetLastWriteTimeUtc(
            Path.Combine(_root, "config", "config.vdf"),
            DateTime.UtcNow.AddMinutes(1));

        SteamLaunchConfigurationProbe.Inspect(_root, 4508340)
            .CompatTool.Should().Be("proton_hotfix");
    }

    private void WriteConfig(string text)
    {
        var directory = Path.Combine(_root, "config");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "config.vdf"), text);
    }

    private void WriteUserConfig(string user, string text, DateTime modifiedUtc)
    {
        var directory = Path.Combine(_root, "userdata", user, "config");
        Directory.CreateDirectory(directory);
        var file = Path.Combine(directory, "localconfig.vdf");
        File.WriteAllText(file, text);
        File.SetLastWriteTimeUtc(file, modifiedUtc);
    }
}
