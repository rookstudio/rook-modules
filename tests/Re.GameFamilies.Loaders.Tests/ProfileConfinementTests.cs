using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Re.GameKit;

namespace Re.GameFamilies.Loaders.Tests;

/// <summary>Profile activation, adoption, import and rollback walk the game, launcher and staging
/// trees through the confined primitives, so a symlinked parent cannot redirect a directory,
/// link, move or delete outside the trusted root.</summary>
public sealed class ProfileConfinementTests
{
    [Fact]
    public void Linker_creates_and_removes_a_directory_link_inside_the_root()
    {
        using var temp = new TempDirectory();
        var root = temp.Combine("root");
        var target = temp.Combine("target");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(target);
        var link = Path.Combine(root, "game", "plugins");
        var linker = new ProfileLinker();

        linker.CreateLink(root, link, target);

        Assert.True(linker.IsLink(link));
        Assert.Equal(Path.GetFullPath(target), linker.LinkTarget(link));
        Assert.True(Directory.Exists(target));

        linker.RemoveLink(root, link);

        Assert.False(linker.IsLink(link));
        Assert.True(Directory.Exists(target));
    }

    [Fact]
    public void Activation_refuses_a_symlinked_game_parent_without_writing_outside()
    {
        using var temp = new TempDirectory();
        var launcher = temp.Combine("launcher");
        var game = temp.Combine("game");
        var outside = temp.Combine("outside");
        Directory.CreateDirectory(launcher);
        Directory.CreateDirectory(game);
        Directory.CreateDirectory(outside);
        if (!TryCreateDirectoryLink(Path.Combine(game, "BepInEx"), outside))
            return;
        var layout = new LoaderLayout(launcher, game);
        var profiles = Build(layout);
        profiles.Create("default");

        Assert.ThrowsAny<IOException>(() => profiles.Activate("default", adopt: false));

        Assert.Empty(Directory.EnumerateFileSystemEntries(outside));
        Assert.Null(profiles.ActiveName);
    }

    [Fact]
    public void Adopt_refuses_a_symlinked_game_parent_and_leaves_outside_files_intact()
    {
        using var temp = new TempDirectory();
        var launcher = temp.Combine("launcher");
        var game = temp.Combine("game");
        var outside = temp.Combine("outside");
        Directory.CreateDirectory(launcher);
        Directory.CreateDirectory(game);
        var outsidePlugins = Path.Combine(outside, "plugins");
        Directory.CreateDirectory(outsidePlugins);
        var outsideFile = Path.Combine(outsidePlugins, "outside.dll");
        File.WriteAllText(outsideFile, "outside bytes");
        if (!TryCreateDirectoryLink(Path.Combine(game, "BepInEx"), outside))
            return;
        var layout = new LoaderLayout(launcher, game);
        var profiles = Build(layout);
        profiles.Create("default");

        Assert.ThrowsAny<IOException>(() => profiles.Activate("default", adopt: true));

        Assert.Equal("outside bytes", File.ReadAllText(outsideFile));
        Assert.Single(Directory.EnumerateFileSystemEntries(outsidePlugins));
        Assert.False(File.Exists(Path.Combine(
            layout.ProfileRoot("default"), "BepInEx", "plugins", "outside.dll")));
    }

    [Fact]
    public void Activation_adopts_real_game_files_and_creates_real_links()
    {
        using var temp = new TempDirectory();
        var launcher = temp.Combine("launcher");
        var game = temp.Combine("game");
        Directory.CreateDirectory(launcher);
        var plugins = Path.Combine(game, "BepInEx", "plugins");
        Directory.CreateDirectory(plugins);
        File.WriteAllText(Path.Combine(plugins, "game-mod.dll"), "mod bytes");
        var layout = new LoaderLayout(launcher, game);
        var profiles = Build(layout);
        profiles.Create("default");

        var result = profiles.Activate("default", adopt: true);

        Assert.Contains("plugins/game-mod.dll", result.Adopted);
        var profilePlugins = Path.Combine(
            layout.ProfileRoot("default"), "BepInEx", "plugins");
        Assert.Equal(
            "mod bytes",
            File.ReadAllText(Path.Combine(profilePlugins, "game-mod.dll")));
        Assert.True(Directory.Exists(plugins));
        var linkTarget = new DirectoryInfo(plugins).LinkTarget;
        Assert.NotNull(linkTarget);
        Assert.Equal(Path.GetFullPath(profilePlugins), Path.GetFullPath(linkTarget!));
        Assert.Equal("default", profiles.ActiveName);
    }

    [Fact]
    public async Task Import_refuses_a_symlinked_profiles_parent_without_writing_outside()
    {
        using var temp = new TempDirectory();
        var launcher = temp.Combine("launcher");
        var outside = temp.Combine("outside");
        Directory.CreateDirectory(launcher);
        Directory.CreateDirectory(outside);
        if (!TryCreateDirectoryLink(Path.Combine(launcher, "profiles"), outside))
            return;
        var layout = new LoaderLayout(launcher, null);
        var profiles = Build(layout);
        var document = new ProfileDocument([]) { Name = "imported", LoadOrder = [] };

        await Assert.ThrowsAnyAsync<IOException>(() => profiles.ImportFilesAsync(
            "imported",
            document,
            [],
            overwrite: true,
            includeSeed: false,
            CancellationToken.None));

        Assert.Empty(Directory.EnumerateFileSystemEntries(outside));
    }

