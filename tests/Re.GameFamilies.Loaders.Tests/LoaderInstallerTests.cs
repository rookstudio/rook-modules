using System.Text.Json.Nodes;
using Re.GameKit;

namespace Re.GameFamilies.Loaders.Tests;

public sealed class LoaderInstallerTests
{
    private static readonly string[] TopLevel =
        [".doorstop_version", "doorstop.ini", "proxy.dll"];

    private static readonly string[] Allowed =
    [
        ".doorstop_version",
        "doorstop.ini",
        "proxy.dll",
        "BepInEx/config/BepInEx.cfg",
        "BepInEx/core/BepInEx.Preloader.dll",
        "BepInEx/core/helper.dll",
    ];

    [Fact]
    public void Install_writes_only_the_allowlist_and_records_hashes()
    {
        using var fixture = new LoaderFixture();
        var zip = Pack(extra: null, missing: null);

        var result = fixture.Loader.InstallAsync(zip, "1.0.0", force: false, default)
            .GetAwaiter()
            .GetResult();

        Assert.Equal(Allowed.Length, result.Written);
        Assert.Equal(0, result.Removed);
        Assert.False(result.AlreadyInstalled);
        Assert.True(result.State.Installed);
        Assert.Equal(Allowed.Length, result.State.FileCount);
        Assert.Equal("1.0.0", result.State.Version);
        foreach (var relative in Allowed)
            Assert.True(File.Exists(Path.Combine(fixture.Game, relative)), relative);

        var manifest = AtomicFile.ReadJson<LoaderManifest>(fixture.Layout.LoaderFile);
        Assert.NotNull(manifest);
        Assert.Equal(Allowed.Length, manifest.Files.Count);
        Assert.All(manifest.Files, file => Assert.Equal(64, file.Sha256.Length));
    }

    [Fact]
    public void Inspect_accepts_a_config_rewritten_by_the_loader()
    {
        using var fixture = new LoaderFixture();
        var zip = Pack(extra: null, missing: null);
        fixture.Loader.InstallAsync(zip, "1.0.0", force: false, default)
            .GetAwaiter()
            .GetResult();

        File.WriteAllText(
            Path.Combine(fixture.Game, "BepInEx", "config", "BepInEx.cfg"),
            "rewritten by BepInEx");

        var state = fixture.Loader.Inspect();

        Assert.True(state.Installed, state.Detail);
        Assert.Empty(state.TamperedFiles);
    }

    [Fact]
    public void Install_is_idempotent_for_the_same_version()
    {
        using var fixture = new LoaderFixture();
        var zip = Pack(extra: null, missing: null);

        fixture.Loader.InstallAsync(zip, "1.0.0", force: false, default)
            .GetAwaiter()
            .GetResult();
        var second = fixture.Loader.InstallAsync(zip, "1.0.0", force: false, default)
            .GetAwaiter()
            .GetResult();

        Assert.True(second.AlreadyInstalled);
        Assert.Equal(0, second.Written);
    }

    [Fact]
    public void Install_refuses_an_extra_file_outside_the_allowlist()
    {
        using var fixture = new LoaderFixture();
        var zip = Pack(extra: "BepInEx/core/extra.dll", missing: null);

        var error = Assert.Throws<InvalidDataException>(() =>
            fixture.Loader.InstallAsync(zip, "1.0.0", force: false, default)
                .GetAwaiter()
                .GetResult());

        Assert.Contains("not on the allowlist", error.Message);
    }

    [Fact]
    public void Install_refuses_a_missing_allowlisted_file()
    {
        using var fixture = new LoaderFixture();
        var zip = Pack(extra: null, missing: "BepInEx/core/helper.dll");

        var error = Assert.Throws<InvalidDataException>(() =>
            fixture.Loader.InstallAsync(zip, "1.0.0", force: false, default)
                .GetAwaiter()
                .GetResult());

        Assert.Contains("missing", error.Message);
    }

