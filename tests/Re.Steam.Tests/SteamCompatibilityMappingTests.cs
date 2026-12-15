using FluentAssertions;

namespace Re.Steam.Tests;

public sealed class SteamCompatibilityMappingTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "re-steam-mapping-tests", Guid.NewGuid().ToString("n"));

    public SteamCompatibilityMappingTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "config"));
        File.WriteAllText(
            Config,
            """
            "InstallConfigStore"
            {
                "Software"
                {
                    "Valve"
                    {
                        "Steam"
                        {
                            "KeepMe" "unchanged"
                            "CompatToolMapping"
                            {
                                "105600"
                                {
                                    "name" "old-tool"
                                    "config" ""
                                    "priority" "100"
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

    private string Config => Path.Combine(_root, "config", "config.vdf");

    [Fact]
    public void PreviewReportsTheChangeWithoutWriting()
    {
        var before = File.ReadAllText(Config);

        var preview = SteamCompatibilityMapping.Preview(_root, 294100, "GE-Proton11-16");

        preview.Changed.Should().BeTrue();
        preview.Path.Should().Be(Config);
        preview.Tool.Should().Be("GE-Proton11-16");
        File.ReadAllText(Config).Should().Be(before);
    }

    [Fact]
    public void ApplyWritesTheMappingAndKeepsUnrelatedKeys()
    {
        var applied = SteamCompatibilityMapping.Apply(_root, 294100, "GE-Proton11-16");

        applied.Changed.Should().BeTrue();
        applied.BackupPath.Should().NotBeNull();
        File.Exists(applied.BackupPath!).Should().BeTrue();
        var text = File.ReadAllText(Config);
        text.Should().Contain("\"KeepMe\" \"unchanged\"");
        var probe = SteamLaunchConfigurationProbe.Inspect(_root, 294100);
        probe.CompatTool.Should().Be("GE-Proton11-16");
        probe.CompatPriority.Should().Be(250);
        probe.CompatToolIsGlobal.Should().BeFalse();
    }

    [Fact]
    public void GlobalMappingAppliesToAnAppWithoutAPerAppEntry()
    {
        SteamCompatibilityMapping.Apply(_root, 0, "GE-Proton11-16", global: true);

        var probe = SteamLaunchConfigurationProbe.Inspect(_root, 294100);
        probe.CompatTool.Should().Be("GE-Proton11-16");
        probe.CompatToolIsGlobal.Should().BeTrue();
    }

    [Fact]
    public void ClearingRemovesThePerAppEntryAndFallsBackToTheDefault()
    {
        SteamCompatibilityMapping.Apply(_root, 0, "default-tool", global: true);
        SteamCompatibilityMapping.Apply(_root, 294100, "app-tool");
        SteamCompatibilityMapping.Apply(_root, 294100, null);

        var probe = SteamLaunchConfigurationProbe.Inspect(_root, 294100);
        probe.CompatTool.Should().Be("default-tool");
        probe.CompatToolIsGlobal.Should().BeTrue();
    }

    [Fact]
    public void InvalidConfigIsRefusedWithoutWriting()
    {
        File.WriteAllText(Config, "\"InstallConfigStore\" {");

        Action act = () => SteamCompatibilityMapping.Apply(_root, 294100, "tool");

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*could not be parsed*");
        File.ReadAllText(Config).Should().Be("\"InstallConfigStore\" {");
    }
}