    [Fact]
    public async Task Direct_writer_restores_an_existing_link_through_confined_creation()
    {
        using var temp = new TempDirectory();
        var launcher = temp.Combine("launcher");
        var layout = new LoaderLayout(launcher, null);
        var writer = new DirectProfileWriter(layout);
        var profile = layout.ProfileRoot("default");
        var parent = Path.Combine(profile, "BepInEx", "plugins");
        Directory.CreateDirectory(parent);
        var referent = temp.Combine("referent.bin");
        File.WriteAllText(referent, "referent bytes");
        var link = Path.Combine(parent, "thing.dll");
        try
        {
            File.CreateSymbolicLink(link, referent);
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException
            or PlatformNotSupportedException)
        {
            return;
        }
        Directory.CreateDirectory(Path.Combine(profile, "blocked"));

        await Assert.ThrowsAnyAsync<IOException>(() => writer.ApplyAsync(
            new ProfileChange(
                "default",
                [
                    new ProfileFileWrite(
                        "profiles/default/BepInEx/plugins/thing.dll",
                        Encoding.UTF8.GetBytes("new bytes")),
                    new ProfileFileWrite("profiles/default/blocked", [1]),
                ],
                []),
            default));

        Assert.NotNull(new FileInfo(link).LinkTarget);
        Assert.Equal("referent bytes", File.ReadAllText(link));
        Assert.Equal("referent bytes", File.ReadAllText(referent));
    }

    [Fact]
    public void Concurrent_game_parent_swap_cannot_redirect_activation_or_adopt()
    {
        if (OperatingSystem.IsBrowser() || OperatingSystem.IsFreeBSD())
            return;

        var iterations = OperatingSystem.IsWindows() ? 4 : 10;
        var linksCreated = 0;
        for (var iteration = 0; iteration < iterations; iteration++)
        {
            using var temp = new TempDirectory();
            var launcher = temp.Combine("launcher");
            var game = temp.Combine("game");
            var outside = temp.Combine("outside");
            Directory.CreateDirectory(launcher);
            Directory.CreateDirectory(game);
            Directory.CreateDirectory(outside);
            var real = Path.Combine(game, "BepInEx");
            var plugins = Path.Combine(real, "plugins");
            Directory.CreateDirectory(plugins);
            File.WriteAllText(Path.Combine(plugins, "game-mod.dll"), "mod bytes");
            var sentinel = Path.Combine(outside, "sentinel.txt");
            File.WriteAllText(sentinel, "outside");
            var parked = Path.Combine(temp.Path, "parked");
            var layout = new LoaderLayout(launcher, game);
            var profiles = Build(layout);
            profiles.Create("default");
            using var stop = new CancellationTokenSource();
            var swapper = Task.Run(() =>
            {
                while (!stop.IsCancellationRequested)
                {
                    try
                    {
                        if (Directory.Exists(real) && !IsLinked(real)
                            && !Directory.Exists(parked))
                        {
                            Directory.Move(real, parked);
                            if (TryCreateDirectoryLink(real, outside))
                                Interlocked.Increment(ref linksCreated);
                        }
                        else if (IsLinked(real))
                        {
                            Directory.Delete(real);
                        }

                        if (Directory.Exists(parked) && !Directory.Exists(real))
                            Directory.Move(parked, real);
                    }
                    catch (Exception exception) when (exception is IOException
                        or UnauthorizedAccessException)
                    {
                    }
                }
            });
            try
            {
                for (var attempt = 0; attempt < 3; attempt++)
                {
                    try
                    {
                        profiles.Activate("default", adopt: true);
                    }
                    catch (Exception exception) when (exception is IOException
                        or UnauthorizedAccessException
                        or PathSafetyException
                        or InvalidOperationException
                        or AggregateException)
                    {
                    }
                }
            }
            finally
            {
                stop.Cancel();
                swapper.Wait();
            }

            Assert.Equal(
                ["sentinel.txt"],
                Directory.EnumerateFileSystemEntries(outside)
                    .Select(path => Path.GetFileName(path))
                    .ToArray());
            Assert.Equal("outside", File.ReadAllText(sentinel));
        }
        if (linksCreated == 0)
            return;
    }

    private static ContentProfiles Build(LoaderLayout layout)
    {
        var options = new LoaderOptions(
            "Sample",
            "LoaderPack",
            ["proxy.dll"],
            ["proxy.dll", "BepInEx/core/BepInEx.Preloader.dll"],
            ["BepInEx"])
        {
            PreloaderRelativePath = "BepInEx/core/BepInEx.Preloader.dll",
            ConfigRelativePath = "BepInEx/config/BepInEx.cfg",
        };
        var loader = new LoaderInstaller(layout, options);
        return new ContentProfiles(
            layout,
            loader,
            new DirectProfileWriter(layout));
    }

    private static bool TryCreateDirectoryLink(string link, string target)
    {
        try
        {
            Directory.CreateSymbolicLink(link, target);
            return true;
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException
            or IOException
            or PlatformNotSupportedException)
        {
            if (!OperatingSystem.IsWindows())
                return false;
        }

        var start = new ProcessStartInfo("cmd.exe")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add("/c");
        start.ArgumentList.Add("mklink");
        start.ArgumentList.Add("/J");
        start.ArgumentList.Add(link);
        start.ArgumentList.Add(target);
        try
        {
            using var process = Process.Start(start);
            if (process is null)
                return false;
            _ = process.StandardOutput.ReadToEnd();
            _ = process.StandardError.ReadToEnd();
            process.WaitForExit();
            return process.ExitCode == 0;
        }
        catch (Exception exception) when (exception is IOException or Win32Exception)
        {
            return false;
        }
    }

    private static bool IsLinked(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                return true;
            return new DirectoryInfo(path).LinkTarget is not null
                || new FileInfo(path).LinkTarget is not null;
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
