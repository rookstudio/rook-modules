using System.Text;
using Re.GameKit;

namespace Re.GameFamilies.BepInEx.Tests;

public sealed class BepInExProfileTests
{
    [Fact]
    public void Read_accepts_lowercase_profile_json()
    {
        using var temp = new TempDirectory();
        var launcher = temp.Combine("launcher");
        var layout = new BepInExLayout(launcher, temp.Combine("game"));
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
                      "sha256": "abc123"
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
        var layout = new BepInExLayout(launcher, game);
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
        profiles.Save(new BepInExProfileDocument(
        [
            new BepInExInstalledPackage(
                "acme",
                "widget",
                "1.0.0",
                [],
                true,
                [new BepInExManagedFile(relative, AtomicFile.Sha256(content))]),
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
        var layout = new BepInExLayout(temp.Combine("launcher"), temp.Combine("game"));
        var profiles = Build(layout, out _);

        var name = profiles.EnsureDefaultActive();

        Assert.Equal(BepInExProfileNames.DefaultName, name);
        Assert.True(File.Exists(layout.ProfileFile(name)));
    }

    [Fact]
    public void Remove_keeps_a_changed_file()
    {
        using var temp = new TempDirectory();
        var launcher = temp.Combine("launcher");
        var layout = new BepInExLayout(launcher, temp.Combine("game"));
        var profiles = Build(layout, out _);
        profiles.Create("default");
        const string relative = "BepInEx/plugins/acme-widget/widget.dll";
        var file = Path.Combine(layout.ProfileRoot("default"), relative);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "changed");
        profiles.Save(new BepInExProfileDocument(
        [
            new BepInExInstalledPackage(
                "acme",
                "widget",
                "1.0.0",
                [],
                true,
                [new BepInExManagedFile(relative, new string('0', 64))]),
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
    public async Task Direct_writer_refuses_a_path_outside_the_profile()
    {
        using var temp = new TempDirectory();
        var layout = new BepInExLayout(temp.Combine("launcher"), null);
        var writer = new DirectBepInExProfileWriter(layout);

        await Assert.ThrowsAsync<InvalidOperationException>(() => writer.ApplyAsync(
            new BepInExProfileChange(
                "default",
                [new BepInExFileWrite("Game.exe", Encoding.UTF8.GetBytes("escape"))],
                []),
            default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => writer.ApplyAsync(
            new BepInExProfileChange(
                "default",
                [new BepInExFileWrite("profiles/other/file.txt", [1])],
                []),
            default));
        await Assert.ThrowsAsync<PathSafetyException>(() => writer.ApplyAsync(
            new BepInExProfileChange(
                "default",
                [new BepInExFileWrite("profiles/default/../../escape.txt", [1])],
                []),
            default));
    }

    [Fact]
    public async Task Direct_writer_writes_the_active_marker_and_profile_files()
    {
        using var temp = new TempDirectory();
        var layout = new BepInExLayout(temp.Combine("launcher"), null);
        var writer = new DirectBepInExProfileWriter(layout);

        await writer.ApplyAsync(
            new BepInExProfileChange(
                "default",
                [
                    new BepInExFileWrite(
                        "profiles/default/BepInEx/plugins/thing.dll",
                        Encoding.UTF8.GetBytes("bytes")),
                    new BepInExFileWrite(
                        BepInExProfileChange.ActiveProfileTarget,
                        Encoding.UTF8.GetBytes("default" + Environment.NewLine)),
                ],
                []),
            default);

        Assert.True(File.Exists(
            Path.Combine(layout.ProfileRoot("default"), "BepInEx/plugins/thing.dll")));
        Assert.Equal("default", File.ReadAllText(layout.ActiveProfileFile).Trim());

        await writer.ApplyAsync(
            new BepInExProfileChange(
                "default",
                [],
                ["profiles/default/BepInEx/plugins/thing.dll"]),
            default);

        Assert.False(File.Exists(
            Path.Combine(layout.ProfileRoot("default"), "BepInEx/plugins/thing.dll")));
    }

    private static BepInExContentProfiles Build(
        BepInExLayout layout,
        out FakeProfileLinker linker)
    {
        var options = new BepInExLoaderOptions(
            "Sample",
            "LoaderPack",
            ["proxy.dll"],
            ["proxy.dll", "BepInEx/core/BepInEx.Preloader.dll"]);
        var loader = new BepInExLoader(layout, options);
        linker = new FakeProfileLinker();
        return new BepInExContentProfiles(
            layout,
            loader,
            new DirectBepInExProfileWriter(layout),
            linker);
    }
}
