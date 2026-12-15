using System.Buffers.Binary;
using System.Reflection;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Re.Abi;
using Re.Module.Library.Local;
using Re.Module.Sdk;
using Re.Module.Testing;
using Re.Product;
using Re.Testing;

namespace Re.Module.Library.Tests;

/// <summary>Desktop discovery is read-only until consented; these tests pin the parser, the
/// preview/apply contract and the stable id rules without starting a process.</summary>
public sealed class LibraryScanTests
{
    [Fact]
    public void DesktopEntryParsesQuotedExecFieldCodesAndGameCategory()
    {
        var root = TempRoot();
        var executable = Path.Combine(root, "Game Binary");
        File.WriteAllText(executable, string.Empty);
        var work = Path.Combine(root, "game fixtures");
        Directory.CreateDirectory(work);
        var icon = Path.Combine(root, "game.png");
        File.WriteAllText(icon, "not an image");
        var desktop = WriteDesktop(
            root,
            "org.example.Game.desktop",
            $"""
            [Desktop Entry]
            Type=Application
            Name=Example Game
            Categories=Game;ActionGame;
            Exec="{executable}" --save "two words" %f %U %i
            Path={work}
            Icon={icon}
            """);

        var read = DesktopEntryReader.Read(desktop, "org.example.Game");

        read.IsGameEntry.Should().BeTrue(read.Reason ?? string.Empty);
        read.Candidate.Should().NotBeNull();
        var candidate = read.Candidate!;
        candidate.BaseId.Should().Be("org.example.game");
        candidate.Name.Should().Be("Example Game");
        candidate.Executable.Should().Be(executable);
        LibraryText.Split(candidate.Arguments).Should().Equal("--save", "two words");
        candidate.WorkingDirectory.Should().Be(work);
        candidate.Icon.Should().Be(icon);
        candidate.Environment.Should().BeNull();

        var envDesktop = WriteDesktop(
            root,
            "env.desktop",
            $"""
            [Desktop Entry]
            Type=Application
            Name=Env Game
            Categories=Game;
            Exec=env GAME_SCALE=2 "{executable}" hd
            """);
        var envRead = DesktopEntryReader.Read(envDesktop, "env");
        envRead.IsGameEntry.Should().BeTrue(envRead.Reason ?? string.Empty);
        envRead.Candidate.Should().NotBeNull();
        var envCandidate = envRead.Candidate!;
        envCandidate.Executable.Should().Be(executable);
        LibraryText.Split(envCandidate.Arguments).Should().Equal("hd");
        envCandidate.Environment.Should().ContainKey("GAME_SCALE")
            .WhoseValue.Should().Be("2");
    }