    [Fact]
    public void Install_refuses_a_missing_preloader()
    {
        using var fixture = new LoaderFixture();
        var zip = Pack(extra: null, missing: "BepInEx/core/BepInEx.Preloader.dll", skipExtra: true);

        var error = Assert.Throws<InvalidDataException>(() =>
            fixture.Loader.InstallAsync(zip, "1.0.0", force: false, default)
                .GetAwaiter()
                .GetResult());

        Assert.Contains("missing", error.Message);
    }

    [Fact]
    public void Install_refuses_while_the_game_is_running()
    {
        using var fixture = new LoaderFixture(isGameRunning: true);
        var zip = Pack(extra: null, missing: null);

        Assert.Throws<InvalidOperationException>(() =>
            fixture.Loader.InstallAsync(zip, "1.0.0", force: false, default)
                .GetAwaiter()
                .GetResult());
    }

    [Fact]
    public void Install_refuses_unowned_loader_files_without_force()
    {
        using var fixture = new LoaderFixture();
        Directory.CreateDirectory(Path.Combine(fixture.Game, "BepInEx", "core"));
        File.WriteAllText(Path.Combine(fixture.Game, "BepInEx", "core", "foreign.dll"), "foreign");

        var error = Assert.Throws<InvalidOperationException>(() =>
            fixture.Loader.InstallAsync(Pack(extra: null, missing: null), "1.0.0", false, default)
                .GetAwaiter()
                .GetResult());

        Assert.Contains("did not install", error.Message);
        Assert.True(File.Exists(Path.Combine(fixture.Game, "BepInEx", "core", "foreign.dll")));
    }

    [Fact]
    public void Install_with_force_takes_ownership_of_existing_loader_files()
    {
        using var fixture = new LoaderFixture();
        Directory.CreateDirectory(Path.Combine(fixture.Game, "BepInEx", "core"));
        File.WriteAllText(Path.Combine(fixture.Game, "BepInEx", "core", "foreign.dll"), "foreign");

        var result = fixture.Loader.InstallAsync(
                Pack(extra: null, missing: null), "1.0.0", force: true, default)
            .GetAwaiter()
            .GetResult();

        Assert.Equal(Allowed.Length, result.Written);
        Assert.True(File.Exists(Path.Combine(fixture.Game, "BepInEx", "core", "foreign.dll")));
        Assert.True(result.State.Installed);
        Assert.True(result.State.Integrity.HasFlag(LoaderIntegrity.Extra));
    }

