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
    public void Save_materializes_the_priority_winner_and_shadows_the_loser()
    {
        using var temp = new TempDirectory();
        var layout = new LoaderLayout(temp.Combine("launcher"), temp.Combine("game"));
        var profiles = Build(layout, out _);
        profiles.Create("default");
        const string relative = "BepInEx/plugins/shared.dll";
        var winnerBytes = Encoding.UTF8.GetBytes("winner");
        var loserBytes = Encoding.UTF8.GetBytes("loser");
        var alpha = new InstalledPackage(
            "acme", "alpha", "1.0.0", [], true,
            [new ManagedFile(relative, AtomicFile.Sha256(winnerBytes))
            {
                ShadowPath = ProfileFileOwners.ShadowPath(
                    new InstalledPackage("acme", "alpha", "1.0.0", [], true, []),
                    relative),
            }])
        {
            Priority = 10,
        };
        var beta = new InstalledPackage(
            "acme", "beta", "1.0.0", [], true,
            [new ManagedFile(relative, AtomicFile.Sha256(loserBytes))]);
        WriteProfileFile(layout, "default", alpha.Files[0].ShadowPath, "winner");
        File.WriteAllText(
            Path.Combine(layout.ProfileRoot("default"), relative), "original");

        profiles.Save(new ProfileDocument([alpha, beta]) { Name = "default" });

        var saved = profiles.Read("default");
        var savedAlpha = saved.Packages.Single(package => package.Key == "acme/alpha");
        var savedBeta = saved.Packages.Single(package => package.Key == "acme/beta");
        Assert.Equal(string.Empty, savedAlpha.Files.Single().ShadowPath);
        Assert.Equal(
            ProfileFileOwners.ShadowPath(savedBeta, relative),
            savedBeta.Files.Single().ShadowPath);
        Assert.Equal(
            "winner",
            File.ReadAllText(Path.Combine(layout.ProfileRoot("default"), relative)));
    }

    [Fact]
    public void Save_uses_the_effective_load_order_as_the_tiebreaker()
    {
        using var temp = new TempDirectory();
        var layout = new LoaderLayout(temp.Combine("launcher"), temp.Combine("game"));
        var profiles = Build(layout, out _);
        profiles.Create("default");
        const string relative = "BepInEx/plugins/shared.dll";
        var alphaBytes = Encoding.UTF8.GetBytes("alpha");
        var betaBytes = Encoding.UTF8.GetBytes("beta");
        var alpha = new InstalledPackage(
            "acme", "alpha", "1.0.0", [], true,
            [new ManagedFile(relative, AtomicFile.Sha256(alphaBytes))
            {
                ShadowPath = ProfileFileOwners.ShadowPath(
                    new InstalledPackage("acme", "alpha", "1.0.0", [], true, []),
                    relative),
            }]);
        var beta = new InstalledPackage(
            "acme", "beta", "1.0.0", [], true,
            [new ManagedFile(relative, AtomicFile.Sha256(betaBytes))]);
        WriteProfileFile(layout, "default", alpha.Files[0].ShadowPath, "alpha");
        File.WriteAllText(
            Path.Combine(layout.ProfileRoot("default"), relative), "original");

        profiles.Save(new ProfileDocument([alpha, beta])
        {
            Name = "default",
            LoadOrder = ["acme/beta", "acme/alpha"],
        });

        var saved = profiles.Read("default");
        Assert.Equal(
            string.Empty,
            saved.Packages.Single(package => package.Key == "acme/alpha")
                .Files.Single().ShadowPath);
        Assert.False(string.IsNullOrEmpty(saved.Packages
            .Single(package => package.Key == "acme/beta").Files.Single().ShadowPath));
        Assert.Equal(
            "alpha",
            File.ReadAllText(Path.Combine(layout.ProfileRoot("default"), relative)));
    }

    [Fact]
    public void Remove_keeps_a_user_edited_winner_target_and_restores_the_loser()
    {
        using var temp = new TempDirectory();
        var layout = new LoaderLayout(temp.Combine("launcher"), temp.Combine("game"));
        var profiles = Build(layout, out _);
        profiles.Create("default");
        const string relative = "BepInEx/plugins/shared.dll";
        var betaShadow = ProfileFileOwners.ShadowPath(
            new InstalledPackage("acme", "beta", "1.0.0", [], true, []),
            relative);
        var alpha = new InstalledPackage(
            "acme", "alpha", "1.0.0", [], true,
            [new ManagedFile(relative, AtomicFile.Sha256(Encoding.UTF8.GetBytes("alpha")))])
        {
            Priority = 10,
        };
        var beta = new InstalledPackage(
            "acme", "beta", "1.0.0", [], true,
            [new ManagedFile(relative, AtomicFile.Sha256(Encoding.UTF8.GetBytes("beta")))
            {
                ShadowPath = betaShadow,
            }]);
        WriteProfileFile(layout, "default", betaShadow, "beta");
        var target = Path.Combine(layout.ProfileRoot("default"), relative);
        File.WriteAllText(target, "user-edit");
        profiles.Save(new ProfileDocument([alpha, beta]) { Name = "default" });

        var removed = profiles.Remove(["acme/alpha"], force: true);

        Assert.Contains(relative, removed.Kept);
        Assert.Equal("user-edit", File.ReadAllText(target));
        var remaining = Assert.Single(profiles.Read("default").Packages);
        Assert.Equal("acme/beta", remaining.Key);
        Assert.False(string.IsNullOrEmpty(remaining.Files.Single().ShadowPath));
    }

    [Fact]
    public void Save_rejects_duplicate_paths_without_a_shadow_record()
    {
        using var temp = new TempDirectory();
        var layout = new LoaderLayout(temp.Combine("launcher"), temp.Combine("game"));
        var profiles = Build(layout, out _);
        profiles.Create("default");
        const string relative = "BepInEx/plugins/shared.dll";
        var digest = new string('a', 64);

        var document = new ProfileDocument(
        [
            new InstalledPackage(
                "acme", "alpha", "1.0.0", [], true,
                [new ManagedFile(relative, digest)]),
            new InstalledPackage(
                "acme", "beta", "1.0.0", [], true,
                [new ManagedFile(relative, digest)]),
        ])
        {
            Name = "default",
        };

        Assert.Throws<InvalidDataException>(() => profiles.Save(document));
    }

    private static void WriteProfileFile(
        LoaderLayout layout,
        string profile,
        string relative,
        string text)
    {
        var path = Path.Combine(layout.ProfileRoot(profile), relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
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
