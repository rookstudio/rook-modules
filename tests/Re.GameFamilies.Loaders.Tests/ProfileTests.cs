using System.Text;
using Re.GameKit;

namespace Re.GameFamilies.Loaders.Tests;

public sealed class ProfileTests
{
    [Fact]
    public void Read_accepts_lowercase_profile_json()
    {
        using var temp = new TempDirectory();
        var launcher = temp.Combine("launcher");
        var layout = new LoaderLayout(launcher, temp.Combine("game"));
        Directory.CreateDirectory(layout.ProfileRoot("default"));
        const string json = """
            {
              "schemaVersion": 1,
              "name": "default",
              "packages": [
                {
                  "namespace": "acme",
                  "name": "widget",
                  "version": "1.2.3",
                  "dependencies": ["acme-core-2.0.0"],
                  "enabled": true,
                  "files": [
                    {
                      "path": "BepInEx/plugins/acme-widget/widget.dll",
                      "sha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
                    }
                  ]
                }
              ]
            }
            """;
        File.WriteAllText(layout.ProfileFile("default"), json);
        var profiles = Build(layout, out _);

        var document = profiles.Read("default");

        Assert.Equal("default", document.Name);
        var package = Assert.Single(document.Packages);
        Assert.Equal("acme/widget", package.Key);
        Assert.Equal("acme-widget-1.2.3", package.FullVersion);
        Assert.Equal("acme-core-2.0.0", Assert.Single(package.Dependencies));
        Assert.Equal("BepInEx/plugins/acme-widget/widget.dll", Assert.Single(package.Files).Path);
        Assert.True(package.Enabled);
    }

    [Fact]
    public void Create_activate_and_remove_round_trip()
    {
        using var temp = new TempDirectory();
        var launcher = temp.Combine("launcher");
        var game = temp.Combine("game");
        Directory.CreateDirectory(launcher);
        Directory.CreateDirectory(game);
        var layout = new LoaderLayout(launcher, game);
        var profiles = Build(layout, out var linker);

        var created = profiles.Create("default");

        Assert.Equal("default", created.Name);
        Assert.False(created.Active);
        Assert.True(File.Exists(layout.ProfileFile("default")));

        const string relative = "BepInEx/plugins/acme-widget/widget.dll";
        var file = Path.Combine(layout.ProfileRoot("default"), relative);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var content = Encoding.UTF8.GetBytes("plugin bytes");
        File.WriteAllBytes(file, content);
        profiles.Save(new ProfileDocument(
        [
            new InstalledPackage(
                "acme",
                "widget",
                "1.0.0",
                [],
                true,
                [new ManagedFile(relative, AtomicFile.Sha256(content))]),
        ])
        {
            Name = "default",
        });

        var activated = profiles.Activate("default", adopt: false);

        Assert.True(activated.Profile.Active);
        Assert.Equal("default", profiles.ActiveName);
        Assert.Equal(4, linker.Links.Count);
        Assert.All(linker.Links.Values, target =>
            Assert.StartsWith(layout.ProfileRoot("default"), target));
        Assert.Single(profiles.List());

        var removed = profiles.Remove(["acme/widget"], force: true);

        Assert.Contains("acme/widget", removed.Removed);
        Assert.False(File.Exists(file));
        Assert.Empty(profiles.Read("default").Packages);
    }

    [Fact]
    public void EnsureDefaultActive_creates_the_default_profile()
    {
        using var temp = new TempDirectory();
        var layout = new LoaderLayout(temp.Combine("launcher"), temp.Combine("game"));
        var profiles = Build(layout, out _);

        var name = profiles.EnsureDefaultActive();

        Assert.Equal(ProfileNames.DefaultName, name);
        Assert.True(File.Exists(layout.ProfileFile(name)));
    }

    [Fact]
    public void Remove_keeps_a_changed_file()
    {
        using var temp = new TempDirectory();
        var launcher = temp.Combine("launcher");
        var layout = new LoaderLayout(launcher, temp.Combine("game"));
        var profiles = Build(layout, out _);
        profiles.Create("default");
        const string relative = "BepInEx/plugins/acme-widget/widget.dll";
        var file = Path.Combine(layout.ProfileRoot("default"), relative);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "changed");
        profiles.Save(new ProfileDocument(
        [
            new InstalledPackage(
                "acme",
                "widget",
                "1.0.0",
                [],
                true,
                [new ManagedFile(relative, new string('0', 64))]),
        ])
        {
            Name = "default",
        });

        var removed = profiles.Remove(["acme/widget"], force: true);

