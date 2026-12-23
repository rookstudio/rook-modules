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

    [Fact]
    public async Task Direct_writer_rolls_back_earlier_targets_when_a_later_write_fails()
    {
        using var temp = new TempDirectory();
        var layout = new LoaderLayout(temp.Combine("launcher"), null);
        var writer = new DirectProfileWriter(layout);
        Directory.CreateDirectory(layout.ProfileRoot("default"));
        var retained = Path.Combine(
            layout.ProfileRoot("default"), "BepInEx/plugins/a.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(retained)!);
        File.WriteAllText(retained, "old-bytes");
        Directory.CreateDirectory(layout.LauncherRoot);
        File.WriteAllText(layout.ActiveProfileFile, "old-profile" + Environment.NewLine);
        var blocked = Path.Combine(layout.ProfileRoot("default"), "blocked");
        Directory.CreateDirectory(blocked);

        await Assert.ThrowsAnyAsync<Exception>(() => writer.ApplyAsync(
            new ProfileChange(
                "default",
                [
                    new ProfileFileWrite(
                        "profiles/default/BepInEx/plugins/a.dll",
                        Encoding.UTF8.GetBytes("new-bytes")),
                    new ProfileFileWrite(
                        "profiles/default/BepInEx/plugins/created.dll",
                        Encoding.UTF8.GetBytes("created")),
                    new ProfileFileWrite(
                        ProfileChange.ActiveProfileTarget,
                        Encoding.UTF8.GetBytes("default" + Environment.NewLine)),
                    new ProfileFileWrite("profiles/default/blocked", [1]),
                ],
                []),
            default));

        Assert.Equal("old-bytes", File.ReadAllText(retained));
        Assert.False(File.Exists(Path.Combine(
            layout.ProfileRoot("default"), "BepInEx/plugins/created.dll")));
        Assert.Equal("old-profile", File.ReadAllText(layout.ActiveProfileFile).Trim());
        Assert.True(Directory.Exists(blocked));
    }

    [Fact]
    public void Activation_conflict_changes_no_links_and_keeps_the_previous_marker()
    {
        using var temp = new TempDirectory();
        var launcher = temp.Combine("launcher");
        var game = temp.Combine("game");
        Directory.CreateDirectory(launcher);
        Directory.CreateDirectory(Path.Combine(game, "BepInEx", "patchers"));
        File.WriteAllText(
            Path.Combine(game, "BepInEx", "patchers", "unmanaged.dll"),
            "unmanaged");
        var layout = new LoaderLayout(launcher, game);
        var profiles = Build(layout, out var linker);
        profiles.Create("default");

        Assert.Throws<InvalidOperationException>(() =>
            profiles.Activate("default", adopt: false));

        Assert.Null(profiles.ActiveName);
        Assert.Empty(linker.Links);
    }

    [Fact]
    public void Activation_link_failure_rolls_back_links_and_keeps_the_previous_marker()
    {
        using var temp = new TempDirectory();
        var launcher = temp.Combine("launcher");
        var game = temp.Combine("game");
        Directory.CreateDirectory(launcher);
        Directory.CreateDirectory(game);
        var layout = new LoaderLayout(launcher, game);
        var linker = new ThrowingProfileLinker();
        var profiles = BuildWith(layout, linker);
        profiles.Create("first");
        profiles.Create("second");
        profiles.Activate("first", adopt: false);
        Assert.Equal("first", profiles.ActiveName);
        linker.FailLink = Path.Combine(game, "BepInEx", "patchers");

        Assert.Throws<InvalidOperationException>(() =>
            profiles.Activate("second", adopt: false));

        Assert.Equal("first", profiles.ActiveName);
        Assert.Equal(4, linker.Links.Count);
        Assert.All(linker.Links.Values, target =>
            Assert.StartsWith(layout.ProfileRoot("first"), target));
    }

    [Fact]
    public void Activation_adopt_failure_rolls_back_files_directories_and_links()
    {
        using var temp = new TempDirectory();
        var launcher = temp.Combine("launcher");
        var game = temp.Combine("game");
        Directory.CreateDirectory(launcher);
        var plugins = Path.Combine(game, "BepInEx", "plugins");
        Directory.CreateDirectory(plugins);
        var gameFile = Path.Combine(plugins, "game-mod.dll");
        File.WriteAllText(gameFile, "mod bytes");
        var layout = new LoaderLayout(launcher, game);
        var linker = new ThrowingProfileLinker();
        var profiles = BuildWith(layout, linker);
        profiles.Create("default");
        linker.FailLink = Path.Combine(game, "BepInEx", "config");

        Assert.Throws<InvalidOperationException>(() =>
            profiles.Activate("default", adopt: true));

        Assert.Equal("mod bytes", File.ReadAllText(gameFile));
        Assert.False(Directory.Exists(Path.Combine(
            layout.ProfileRoot("default"), "BepInEx", "plugins", "game-mod.dll")));
        Assert.False(File.Exists(Path.Combine(
            layout.ProfileRoot("default"), "BepInEx", "plugins", "game-mod.dll")));
        Assert.Empty(linker.Links);
        Assert.Null(profiles.ActiveName);
    }

    [Fact]
    public void Import_overwrite_swaps_in_the_new_profile_and_removes_the_old_files()
    {
        using var temp = new TempDirectory();
        var layout = new LoaderLayout(temp.Combine("launcher"), null);
        var profiles = Build(layout, out _);
        profiles.Create("imported");
        var old = Path.Combine(layout.ProfileRoot("imported"), "old.txt");
        File.WriteAllText(old, "old");
        var source = temp.Combine("incoming", "profile.json");
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        var document = new ProfileDocument([])
        {
            Name = "imported",
            LoadOrder = [],
        };
        File.WriteAllBytes(
            source,
            System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
                document, AtomicFile.JsonOptions));

        var imported = profiles.Import(source, "imported", overwrite: true);

        Assert.Equal("imported", imported.Name);
        Assert.False(File.Exists(old));
        Assert.True(File.Exists(layout.ProfileFile("imported")));
        Assert.Empty(Directory.GetDirectories(
            layout.LauncherRoot, ".profile-staging-*"));
    }

    private static ContentProfiles Build(
        LoaderLayout layout,
        out FakeProfileLinker linker)
    {
        linker = new FakeProfileLinker();
        return BuildWith(layout, linker);
    }

    private static ContentProfiles BuildWith(
        LoaderLayout layout,
        IProfileLinker linker)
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
            new DirectProfileWriter(layout),
            linker);
    }

    private sealed class ThrowingProfileLinker : IProfileLinker
    {
        private readonly Dictionary<string, string> _links = new(StringComparer.Ordinal);

        internal IReadOnlyDictionary<string, string> Links => _links;

        internal string? FailLink { get; set; }

        private bool _failed;

        public bool IsLink(string path) => _links.ContainsKey(path);

        public string? LinkTarget(string path) =>
            _links.TryGetValue(path, out var target) ? target : null;

        public void CreateLink(string root, string linkPath, string targetPath)
        {
            if (!_failed && string.Equals(linkPath, FailLink, StringComparison.Ordinal))
            {
                _failed = true;
                throw new InvalidOperationException("Injected link failure.");
            }
            _links[linkPath] = targetPath;
        }

        public void RemoveLink(string root, string linkPath) => _links.Remove(linkPath);
    }
}