    [Fact]
    public void DesktopEntryRejectsNonGameMalformedAndNonApplicationEntries()
    {
        var root = TempRoot();
        var executable = Path.Combine(root, "game");
        File.WriteAllText(executable, string.Empty);

        var plain = WriteDesktop(
            root,
            "plain.desktop",
            $"""
            [Desktop Entry]
            Type=Application
            Name=Utility
            Categories=Utility;
            Exec={executable}
            """);
        var link = WriteDesktop(
            root,
            "link.desktop",
            """
            [Desktop Entry]
            Type=Link
            Name=Shortcut
            Categories=Game;
            URL=https://example.invalid
            """);
        var noDisplay = WriteDesktop(
            root,
            "nodisplay.desktop",
            $"""
            [Desktop Entry]
            Type=Application
            Name=Hidden Game
            Categories=Game;
            NoDisplay=true
            Exec={executable}
            """);
        var missingExec = WriteDesktop(
            root,
            "missing.desktop",
            """
            [Desktop Entry]
            Type=Application
            Name=No Command
            Categories=Game;
            """);
        var badQuote = WriteDesktop(
            root,
            "badquote.desktop",
            $"""
            [Desktop Entry]
            Type=Application
            Name=Broken Quote
            Categories=Game;
            Exec="{executable}
            """);
        var missingBinary = WriteDesktop(
            root,
            "missing-binary.desktop",
            """
            [Desktop Entry]
            Type=Application
            Name=Missing Binary
            Categories=Game;
            Exec=/definitely/not/installed/game %U
            """);
        var envOptions = WriteDesktop(
            root,
            "env-options.desktop",
            $"""
            [Desktop Entry]
            Type=Application
            Name=Env Options
            Categories=Game;
            Exec=env -i {executable}
            """);

        var notGame = DesktopEntryReader.Read(plain, "plain");
        notGame.IsGameEntry.Should().BeFalse();
        notGame.Candidate.Should().BeNull();
        notGame.Reason.Should().Be(DesktopEntryReader.NotGame);

        var notApplication = DesktopEntryReader.Read(link, "link");
        notApplication.IsGameEntry.Should().BeFalse();
        notApplication.Candidate.Should().BeNull();
        notApplication.Reason.Should().Be(DesktopEntryReader.NotApplication);

        var hidden = DesktopEntryReader.Read(noDisplay, "nodisplay");
        hidden.IsGameEntry.Should().BeFalse();
        hidden.Candidate.Should().BeNull();
        hidden.Reason.Should().Be(DesktopEntryReader.Hidden);

        var noCommand = DesktopEntryReader.Read(missingExec, "missing");
        noCommand.IsGameEntry.Should().BeTrue();
        noCommand.Candidate.Should().BeNull();
        noCommand.Reason.Should().Be(DesktopEntryReader.MissingExec);

        var broken = DesktopEntryReader.Read(badQuote, "badquote");
        broken.IsGameEntry.Should().BeTrue();
        broken.Candidate.Should().BeNull();
        broken.Reason.Should().StartWith(DesktopEntryReader.MalformedExec);

        var absent = DesktopEntryReader.Read(missingBinary, "missing-binary");
        absent.IsGameEntry.Should().BeTrue();
        absent.Candidate.Should().BeNull();
        absent.Reason.Should().StartWith(DesktopEntryReader.MalformedExec);
        absent.Reason.Should().Contain("not found");

        var envUnsupported = DesktopEntryReader.Read(envOptions, "env-options");
        envUnsupported.IsGameEntry.Should().BeTrue();
        envUnsupported.Candidate.Should().BeNull();
        envUnsupported.Reason.Should().StartWith(DesktopEntryReader.MalformedExec);
        envUnsupported.Reason.Should().Contain("options");
    }

