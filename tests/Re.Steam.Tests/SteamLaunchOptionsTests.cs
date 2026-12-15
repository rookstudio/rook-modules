using FluentAssertions;

namespace Re.Steam.Tests;

public sealed class SteamLaunchOptionsTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "re-steam-launch-tests", Guid.NewGuid().ToString("n"));

    public SteamLaunchOptionsTests()
    {
        var config = Path.Combine(_root, "userdata", "12345", "config");
        Directory.CreateDirectory(config);
        File.WriteAllText(
            Path.Combine(config, "localconfig.vdf"),
            """
            "UserLocalConfigStore"
            {
                "KeepMe" "unchanged"
                "Software"
                {
                    "Valve"
                    {
                        "Steam"
                        {
                            "apps"
                            {
                                "105600"
                                {
                                    "LaunchOptions" "-old"
                                }
                            }
                        }
                    }
                }
            }
            """);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private string Config => Path.Combine(_root, "userdata", "12345", "config", "localconfig.vdf");

    [Fact]
    public void ReadReturnsTheCurrentOptionWithoutWriting()
    {
        var before = File.ReadAllText(Config);

        var read = SteamLaunchOptions.Read(_root, 105600);

        read.Before.Should().Be("-old");
        read.After.Should().Be("-old");
        read.Changed.Should().BeFalse();
        read.UserId.Should().Be("12345");
        File.ReadAllText(Config).Should().Be(before);
    }

    [Fact]
    public void PreviewDoesNotWriteAndReportsTheReplacement()
    {
        var before = File.ReadAllText(Config);

        var preview = SteamLaunchOptions.Preview(_root, 105600, "-force-vulkan");

        preview.Before.Should().Be("-old");
        preview.After.Should().Be("-force-vulkan");
        preview.Changed.Should().BeTrue();
        File.ReadAllText(Config).Should().Be(before);
    }

    [Fact]
    public void SettingTheSameOptionDoesNotRewriteTheFile()
    {
        var before = File.ReadAllText(Config);

        var applied = SteamLaunchOptions.Apply(_root, 105600, "-old");

        applied.Changed.Should().BeFalse();
        applied.BackupPath.Should().BeNull();
        File.ReadAllText(Config).Should().Be(before);
    }

    [Fact]
    public void ApplyWritesTheOptionWithBackupAndKeepsUnrelatedKeys()
    {
        var applied = SteamLaunchOptions.Apply(_root, 105600, "-force-vulkan");

        applied.Changed.Should().BeTrue();
        applied.BackupPath.Should().NotBeNull();
        File.Exists(applied.BackupPath!).Should().BeTrue();
        var text = File.ReadAllText(Config);
        text.Should().Contain("\"KeepMe\" \"unchanged\"");
        SteamLaunchConfigurationProbe.Inspect(_root, 105600)
            .LaunchOptions.Should().Be("-force-vulkan");
    }

    [Fact]
    public void ClearingRemovesTheOption()
    {
        SteamLaunchOptions.Apply(_root, 105600, null);

        SteamLaunchConfigurationProbe.Inspect(_root, 105600)
            .LaunchOptions.Should().BeNull();
        File.ReadAllText(Config).Should().NotContain("LaunchOptions");
    }

    [Fact]
    public void ExplicitUserSelectsThatUsersConfig()
    {
        var second = Path.Combine(_root, "userdata", "99999", "config");
        Directory.CreateDirectory(second);
        File.WriteAllText(
            Path.Combine(second, "localconfig.vdf"),
            """
            "UserLocalConfigStore"
            {
                "Software" { "Valve" { "Steam" { "apps" { "105600" { "LaunchOptions" "-other" } } } } }
            }
            """);
        File.SetLastWriteTimeUtc(Path.Combine(second, "localconfig.vdf"), DateTime.UtcNow.AddDays(1));

        var read = SteamLaunchOptions.Read(_root, 105600, userId: "12345");
        read.UserId.Should().Be("12345");
        read.Before.Should().Be("-old");

        var applied = SteamLaunchOptions.Apply(_root, 105600, "-selected", userId: "12345");
        applied.UserId.Should().Be("12345");
        SteamLaunchOptions.Read(_root, 105600, userId: "12345").Before.Should().Be("-selected");
        SteamLaunchOptions.Read(_root, 105600).Before.Should().Be("-other");
    }

    [Fact]
    public void MissingUserConfigIsRefused()
    {
        Action act = () => SteamLaunchOptions.Apply(_root, 105600, "-new", userId: "99999");

        act.Should().Throw<FileNotFoundException>();
    }
}