        Assert.True(File.Exists(file));
        Assert.Contains(relative, removed.Kept);
        Assert.Empty(profiles.Read("default").Packages);
    }

    [Fact]
    public void Read_rejects_a_profile_path_that_escapes_the_profile()
    {
        using var temp = new TempDirectory();
        var layout = new LoaderLayout(temp.Combine("launcher"), temp.Combine("game"));
        Directory.CreateDirectory(layout.ProfileRoot("default"));
        File.WriteAllText(layout.ProfileFile("default"), """
            {
              "schemaVersion": 1,
              "name": "default",
              "packages": [
                {
                  "namespace": "acme",
                  "name": "widget",
                  "version": "1.2.3",
                  "enabled": true,
                  "files": [
                    {
                      "path": "../../Game.exe",
                      "sha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
                    }
                  ]
                }
              ]
            }
            """);
        var profiles = Build(layout, out _);

        Assert.Throws<InvalidDataException>(() => profiles.Read("default"));
    }

    [Fact]
    public async Task Direct_writer_refuses_a_path_outside_the_profile()
    {
        using var temp = new TempDirectory();
        var layout = new LoaderLayout(temp.Combine("launcher"), null);
        var writer = new DirectProfileWriter(layout);

        await Assert.ThrowsAsync<InvalidOperationException>(() => writer.ApplyAsync(
            new ProfileChange(
                "default",
                [new ProfileFileWrite("Game.exe", Encoding.UTF8.GetBytes("escape"))],
                []),
            default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => writer.ApplyAsync(
            new ProfileChange(
                "default",
                [new ProfileFileWrite("profiles/other/file.txt", [1])],
                []),
            default));
        await Assert.ThrowsAsync<PathSafetyException>(() => writer.ApplyAsync(
            new ProfileChange(
                "default",
                [new ProfileFileWrite("profiles/default/../../escape.txt", [1])],
                []),
            default));
    }

    [Fact]
    public async Task Direct_writer_writes_the_active_marker_and_profile_files()
    {
        using var temp = new TempDirectory();
        var layout = new LoaderLayout(temp.Combine("launcher"), null);
        var writer = new DirectProfileWriter(layout);

        await writer.ApplyAsync(
            new ProfileChange(
                "default",
                [
                    new ProfileFileWrite(
                        "profiles/default/BepInEx/plugins/thing.dll",
                        Encoding.UTF8.GetBytes("bytes")),
                    new ProfileFileWrite(
                        ProfileChange.ActiveProfileTarget,
                        Encoding.UTF8.GetBytes("default" + Environment.NewLine)),
                ],
                []),
            default);

        Assert.True(File.Exists(
            Path.Combine(layout.ProfileRoot("default"), "BepInEx/plugins/thing.dll")));
        Assert.Equal("default", File.ReadAllText(layout.ActiveProfileFile).Trim());

        var installed = Path.Combine(
            layout.ProfileRoot("default"), "BepInEx/plugins/thing.dll");
        var unchanged = AtomicFile.Sha256File(installed);
        await writer.ApplyAsync(
            new ProfileChange(
                "default",
                [],
                [new ManagedFile(
                    "profiles/default/BepInEx/plugins/thing.dll", unchanged)]),
            default);

        Assert.False(File.Exists(installed));
    }

    [Fact]
    public async Task Direct_writer_keeps_a_file_changed_after_planning()
    {
        using var temp = new TempDirectory();
        var layout = new LoaderLayout(temp.Combine("launcher"), null);
        var writer = new DirectProfileWriter(layout);
        const string relative = "profiles/default/BepInEx/plugins/thing.dll";
        await writer.ApplyAsync(
            new ProfileChange(
                "default",
                [new ProfileFileWrite(relative, Encoding.UTF8.GetBytes("planned"))],
                []),
            default);
        var path = Path.Combine(layout.ProfileRoot("default"), "BepInEx/plugins/thing.dll");
        var planned = AtomicFile.Sha256File(path);
        await File.WriteAllTextAsync(path, "changed");

        await writer.ApplyAsync(
            new ProfileChange(
                "default",
                [],
                [new ManagedFile(relative, planned)]),
            default);

        Assert.True(File.Exists(path));
        Assert.Equal("changed", await File.ReadAllTextAsync(path));
    }

    private static ContentProfiles Build(
        LoaderLayout layout,
        out FakeProfileLinker linker)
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
        linker = new FakeProfileLinker();
        return new ContentProfiles(
            layout,
            loader,
            new DirectProfileWriter(layout),
            linker);
    }
}