    [Fact]
    public async Task PreviewMakesNoWritesAndApplySkipsTheExistingId()
    {
        var root = TempRoot();
        var executable = Path.Combine(root, "game");
        File.WriteAllText(executable, string.Empty);
        var work = Path.Combine(root, "work");
        Directory.CreateDirectory(work);
        var icon = Path.Combine(root, "icon.png");
        File.WriteAllText(icon, "not an image");
        WriteDesktop(
            root,
            "example.desktop",
            $"""
            [Desktop Entry]
            Type=Application
            Name=Example
            Categories=Game;
            Exec="{executable}" --fullscreen %U
            Path={work}
            Icon={icon}
            """);

        var store = new InMemoryStore();
        var services = new ModuleServices();
        services.Provide<IStore>(store);
        await using var host = await StartAsync(services);

        var preview = await host.RunAsync(
            "--json", "library", "scan", "--from", "desktop", "--root", root);
        preview.Succeeded.Should().BeTrue(preview.StandardOutput + preview.StandardError);
        var previewPayload = Payload(preview.StandardOutput);
        previewPayload.GetProperty("applied").GetBoolean().Should().BeFalse();
        previewPayload.GetProperty("scanned").GetInt32().Should().Be(1);
        previewPayload.GetProperty("ready").GetInt32().Should().Be(1);
        previewPayload.GetProperty("imported").GetInt32().Should().Be(0);
        var previewEntries = previewPayload.GetProperty("entries");
        previewEntries.GetArrayLength().Should().Be(1);
        previewEntries[0].GetProperty("status").GetString().Should().Be("ready");
        previewEntries[0].GetProperty("executable").GetString().Should().Be(executable);
        (await RecipeAsync(host, "example")).Should().BeNull();

        var apply = await host.RunAsync(
            "--json", "library", "scan", "--from", "desktop", "--root", root, "--yes");
        apply.Succeeded.Should().BeTrue(apply.StandardOutput + apply.StandardError);
        var applyPayload = Payload(apply.StandardOutput);
        applyPayload.GetProperty("applied").GetBoolean().Should().BeTrue();
        applyPayload.GetProperty("imported").GetInt32().Should().Be(1);
        applyPayload.GetProperty("entries")[0].GetProperty("status").GetString()
            .Should().Be("imported");

        var recipe = await RecipeAsync(host, "example");
        recipe.Should().NotBeNull();
        recipe!.Name.Should().Be("Example");
        var profile = recipe.Profiles.Should().ContainSingle().Subject;
        profile.Executable.Should().Be(executable);
        profile.Runner.Should().Be(LibraryRunner.Native);
        profile.RunnerKind.Should().Be(LibraryRunnerKinds.Native);
        profile.IsDefault.Should().BeTrue();
        profile.WorkingDirectory.Should().Be(work);
        LibraryText.Split(profile.Arguments).Should().Equal("--fullscreen");
        recipe.Artwork.Should().NotBeNull();
        recipe.Artwork!.Icon.Should().Be(icon);
        recipe.Metadata!.Source.Should().Be("desktop");
        recipe.Metadata.SourceId.Should().Be("example");

        var again = await host.RunAsync(
            "--json", "library", "scan", "--from", "desktop", "--root", root, "--yes");
        again.Succeeded.Should().BeTrue(again.StandardOutput + again.StandardError);
        var againPayload = Payload(again.StandardOutput);
        againPayload.GetProperty("imported").GetInt32().Should().Be(0);
        againPayload.GetProperty("skipped").GetInt32().Should().Be(1);
        againPayload.GetProperty("entries")[0].GetProperty("reason").GetString()
            .Should().Contain("already");
        (await RecipeAsync(host, "example")).Should().NotBeNull();
    }

    [Fact]
    public async Task CollisionProducesDistinctStableIds()
    {
        if (OperatingSystem.IsWindows())
            return;
        var root = TempRoot();
        var executable = Path.Combine(root, "game");
        File.WriteAllText(executable, string.Empty);
        WriteDesktop(
            root,
            "Game.desktop",
            $"""
            [Desktop Entry]
            Type=Application
            Name=Game One
            Categories=Game;
            Exec={executable}
            """);
        WriteDesktop(
            root,
            "game!.desktop",
            $"""
            [Desktop Entry]
            Type=Application
            Name=Game Two
            Categories=Game;
            Exec={executable}
            """);

        var services = new ModuleServices();
        services.Provide<IStore>(new InMemoryStore());
        await using var host = await StartAsync(services);

        var apply = await host.RunAsync(
            "--json", "library", "scan", "--from", "desktop", "--root", root, "--yes");

        apply.Succeeded.Should().BeTrue(apply.StandardOutput + apply.StandardError);
        var payload = Payload(apply.StandardOutput);
        payload.GetProperty("imported").GetInt32().Should().Be(2);
        var ids = payload.GetProperty("entries").EnumerateArray()
            .Select(entry => entry.GetProperty("id").GetString())
            .ToArray();
        ids.Should().BeEquivalentTo(new[] { "game", "game-2" });
        ids.Should().OnlyHaveUniqueItems();
        (await RecipeAsync(host, "game")).Should().NotBeNull();
        (await RecipeAsync(host, "game-2")).Should().NotBeNull();

        var rescan = await host.RunAsync(
            "--json", "library", "scan", "--from", "desktop", "--root", root);
        rescan.Succeeded.Should().BeTrue(rescan.StandardOutput + rescan.StandardError);
        var rescanEntries = Payload(rescan.StandardOutput).GetProperty("entries")
            .EnumerateArray()
            .Select(entry => entry.GetProperty("id").GetString())
            .ToArray();
        rescanEntries.Should().BeEquivalentTo(new[] { "game", "game-2" });
    }

