using Re.Module.Library.Import;
using System.Runtime.InteropServices;
using FluentAssertions;

namespace Re.Module.Library.Tests;

/// <summary>The library store must use the host's native per-user layout; an XDG fallback is
/// correct on Linux and wrong on Windows/macOS.</summary>
public sealed class LibraryPathsTests
{
    [Fact]
    public void DataAndCacheRootsUseTheNativeHostLayout()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string expectedData;
        string expectedConfig;
        string expectedCache;
        if (OperatingSystem.IsWindows())
        {
            expectedData = Environment.GetFolderPath(
                Environment.SpecialFolder.LocalApplicationData);
            expectedConfig = Environment.GetFolderPath(
                Environment.SpecialFolder.ApplicationData);
            expectedCache = expectedData;
        }
        else if (OperatingSystem.IsMacOS())
        {
            expectedData = Path.Combine(home, "Library", "Application Support");
            expectedConfig = expectedData;
            expectedCache = Path.Combine(home, "Library", "Caches");
        }
        else
        {
            expectedData = Environment.GetEnvironmentVariable("XDG_DATA_HOME")
                ?? Path.Combine(home, ".local", "share");
            expectedConfig = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME")
                ?? Path.Combine(home, ".config");
            expectedCache = Environment.GetEnvironmentVariable("XDG_CACHE_HOME")
                ?? Path.Combine(home, ".cache");
        }

        LibraryPaths.DataHome.Should().Be(Path.GetFullPath(expectedData));
        LibraryPaths.ConfigHome.Should().Be(Path.GetFullPath(expectedConfig));
        LibraryPaths.CacheHome.Should().Be(Path.GetFullPath(expectedCache));
    }

    [Fact]
    public void RunnerKindsFollowTheHostPlatform()
    {
        LibraryRunnerKinds.IsSupportedOn(
            LibraryRunnerKinds.Proton, OSPlatform.Linux).Should().BeTrue();
        LibraryRunnerKinds.IsSupportedOn(
            LibraryRunnerKinds.Proton, OSPlatform.OSX).Should().BeFalse();
        LibraryRunnerKinds.IsSupportedOn(
            LibraryRunnerKinds.Proton, OSPlatform.Windows).Should().BeFalse();
        LibraryRunnerKinds.IsSupportedOn(
            LibraryRunnerKinds.Wine, OSPlatform.Linux).Should().BeTrue();
        LibraryRunnerKinds.IsSupportedOn(
            LibraryRunnerKinds.Wine, OSPlatform.OSX).Should().BeTrue();
        LibraryRunnerKinds.IsSupportedOn(
            LibraryRunnerKinds.Wine, OSPlatform.Windows).Should().BeFalse();
        LibraryRunnerKinds.IsSupportedOn(
            LibraryRunnerKinds.Native, OSPlatform.Windows).Should().BeTrue();
    }

    [Fact]
    public void ImportSourcesFollowTheHostPlatform()
    {
        var linuxOnly = new[]
        {
            LutrisImport.Source, HeroicImport.Source,
            BottlesImport.Source, RetroArchImport.Source,
        };
        foreach (var source in linuxOnly)
        {
            LibraryImportSources.IsSupportedOnCurrentHost(source).Should()
                .Be(OperatingSystem.IsLinux(), source);
        }

        LibraryImportSources.IsSupportedOnCurrentHost(SteamAppImport.Source).Should().BeTrue();
        LibraryImportSources.IsSupportedOnCurrentHost(GogImport.Source).Should().BeTrue();
        LibraryImportSources.IsSupportedOnCurrentHost(EpicImport.Source).Should().BeTrue();
        LibraryImportSources.IsSupportedOnCurrentHost("rook").Should().BeTrue();
    }

    [Fact]
    public void RookRootsStayBelowTheirNativeBase()
    {
        LibraryPaths.RookData("library", "artwork").Should().Be(
            Path.Combine(LibraryPaths.DataHome, "rook", "library", "artwork"));
        LibraryPaths.RookCache("installers").Should().Be(
            Path.Combine(LibraryPaths.CacheHome, "rook", "installers"));
    }
}