    [Fact]
    public void Inspect_treats_a_malformed_manifest_as_not_installed()
    {
        using var fixture = new LoaderFixture();
        Directory.CreateDirectory(Path.GetDirectoryName(fixture.Layout.LoaderFile)!);
        File.WriteAllText(fixture.Layout.LoaderFile, "{not json");

        var state = fixture.Loader.Inspect();

        Assert.False(state.Installed);
        Assert.Contains("manifest", state.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Remove_keeps_a_tampered_file()
    {
        using var fixture = new LoaderFixture();
        fixture.Loader.InstallAsync(Pack(extra: null, missing: null), "1.0.0", false, default)
            .GetAwaiter()
            .GetResult();
        var tampered = Path.Combine(fixture.Game, "BepInEx/core/helper.dll");
        File.WriteAllText(tampered, "changed after install");

        var removal = fixture.Loader.RemoveAsync(default).GetAwaiter().GetResult();

        Assert.Equal(Allowed.Length - 1, removal.Deleted);
        Assert.Contains("BepInEx/core/helper.dll", removal.Kept);
        Assert.True(File.Exists(tampered));
        Assert.False(File.Exists(fixture.Layout.LoaderFile));
        Assert.False(File.Exists(Path.Combine(fixture.Game, "proxy.dll")));
    }

    [Fact]
    public void Remove_skips_an_unallowed_manifest_path()
    {
        using var fixture = new LoaderFixture();
        fixture.Loader.InstallAsync(Pack(extra: null, missing: null), "1.0.0", false, default)
            .GetAwaiter()
            .GetResult();
        var gameExecutable = Path.Combine(fixture.Game, "Game.exe");
        File.WriteAllText(gameExecutable, "not a loader file");
        var node = JsonNode.Parse(File.ReadAllText(fixture.Layout.LoaderFile))!;
        node["files"]!.AsArray().Add(new JsonObject
        {
            ["path"] = "Game.exe",
            ["sha256"] = AtomicFile.Sha256(File.ReadAllBytes(gameExecutable)),
        });
        File.WriteAllText(fixture.Layout.LoaderFile, node.ToJsonString());

        var removal = fixture.Loader.RemoveAsync(default).GetAwaiter().GetResult();

        Assert.True(File.Exists(gameExecutable));
        Assert.Contains(
            removal.Warnings,
            warning => warning.Contains("outside the allowlist", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("BepInEx/core/BepInEx.Preloader.dll")]
    [InlineData("BepInEx/core/helper.dll")]
    public void Inspect_refuses_a_tampered_loader_file(string relative)
    {
        using var fixture = new LoaderFixture();
        fixture.Loader.InstallAsync(Pack(extra: null, missing: null), "1.0.0", false, default)
            .GetAwaiter()
            .GetResult();
        File.WriteAllText(Path.Combine(fixture.Game, relative), "changed after install");

        var state = fixture.Loader.Inspect();

        Assert.False(state.Installed);
        Assert.True(state.Integrity.HasFlag(LoaderIntegrity.Tampered));
        Assert.Contains(relative, state.TamperedFiles);
    }

    [Fact]
    public void Inspect_reports_a_missing_loader_file()
    {
        using var fixture = new LoaderFixture();
        fixture.Loader.InstallAsync(Pack(extra: null, missing: null), "1.0.0", false, default)
            .GetAwaiter()
            .GetResult();
        File.Delete(Path.Combine(fixture.Game, "BepInEx/core/helper.dll"));

        var state = fixture.Loader.Inspect();

        Assert.False(state.Installed);
        Assert.True(state.Integrity.HasFlag(LoaderIntegrity.Missing));
        Assert.Contains("BepInEx/core/helper.dll", state.MissingFiles);
    }

    [Theory]
    [InlineData("BepInEx/core/foreign.dll")]
    [InlineData("doorstop_libs/libforeign.so")]
    public void Inspect_reports_an_unrecorded_file_under_the_loader_directories(string relative)
    {
        using var fixture = new LoaderFixture();
        fixture.Loader.InstallAsync(Pack(extra: null, missing: null), "1.0.0", false, default)
            .GetAwaiter()
            .GetResult();
        var path = Path.Combine(fixture.Game, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "foreign");

        var state = fixture.Loader.Inspect();

        Assert.True(state.Installed);
        Assert.True(state.Integrity.HasFlag(LoaderIntegrity.Extra));
        Assert.False(state.Integrity.HasFlag(LoaderIntegrity.Verified));
        Assert.Contains(relative, state.ExtraFiles);
    }

    [Fact]
    public void Install_repairs_a_tampered_loader()
    {
        using var fixture = new LoaderFixture();
        var zip = Pack(extra: null, missing: null);
        fixture.Loader.InstallAsync(zip, "1.0.0", false, default).GetAwaiter().GetResult();
        var helper = Path.Combine(fixture.Game, "BepInEx/core/helper.dll");
        File.WriteAllText(helper, "changed after install");
        Assert.False(fixture.Loader.Inspect().Installed);

        var result = fixture.Loader.InstallAsync(zip, "1.0.0", false, default)
            .GetAwaiter()
            .GetResult();

        Assert.True(result.State.Installed);
        Assert.Equal(LoaderIntegrity.Verified, result.State.Integrity);
        Assert.Equal("content of BepInEx/core/helper.dll", File.ReadAllText(helper));
    }

    [Fact]
    public void Install_failure_before_the_commit_keeps_the_previous_loader()
    {
        using var fixture = new LoaderFixture();
        var zip = Pack(extra: null, missing: null);
        fixture.Loader.InstallAsync(zip, "1.0.0", false, default).GetAwaiter().GetResult();
        var blocker = Path.Combine(fixture.Launcher, LoaderInstaller.TransactionFileName);
        Directory.CreateDirectory(blocker);

        var failure = Record.Exception(() =>
        {
            fixture.Loader.InstallAsync(zip, "2.0.0", false, default)
                .GetAwaiter()
                .GetResult();
        });

        Assert.NotNull(failure);
        Assert.True(File.Exists(fixture.Layout.LoaderFile));
        var previous = fixture.Loader.ReadManifest();
        Assert.NotNull(previous);
        Assert.Equal("1.0.0", previous.Version);
        Assert.Equal(
            "content of BepInEx/core/helper.dll",
            File.ReadAllText(Path.Combine(fixture.Game, "BepInEx/core/helper.dll")));

        Directory.Delete(blocker);
        var state = fixture.Loader.Inspect();

        Assert.True(state.Installed);
        Assert.Equal("1.0.0", state.Version);
        Assert.Equal(LoaderIntegrity.Verified, state.Integrity);
    }

    [Fact]
    public void Inspect_discards_a_staged_install_and_keeps_the_previous_loader()
    {
        using var fixture = new LoaderFixture();
        fixture.Loader.InstallAsync(Pack(extra: null, missing: null), "1.0.0", false, default)
            .GetAwaiter()
            .GetResult();
        var previous = fixture.Loader.ReadManifest();
        Assert.NotNull(previous);
        var staging = LoaderInstaller.StagingDirectory(fixture.Game);
        Directory.CreateDirectory(Path.Combine(staging, "BepInEx", "core"));
        File.WriteAllText(Path.Combine(staging, "BepInEx", "core", "helper.dll"), "partial");
        var transactionFile = Path.Combine(
            fixture.Launcher,
            LoaderInstaller.TransactionFileName);
        AtomicFile.WriteJson(
            transactionFile,
            new LoaderTransaction(LoaderTransactionPhase.Staged, previous),
            SafeFiles.JsonOptions);

        var state = fixture.Loader.Inspect();

        Assert.True(state.Installed);
        Assert.Equal(LoaderIntegrity.Verified, state.Integrity);
        Assert.Equal("1.0.0", state.Version);
        Assert.False(Directory.Exists(staging));
        Assert.False(File.Exists(transactionFile));
        Assert.Equal(
            "content of BepInEx/core/helper.dll",
            File.ReadAllText(Path.Combine(fixture.Game, "BepInEx/core/helper.dll")));
    }

    [Fact]
    public void Inspect_finishes_a_commit_interrupted_after_staging()
    {
        using var fixture = new LoaderFixture();
        fixture.Loader.InstallAsync(Pack(extra: null, missing: null), "1.0.0", false, default)
            .GetAwaiter()
            .GetResult();
        var staging = LoaderInstaller.StagingDirectory(fixture.Game);
        foreach (var relative in Allowed)
        {
            var target = Path.Combine(staging, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllText(target, "content of " + relative);
        }
        var files = Allowed
            .Select(relative => new LoaderFile(
                relative,
                AtomicFile.Sha256File(Path.Combine(staging, relative))))
            .ToList();
        File.Delete(Path.Combine(staging, "proxy.dll"));
        var manifest = new LoaderManifest(files) { Version = "2.0.0" };
        var transactionFile = Path.Combine(
            fixture.Launcher,
            LoaderInstaller.TransactionFileName);
        AtomicFile.WriteJson(
            transactionFile,
            new LoaderTransaction(
                LoaderTransactionPhase.Committing,
                manifest),
            SafeFiles.JsonOptions);

        var state = fixture.Loader.Inspect();

        Assert.True(state.Installed);
        Assert.Equal("2.0.0", state.Version);
        Assert.Equal(LoaderIntegrity.Verified, state.Integrity);
        Assert.False(Directory.Exists(staging));
        Assert.False(File.Exists(transactionFile));
        Assert.True(File.Exists(Path.Combine(fixture.Game, "proxy.dll")));
        Assert.Equal(
            "content of BepInEx/core/helper.dll",
            File.ReadAllText(Path.Combine(fixture.Game, "BepInEx/core/helper.dll")));
    }

    [Fact]
    public void Install_serializes_concurrent_operations()
    {
        using var fixture = new LoaderFixture();
        var zip = Pack(extra: null, missing: null);

        var first = fixture.Loader.InstallAsync(zip, "1.0.0", force: true, default);
        var second = fixture.Loader.InstallAsync(zip, "2.0.0", force: true, default);
        var results = Task.WhenAll(first, second).GetAwaiter().GetResult();

        Assert.All(results, result => Assert.True(result.State.Installed));
        var final = fixture.Loader.Inspect();
        Assert.True(final.Installed, final.Detail);
        Assert.Equal(LoaderIntegrity.Verified, final.Integrity);
        Assert.False(Directory.Exists(LoaderInstaller.StagingDirectory(fixture.Game)));
        Assert.False(File.Exists(Path.Combine(
            fixture.Launcher,
            LoaderInstaller.TransactionFileName)));
    }

    [Fact]
    public void Install_and_inspect_preserve_an_unowned_staging_directory()
    {
        using var fixture = new LoaderFixture();
        var stagingRoot = LoaderInstaller.StagingDirectory(fixture.Game);
        var foreign = Path.Combine(stagingRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(foreign);
        var keep = Path.Combine(foreign, "keep.bin");
        File.WriteAllText(keep, "keep");

        _ = fixture.Loader.Inspect();
        var result = fixture.Loader.InstallAsync(
                Pack(extra: null, missing: null), "1.0.0", force: false, default)
            .GetAwaiter()
            .GetResult();

        Assert.True(result.State.Installed);
        Assert.True(File.Exists(keep));
        Assert.True(Directory.Exists(foreign));
    }

    [Fact]
    public void Inspect_recovers_only_the_staging_directory_owned_by_the_marker()
    {
        using var fixture = new LoaderFixture();
        fixture.Loader.InstallAsync(Pack(extra: null, missing: null), "1.0.0", false, default)
            .GetAwaiter()
            .GetResult();
        var previous = fixture.Loader.ReadManifest();
        Assert.NotNull(previous);
        var ownedId = Guid.NewGuid().ToString("N");
        var owned = LoaderInstaller.StagingDirectory(fixture.Game, ownedId);
        Directory.CreateDirectory(owned);
        File.WriteAllText(Path.Combine(owned, "partial.bin"), "partial");
        var foreign = Path.Combine(
            LoaderInstaller.StagingDirectory(fixture.Game),
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(foreign);
        var keep = Path.Combine(foreign, "keep.bin");
        File.WriteAllText(keep, "keep");
        var transactionFile = Path.Combine(
            fixture.Launcher,
            LoaderInstaller.TransactionFileName);
        AtomicFile.WriteJson(
            transactionFile,
            new LoaderTransaction(LoaderTransactionPhase.Staged, previous)
            {
                StagingId = ownedId,
            },
            SafeFiles.JsonOptions);

        var state = fixture.Loader.Inspect();

        Assert.True(state.Installed, state.Detail);
        Assert.Equal("1.0.0", state.Version);
        Assert.False(Directory.Exists(owned));
        Assert.True(File.Exists(keep));
        Assert.False(File.Exists(transactionFile));
    }

    [Fact]
    public void Remove_waits_for_the_operation_lock()
    {
        using var fixture = new LoaderFixture();
        fixture.Loader.InstallAsync(Pack(extra: null, missing: null), "1.0.0", false, default)
            .GetAwaiter()
            .GetResult();
        using var held = new FileStream(
            fixture.Loader.LockFile,
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.None);

        var removal = fixture.Loader.RemoveAsync(default);

        Assert.False(removal.Wait(TimeSpan.FromMilliseconds(150)));
        Assert.True(File.Exists(fixture.Layout.LoaderFile));
        held.Dispose();
        var result = removal.GetAwaiter().GetResult();
        Assert.Equal(Allowed.Length, result.Deleted);
        Assert.False(File.Exists(fixture.Layout.LoaderFile));
    }

    [Fact]
    public void Remove_can_be_cancelled_while_the_operation_lock_is_held()
    {
        using var fixture = new LoaderFixture();
        fixture.Loader.InstallAsync(Pack(extra: null, missing: null), "1.0.0", false, default)
            .GetAwaiter()
            .GetResult();
        using var held = new FileStream(
            fixture.Loader.LockFile,
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.None);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));

        Assert.ThrowsAny<OperationCanceledException>(() =>
            fixture.Loader.RemoveAsync(cts.Token).GetAwaiter().GetResult());

        Assert.True(File.Exists(fixture.Layout.LoaderFile));
        Assert.True(File.Exists(Path.Combine(
            fixture.Game,
            "BepInEx",
            "core",
            "helper.dll")));
    }

    [Fact]
    public void Options_refuse_an_empty_allowlist()
    {
        Assert.Throws<ArgumentException>(() =>
            new LoaderOptions("Sample", "Pack", [], [], []));
    }

    [Fact]
    public void Options_refuse_duplicate_paths()
    {
        Assert.Throws<ArgumentException>(() => new LoaderOptions(
            "Sample",
            "Pack",
            ["proxy.dll"],
            ["proxy.dll", "proxy.dll"],
            []));
    }

    [Fact]
    public void Options_refuse_a_root_file_that_is_not_top_level()
    {
        Assert.Throws<ArgumentException>(() => new LoaderOptions(
            "Sample",
            "Pack",
            ["proxy.dll"],
            ["proxy.dll", "Game.exe"],
            []));
    }

    [Fact]
    public void InstallsAndRemovesAWrappedLoaderWithItsOwnLauncher()
    {
        using var temp = new TempDirectory();
        var game = temp.Combine("game");
        var launcher = temp.Combine("launcher");
        Directory.CreateDirectory(game);
        Directory.CreateDirectory(launcher);
        var options = new LoaderOptions(
            "Northstar",
            string.Empty,
            [],
            ["Northstar/NorthstarLauncher.exe", "Northstar/R2Northstar/Northstar.dll"],
            ["Northstar"],
            "Northstar/NorthstarLauncher.exe")
        {
            PreloaderRelativePath = "Northstar/R2Northstar/Northstar.dll",
        };
        var installer = new LoaderInstaller(new LoaderLayout(launcher, game), options);
        var zip = TestArchives.ZipBytes(
            ("Northstar/NorthstarLauncher.exe", [1]),
            ("Northstar/R2Northstar/Northstar.dll", [2]));

        var installed = installer.InstallAsync(zip, "1.0.0", force: false, default)
            .GetAwaiter().GetResult();

        Assert.True(installed.State.Installed);
        Assert.True(File.Exists(Path.Combine(game, "Northstar/NorthstarLauncher.exe")));
        Assert.True(File.Exists(Path.Combine(game, "Northstar/R2Northstar/Northstar.dll")));

        var removed = installer.RemoveAsync(default).GetAwaiter().GetResult();

        Assert.Equal(2, removed.Deleted);
        Assert.False(File.Exists(Path.Combine(game, "Northstar/NorthstarLauncher.exe")));
        Assert.False(File.Exists(Path.Combine(game, "Northstar/R2Northstar/Northstar.dll")));
    }

    [Fact]
    public void Options_refuse_a_top_level_file_outside_the_allowlist()
    {
        Assert.Throws<ArgumentException>(() => new LoaderOptions(
            "Sample",
            "Pack",
            ["proxy.dll", "doorstop.ini"],
            ["proxy.dll"],
            []));
    }

    [Fact]
    public void Options_accept_one_declared_loader_launcher()
    {
        var options = new LoaderOptions(
            "Northstar",
            string.Empty,
            [],
            ["Northstar/NorthstarLauncher.exe", "Northstar/R2Northstar/Northstar.dll"],
            ["Northstar"],
            "Northstar/NorthstarLauncher.exe");

        Assert.Equal("Northstar/NorthstarLauncher.exe", options.LauncherRelativePath);
    }

    [Fact]
    public void Options_refuse_an_allowlisted_game_executable()
    {
        Assert.Throws<ArgumentException>(() => new LoaderOptions(
            "Sample",
            "Pack",
            ["Game.exe"],
            ["Game.exe"],
            []));
    }

    private static byte[] Pack(string? extra, string? missing, bool skipExtra = false)
    {
        const string wrapper = "LoaderPack/";
        var files = new List<(string Path, string Text)>
        {
            ("README.md", "documentation"),
            ("manifest.json", "{}"),
        };
        foreach (var relative in Allowed)
        {
            if (string.Equals(relative, missing, StringComparison.Ordinal))
                continue;
            files.Add((wrapper + relative, "content of " + relative));
        }
        if (extra is not null && !skipExtra)
            files.Add((wrapper + extra, "extra"));
        return TestArchives.Zip(files.ToArray());
    }

    private sealed class LoaderFixture : IDisposable
    {
        private readonly TempDirectory _temp = new();
        private readonly LoaderOptions _options;

        internal LoaderFixture(bool isGameRunning = false)
        {
            Launcher = _temp.Combine("launcher");
            Game = _temp.Combine("game");
            Directory.CreateDirectory(Launcher);
            Directory.CreateDirectory(Game);
            Layout = new LoaderLayout(Launcher, Game);
            _options = new LoaderOptions(
                "Sample",
                "LoaderPack",
                TopLevel,
                Allowed,
                ["BepInEx", "doorstop_libs"])
            {
                PreloaderRelativePath = "BepInEx/core/BepInEx.Preloader.dll",
                ConfigRelativePath = "BepInEx/config/BepInEx.cfg",
                IsGameRunning = () => isGameRunning,
            };
            Loader = new LoaderInstaller(Layout, _options);
        }

        internal string Launcher { get; }

        internal string Game { get; }

        internal LoaderLayout Layout { get; }

        internal LoaderInstaller Loader { get; }

        public void Dispose() => _temp.Dispose();
    }
}

public sealed class LoaderOptionsTests
{
    [Fact]
    public void AcceptsAdditionalReviewedRoots()
    {
        var options = new LoaderOptions(
            "BepInEx 6",
            "BepInExPack",
            ["winhttp.dll"],
            ["dotnet/hostpolicy.dll", "winhttp.dll"],
            ["BepInEx", "doorstop_libs", "dotnet"]);

        Assert.Equal(["BepInEx", "doorstop_libs", "dotnet"], options.AllowedRoots);
    }

    [Fact]
    public void RefusesAPathOutsideTheDeclaredRoots()
    {
        Action create = () => _ = new LoaderOptions(
            "Loader",
            "Pack",
            ["winhttp.dll"],
            ["dotnet/hostpolicy.dll", "winhttp.dll"],
            []);

        Assert.Throws<ArgumentException>(create);
    }

    [Fact]
    public void AcceptsAnUnwrappedArchive()
    {
        var options = new LoaderOptions(
            "Loader",
            string.Empty,
            ["winhttp.dll"],
            ["BepInEx/core/BepInEx.Preloader.dll", "winhttp.dll"],
            ["BepInEx"]);

        Assert.Equal(string.Empty, options.LoaderName);
    }

    [Fact]
    public void A_custom_family_supplies_every_path_without_bepinex_defaults()
    {
        using var temp = new TempDirectory();
        var launcher = temp.Combine("launcher");
        var game = temp.Combine("game");
        Directory.CreateDirectory(launcher);
        Directory.CreateDirectory(game);
        var layout = new LoaderLayout(launcher, game);
        var options = new LoaderOptions(
            "Northstar",
            string.Empty,
            ["launcher.dll"],
            ["Northstar/core/Northstar.dll", "launcher.dll"],
            ["Northstar"])
        {
            PreloaderRelativePath = "Northstar/core/Northstar.dll",
            ConfigRelativePath = "Northstar/config.cfg"
        };
        var loader = new LoaderInstaller(layout, options);
        var zip = TestArchives.Zip(
            ("Northstar/core/Northstar.dll", "loader"),
            ("launcher.dll", "proxy"));

        var result = loader.InstallAsync(zip, "1.0.0", force: false, default)
            .GetAwaiter()
            .GetResult();

        Assert.True(result.State.Installed);
        Assert.Equal(["Northstar"], options.AllowedRoots);
        Assert.Equal("Northstar/core/Northstar.dll", options.PreloaderRelativePath);
        Assert.True(File.Exists(Path.Combine(game, "Northstar/core/Northstar.dll")));
        Assert.True(File.Exists(Path.Combine(game, "launcher.dll")));

        var family = new LoaderFamily(
            "northstar.loader",
            "northstar-thunderstore/v1",
            "northstar.content-profile",
            null,
            "Northstar",
            "Northstar/core/Northstar.dll",
            ["Northstar"],
            ["Northstar/latest.log"],
            ["Northstar/config"],
            (_, _, _, _, _) => [])
        {
            ProfileContentRoot = "Northstar",
            ProfileContentDirectories = ["mods"],
            ConfigRelativePath = "Northstar/config.cfg",
        };
        var profiles = new ContentProfiles(
            layout,
            new ContentProfileOptions
            {
                ContentRoot = family.ProfileContentRoot,
                ContentDirectories = family.ProfileContentDirectories,
            },
            new DirectProfileWriter(layout));

        Assert.Equal("default", profiles.EnsureDefaultActive());
        Assert.True(Directory.Exists(
            Path.Combine(layout.ProfileRoot("default"), "Northstar", "mods")));
    }

    [Fact]
    public void ContentProfilesAcceptANestedLoaderRoot()
    {
        using var temp = new TempDirectory();
        var game = temp.Combine("game");
        var launcher = temp.Combine("launcher");
        Directory.CreateDirectory(game);
        Directory.CreateDirectory(launcher);
        var layout = new LoaderLayout(launcher, game);
        var profiles = new ContentProfiles(
            layout,
            new ContentProfileOptions
            {
                ContentRoot = "Northstar/R2Northstar",
                ContentDirectories = ["mods", "plugins"],
            },
            new DirectProfileWriter(layout));

        Assert.Equal("default", profiles.EnsureDefaultActive());
        Assert.True(Directory.Exists(Path.Combine(
            layout.ProfileRoot("default"), "Northstar", "R2Northstar", "mods")));
        Assert.True(Directory.Exists(Path.Combine(
            layout.ProfileRoot("default"), "Northstar", "R2Northstar", "plugins")));
    }

    [Fact]
    public void ContentProfilesRefuseARootThatEscapes()
    {
        using var temp = new TempDirectory();
        var layout = new LoaderLayout(temp.Combine("launcher"), temp.Combine("game"));

        Assert.Throws<ArgumentException>(() => new ContentProfiles(
            layout,
            new ContentProfileOptions
            {
                ContentRoot = "../escape",
                ContentDirectories = ["mods"],
            },
            new DirectProfileWriter(layout)));
    }

    [Fact]
    public void RefusesAnEmptyPreloader()
    {
        var options = new LoaderOptions(
            "Loader",
            "Pack",
            ["proxy.dll"],
            ["proxy.dll"],
            []);

        var exception = Assert.Throws<ArgumentException>(() =>
            _ = new LoaderInstaller(new LoaderLayout("launcher", "game"), options));

        Assert.Contains("preloader", exception.Message, StringComparison.OrdinalIgnoreCase);
    }
}