    [Fact]
    public async Task ScanNeverStartsAProcessOrWritesOutsideTheStore()
    {
        var root = TempRoot();
        var marker = Path.Combine(root, "started");
        var script = Path.Combine(root, "game.sh");
        File.WriteAllText(script, $"#!/bin/sh\ntouch {marker}\n");
        WriteDesktop(
            root,
            "script.desktop",
            $"""
            [Desktop Entry]
            Type=Application
            Name=Script Game
            Categories=Game;
            Exec="{script}" %F
            """);
        var before = Snapshot(root);

        var services = new ModuleServices();
        services.Provide<IStore>(new InMemoryStore());
        await using var host = await StartAsync(services);

        var apply = await host.RunAsync(
            "--json", "library", "scan", "--from", "desktop", "--root", root, "--yes");

        apply.Succeeded.Should().BeTrue(apply.StandardOutput + apply.StandardError);
        Payload(apply.StandardOutput).GetProperty("imported").GetInt32().Should().Be(1);
        File.Exists(marker).Should().BeFalse("scanning must never execute a desktop entry");
        Snapshot(root).Should().Equal(before);
    }

    [Fact]
    public async Task ExecutableScanPreviewsAppliesAndSkipsInstallers()
    {
        var root = TempRoot();
        File.WriteAllText(Path.Combine(root, "game.exe"), string.Empty);
        File.WriteAllText(Path.Combine(root, "unins000.exe"), string.Empty);
        var nested = Path.Combine(root, "chapter");
        Directory.CreateDirectory(nested);
        File.WriteAllText(Path.Combine(nested, "chapter2.exe"), string.Empty);

        var services = new ModuleServices();
        services.Provide<IStore>(new InMemoryStore());
        await using var host = await StartAsync(services);

        var preview = await host.RunAsync(
            "--json", "library", "scan", "--from", "executables", "--root", root);
        preview.Succeeded.Should().BeTrue(preview.StandardOutput + preview.StandardError);
        var previewPayload = Payload(preview.StandardOutput);
        previewPayload.GetProperty("source").GetString().Should().Be("executables");
        previewPayload.GetProperty("ready").GetInt32().Should().Be(2);
        previewPayload.GetProperty("imported").GetInt32().Should().Be(0);
        previewPayload.GetProperty("entries").EnumerateArray()
            .Should().Contain(entry =>
                entry.GetProperty("status").GetString() == "skipped"
                && entry.GetProperty("reason").GetString()!.Contains("installer"));
        (await RecipeAsync(host, "game")).Should().BeNull();

        var apply = await host.RunAsync(
            "--json", "library", "scan", "--from", "executables", "--root", root, "--yes");
        apply.Succeeded.Should().BeTrue(apply.StandardOutput + apply.StandardError);
        var applyPayload = Payload(apply.StandardOutput);
        applyPayload.GetProperty("imported").GetInt32().Should().Be(2);
        var recipe = await RecipeAsync(host, "game");
        recipe.Should().NotBeNull();
        recipe!.Profiles![0].Executable.Should().Be(Path.Combine(root, "game.exe"));
        (await RecipeAsync(host, "chapter2")).Should().NotBeNull();
        (await RecipeAsync(host, "unins000")).Should().BeNull();
    }

    [Fact]
    public async Task MacBundleIsOneCandidateWithItsInnerExecutable()
    {
        var root = TempRoot();
        var bundle = Path.Combine(root, "Example.app");
        var macos = Path.Combine(bundle, "Contents", "MacOS");
        var resources = Path.Combine(bundle, "Contents", "Resources");
        Directory.CreateDirectory(macos);
        Directory.CreateDirectory(resources);
        File.WriteAllText(Path.Combine(macos, "example"), string.Empty);
        File.WriteAllText(Path.Combine(resources, "example.icns"), "icon");
        File.WriteAllText(
            Path.Combine(bundle, "Contents", "Info.plist"),
            """
            <?xml version="1.0" encoding="UTF-8"?>
            <plist version="1.0">
              <dict>
                <key>CFBundleName</key><string>Example Game</string>
                <key>CFBundleExecutable</key><string>example</string>
                <key>CFBundleIconFile</key><string>example</string>
              </dict>
            </plist>
            """);

        var services = new ModuleServices();
        services.Provide<IStore>(new InMemoryStore());
        await using var host = await StartAsync(services);

        var apply = await host.RunAsync(
            "--json", "library", "scan", "--from", "executables", "--root", root, "--yes");

        apply.Succeeded.Should().BeTrue(apply.StandardOutput + apply.StandardError);
        var payload = Payload(apply.StandardOutput);
        payload.GetProperty("imported").GetInt32().Should().Be(1);
        var recipe = await RecipeAsync(host, "example");
        recipe.Should().NotBeNull();
        recipe!.Name.Should().Be("Example Game");
        recipe.Profiles![0].Executable.Should().Be(Path.Combine(macos, "example"));
        recipe.Artwork!.Icon.Should().Be(Path.Combine(resources, "example.icns"));
        recipe.Metadata!.Source.Should().Be("macos-app");
    }

    [Fact]
    public async Task StartMenuScanReadsShortcutsAndSkipsBrokenTargets()
    {
        var root = TempRoot();
        var games = Path.Combine(root, "Games", "Example");
        Directory.CreateDirectory(games);
        var target = Path.Combine(games, "example.exe");
        File.WriteAllText(target, string.Empty);
        WriteShortcut(root, "Example.lnk", target, "--windowed", games);
        var uninstaller = Path.Combine(root, "unins000.exe");
        File.WriteAllText(uninstaller, string.Empty);
        WriteShortcut(root, "Uninstall.lnk", uninstaller);
        WriteShortcut(root, "Missing.lnk", Path.Combine(root, "missing.exe"));

        var services = new ModuleServices();
        services.Provide<IStore>(new InMemoryStore());
        await using var host = await StartAsync(services);

        var preview = await host.RunAsync(
            "--json", "library", "scan", "--from", "start-menu", "--root", root);
        preview.Succeeded.Should().BeTrue(preview.StandardOutput + preview.StandardError);
        var previewPayload = Payload(preview.StandardOutput);
        previewPayload.GetProperty("source").GetString().Should().Be("start-menu");
        previewPayload.GetProperty("ready").GetInt32().Should().Be(1);
        previewPayload.GetProperty("skipped").GetInt32().Should().Be(2);
        var reasons = previewPayload.GetProperty("entries").EnumerateArray()
            .Select(entry => entry.GetProperty("reason").GetString())
            .Where(reason => reason is not null)
            .ToArray();
        reasons.Should().Contain("installer-or-helper");
        reasons.Should().Contain("shortcut-target-not-found");
        (await RecipeAsync(host, "example")).Should().BeNull();

        var apply = await host.RunAsync(
            "--json", "library", "scan", "--from", "start-menu", "--root", root, "--yes");
        apply.Succeeded.Should().BeTrue(apply.StandardOutput + apply.StandardError);
        Payload(apply.StandardOutput).GetProperty("imported").GetInt32().Should().Be(1);

        var recipe = await RecipeAsync(host, "example");
        recipe.Should().NotBeNull();
        recipe!.Metadata!.Source.Should().Be("start-menu");
        recipe.Metadata.Platform.Should().Be("Windows");
        var profile = recipe.Profiles.Should().ContainSingle().Subject;
        profile.Executable.Should().Be(target);
        profile.Arguments.Should().Be("--windowed");
        profile.WorkingDirectory.Should().Be(games);
    }

    [Fact]
    public async Task ApplicationsScanUsesAnExplicitRoot()
    {
        var root = TempRoot();
        WriteAppBundle(root, "Game.app", "public.app-category.games");

        var services = new ModuleServices();
        services.Provide<IStore>(new InMemoryStore());
        await using var host = await StartAsync(services);

        var apply = await host.RunAsync(
            "--json", "library", "scan", "--from", "applications", "--root", root, "--yes");

        apply.Succeeded.Should().BeTrue(apply.StandardOutput + apply.StandardError);
        Payload(apply.StandardOutput).GetProperty("imported").GetInt32().Should().Be(1);
        var recipe = await RecipeAsync(host, "game");
        recipe.Should().NotBeNull();
        recipe!.Metadata!.Source.Should().Be("macos-app");
        recipe.Metadata.Platform.Should().Be("macOS");
    }

    [Fact]
    public void StartMenuGamesFolderMarksAShortcutAsAGame()
    {
        var root = TempRoot();
        var games = Path.Combine(root, "Games");
        var utilities = Path.Combine(root, "Utilities");
        Directory.CreateDirectory(games);
        Directory.CreateDirectory(utilities);
        var target = Path.Combine(root, "Launcher.exe");
        File.WriteAllText(target, string.Empty);
        var game = WriteShortcut(root, Path.Combine("Games", "Game.lnk"), target);
        var utility = WriteShortcut(root, Path.Combine("Utilities", "Tool.lnk"), target);

        var gameRead = WindowsShortcutReader.Read(
            game, "Games/Game.lnk", requireGameTarget: true);
        var utilityRead = WindowsShortcutReader.Read(
            utility, "Utilities/Tool.lnk", requireGameTarget: true);

        gameRead.IsGameEntry.Should().BeTrue(gameRead.Reason);
        gameRead.Candidate.Should().NotBeNull();
        utilityRead.IsGameEntry.Should().BeFalse();
        utilityRead.Reason.Should().Be("not-a-game-shortcut");
    }

    [Fact]
    public void MacApplicationScanFiltersNonGameCategoriesWhenAutomatic()
    {
        var root = TempRoot();
        WriteAppBundle(root, "Game.app", "public.app-category.games");
        WriteAppBundle(root, "Browser.app", "public.app-category.utilities");
        WriteAppBundle(root, "Plain.app", null);

        var scan = ExecutableScan.Discover(
            [root], 2, bundlesOnly: true, requireGameCategory: true);

        scan.Scanned.Should().Be(3);
        scan.Entries.Count(entry => entry.Read.Candidate is not null).Should().Be(1);
        scan.Entries.Should().Contain(entry =>
            entry.Read.Reason == "not-a-game-application");
        scan.Entries.Should().Contain(entry =>
            entry.Read.Reason == "application-category-missing");
    }

    [Fact]
    public void BinaryPlistBundleReadsStandardStringKeys()
    {
        var root = TempRoot();
        var bundle = Path.Combine(root, "Binary.app");
        var macos = Path.Combine(bundle, "Contents", "MacOS");
        Directory.CreateDirectory(macos);
        File.WriteAllText(Path.Combine(macos, "binarygame"), string.Empty);
        File.WriteAllBytes(
            Path.Combine(bundle, "Contents", "Info.plist"),
            Convert.FromBase64String(
                "YnBsaXN0MDDTAQIDBAUGXxASQ0ZCdW5kbGVFeGVjdXRhYmxlXENGQnVuZGxlTmFtZV8QGUxTQXBwbGljYXRpb25DYXRlZ29yeVR5cGVaYmluYXJ5Z2FtZVtCaW5hcnkgR2FtZV8QGXB1YmxpYy5hcHAtY2F0ZWdvcnkuZ2FtZXMIDyQxTVhkAAAAAAAAAQEAAAAAAAAABwAAAAAAAAAAAAAAAAAAAIA="));

        var scan = ExecutableScan.Discover(
            [root], 2, bundlesOnly: true, requireGameCategory: true);

        var candidate = scan.Entries.Should().ContainSingle().Subject.Read.Candidate;
        candidate.Should().NotBeNull();
        candidate!.Name.Should().Be("Binary Game");
        candidate.Executable.Should().EndWith(Path.Combine("Contents", "MacOS", "binarygame"));
    }

    [Fact]
    public async Task AutoUsesDesktopEntriesOnLinux()
    {
        if (!OperatingSystem.IsLinux())
            return;
        var root = TempRoot();
        var executable = Path.Combine(root, "game");
        File.WriteAllText(executable, string.Empty);
        WriteDesktop(
            root,
            "auto.desktop",
            $"""
            [Desktop Entry]
            Type=Application
            Name=Auto Game
            Categories=Game;
            Exec={executable}
            """);

        var services = new ModuleServices();
        services.Provide<IStore>(new InMemoryStore());
        await using var host = await StartAsync(services);

        var preview = await host.RunAsync("--json", "library", "scan", "--root", root);

        preview.Succeeded.Should().BeTrue(preview.StandardOutput + preview.StandardError);
        var payload = Payload(preview.StandardOutput);
        payload.GetProperty("source").GetString().Should().Be("desktop");
        payload.GetProperty("ready").GetInt32().Should().Be(1);
    }

    [Fact]
    public async Task NativeScanSourcesRefuseAutomaticUseOffTheirHost()
    {
        if (!OperatingSystem.IsLinux())
            return;

        var services = new ModuleServices();
        services.Provide<IStore>(new InMemoryStore());
        await using var host = await StartAsync(services);

        var startMenu = await host.RunAsync("library", "scan", "--from", "start-menu");
        startMenu.Succeeded.Should().BeFalse();
        startMenu.StandardOutput.Should().Contain("Windows");

        var applications = await host.RunAsync("library", "scan", "--from", "applications");
        applications.Succeeded.Should().BeFalse();
        applications.StandardOutput.Should().Contain("macOS");
    }

    [Fact]
    public async Task ExecutableScanRequiresARootAndUnknownSourcesAreRefused()
    {
        var root = TempRoot();
        var services = new ModuleServices();
        services.Provide<IStore>(new InMemoryStore());
        await using var host = await StartAsync(services);

        var refused = await host.RunAsync("library", "scan", "--from", "executables");
        refused.Succeeded.Should().BeFalse();
        refused.StandardOutput.Should().Contain("--root");

        (await host.RunAsync("library", "scan", "--from", "unknown", "--root", root))
            .Succeeded.Should().BeFalse();
    }

    [Fact]
    public void ScanCommandIsRegisteredOnTheLibraryGroup()
    {
        typeof(LibraryScanCommand)
            .GetCustomAttributes(typeof(CommandAttribute), false)
            .Cast<CommandAttribute>()
            .Single()
            .Id.Should().Be("re.product/library.scan");
    }

    private static async Task<ModuleTestHost> StartAsync(ModuleServices services) =>
        await ModuleTestHost.StartAsync(
            new LocalLibraryModule(),
            new ModuleTestHostOptions
            {
                Services = services,
                Configuration = new Dictionary<string, string>(StringComparer.Ordinal),
                Settings = [],
            });

    private static Task<LocalGame?> RecipeAsync(ModuleTestHost host, string id) =>
        host.ModuleStore.GetAsync<LocalGame>(new EntityRef(LibraryRecipeStore.Kind, id));

    private static string TempRoot()
    {
        var path = Path.Combine(
            Path.GetTempPath(), "re-library-tests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static string WriteDesktop(string root, string name, string content)
    {
        var path = Path.Combine(root, name);
        File.WriteAllText(path, content);
        return path;
    }

    private static string WriteShortcut(
        string root,
        string name,
        string target,
        string? arguments = null,
        string? workingDirectory = null)
    {
        var path = Path.Combine(root, name);
        var flags = 0x0000_0001u | 0x0000_0002u | 0x0000_0004u | 0x0000_0080u;
        if (workingDirectory is not null)
            flags |= 0x0000_0010u;
        if (arguments is not null)
            flags |= 0x0000_0020u;

        var targetDirectory = Path.GetDirectoryName(target)!;
        var localBase = Encoding.UTF8.GetBytes(targetDirectory + "\0");
        var suffix = Encoding.UTF8.GetBytes(Path.GetFileName(target) + "\0");
        var infoSize = 0x1C + localBase.Length + suffix.Length;
        var info = new byte[infoSize];
        BinaryPrimitives.WriteUInt32LittleEndian(info.AsSpan(0), (uint)infoSize);
        BinaryPrimitives.WriteUInt32LittleEndian(info.AsSpan(4), 0x1C);
        BinaryPrimitives.WriteUInt32LittleEndian(info.AsSpan(8), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(info.AsSpan(12), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(info.AsSpan(16), 0x1C);
        BinaryPrimitives.WriteUInt32LittleEndian(info.AsSpan(20), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(
            info.AsSpan(24), (uint)(0x1C + localBase.Length));
        Buffer.BlockCopy(localBase, 0, info, 0x1C, localBase.Length);
        Buffer.BlockCopy(suffix, 0, info, 0x1C + localBase.Length, suffix.Length);

        var strings = new List<byte>();
        AddShortcutString(strings, Path.GetFileNameWithoutExtension(name));
        if (workingDirectory is not null)
            AddShortcutString(strings, workingDirectory);
        if (arguments is not null)
            AddShortcutString(strings, arguments);

        var bytes = new byte[76 + 4 + info.Length + strings.Count];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0), 0x4C);
        byte[] clsid =
        [
            0x01, 0x14, 0x02, 0x00, 0x00, 0x00, 0x00, 0x00,
            0xC0, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x46,
        ];
        Buffer.BlockCopy(clsid, 0, bytes, 4, clsid.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(20), flags);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(76), 2);
        Buffer.BlockCopy(info, 0, bytes, 80, info.Length);
        Buffer.BlockCopy(strings.ToArray(), 0, bytes, 80 + info.Length, strings.Count);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static void AddShortcutString(List<byte> buffer, string value)
    {
        var count = new byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(count, (ushort)value.Length);
        buffer.AddRange(count);
        buffer.AddRange(Encoding.Unicode.GetBytes(value));
    }

    private static void WriteAppBundle(string root, string name, string? category)
    {
        var bundle = Path.Combine(root, name);
        var macos = Path.Combine(bundle, "Contents", "MacOS");
        var resources = Path.Combine(bundle, "Contents", "Resources");
        Directory.CreateDirectory(macos);
        Directory.CreateDirectory(resources);
        var executable = Path.GetFileNameWithoutExtension(name);
        File.WriteAllText(Path.Combine(macos, executable), string.Empty);
        File.WriteAllText(Path.Combine(resources, executable + ".icns"), "icon");
        var categoryXml = category is null
            ? string.Empty
            : $"<key>LSApplicationCategoryType</key><string>{category}</string>";
        File.WriteAllText(
            Path.Combine(bundle, "Contents", "Info.plist"),
            $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <plist version="1.0">
              <dict>
                <key>CFBundleName</key><string>{Path.GetFileNameWithoutExtension(name)}</string>
                <key>CFBundleExecutable</key><string>{executable}</string>
                {categoryXml}
              </dict>
            </plist>
            """);
    }

    private static string[] Snapshot(string root) =>
        Directory
            .GetFileSystemEntries(root, "*", SearchOption.AllDirectories)
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();

    private static JsonElement Payload(string output)
    {
        using var document = JsonDocument.Parse(output.Trim());
        return document.RootElement.GetProperty("data").GetProperty("payload").Clone();
    }
}
