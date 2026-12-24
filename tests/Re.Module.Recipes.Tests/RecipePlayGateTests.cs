using FluentAssertions;
using Re.Contracts.Commands;
using Re.Module.Sdk;
using Re.Product;

namespace Re.Module.Recipes.Tests;

/// <summary>The play path asks the composed platform launch gate once, with the pack ecosystem id
/// and install instance, only after consent; a refusal never starts a process or Steam handoff.</summary>
public sealed class RecipePlayGateTests
{
    [Fact]
    public async Task BlockedGateRefusesDirectLaunchWithoutStartingTheProcess()
    {
        using var root = new TempRoot();
        using var http = new HttpClient();
        var steamRoot = Path.Combine(root.Path, "steam");
        var runtime = CreateRuntime(root.Path, http, steamRoot);
        var pack = runtime.Find("valheim")!;
        WriteSteamApp(steamRoot, pack, "valheim");
        var gameDir = Path.Combine(steamRoot, "steamapps", "common", "valheim");
        var marker = Path.Combine(gameDir, "launched.marker");
        WriteExecutableScript(
            Path.Combine(gameDir, OperatingSystem.IsWindows() ? "valheim.exe" : "valheim.x86_64"),
            "echo launched > launched.marker");
        var gate = new ScriptedLaunchGate(new LaunchGateDecision(
            false,
            "A mandatory client update is pending.",
            "rl content status --game eco:valheim --instance install"));
        var commands = RecipeTestRuntime.Commands(runtime, gate);

        var result = await PlayAsync(commands, pack.Id);

        var failure = result.Should().BeAssignableTo<RecipeActionResult>().Subject;
        failure.Succeeded.Should().BeFalse();
        failure.Code.Should().Be(RecipePackageCodes.LaunchBlocked);
        failure.Error.Should().Contain("A mandatory client update is pending.");
        failure.Next.Should().Be("rl content status --game eco:valheim --instance install");
        gate.Calls.Should().Be(1);
        gate.GameIds.Should().Equal(pack.EcosystemId);
        gate.InstanceIds.Should().Equal(ContentInstanceIds.Single);
        File.Exists(marker).Should().BeFalse();
    }

    [Fact]
    public async Task BlockedGateRefusesSteamHandoffWithoutStartingSteam()
    {
        using var root = new TempRoot();
        using var http = new HttpClient();
        var steamRoot = Path.Combine(root.Path, "steam");
        var runtime = CreateRuntime(root.Path, http, steamRoot);
        var pack = runtime.Find("repo")!;
        pack.Launch.Default.Should().Be("steam-handoff");
        WriteSteamApp(steamRoot, pack, "repo");
        var marker = Path.Combine(steamRoot, "steam-launched.marker");
        WriteExecutableScript(
            Path.Combine(steamRoot, OperatingSystem.IsWindows() ? "steam.exe" : "steam.sh"),
            "echo launched > steam-launched.marker");
        var gate = new ScriptedLaunchGate(new LaunchGateDecision(
            false,
            "The content deployment journal could not be recovered."));
        var commands = RecipeTestRuntime.Commands(runtime, gate);

        var result = await PlayAsync(commands, pack.Id);

        var failure = result.Should().BeAssignableTo<RecipeActionResult>().Subject;
        failure.Succeeded.Should().BeFalse();
        failure.Code.Should().Be(RecipePackageCodes.LaunchBlocked);
        failure.Error.Should().Contain("The content deployment journal could not be recovered.");
        failure.Next.Should().Be("rl recipe status " + pack.Id);
        gate.Calls.Should().Be(1);
        gate.GameIds.Should().Equal(pack.EcosystemId);
        gate.InstanceIds.Should().Equal(ContentInstanceIds.Single);
        File.Exists(marker).Should().BeFalse();
    }

    [Fact]
    public async Task AllowedGateLaunchesDirectPackAndSurfacesWarnings()
    {
        if (OperatingSystem.IsWindows())
            return;
        using var root = new TempRoot();
        using var http = new HttpClient();
        var steamRoot = Path.Combine(root.Path, "steam");
        var runtime = CreateRuntime(root.Path, http, steamRoot);
        var pack = runtime.Find("valheim")!;
        WriteSteamApp(steamRoot, pack, "valheim");
        var gameDir = Path.Combine(steamRoot, "steamapps", "common", "valheim");
        WriteExecutableScript(Path.Combine(gameDir, "valheim.x86_64"), "exit 0");
        var gate = new ScriptedLaunchGate(new LaunchGateDecision(true)
        {
            Warnings = ["The interrupted content deployment was completed before launch."],
        });
        var commands = RecipeTestRuntime.Commands(runtime, gate);

        var result = await PlayAsync(commands, pack.Id);

        var view = result.Should().BeAssignableTo<RecipePlayView>().Subject;
        view.Started.Should().BeTrue(view.Error);
        view.Mode.Should().Be("direct");
        view.Warning.Should().Contain("The loader is not installed");
        view.Warning.Should().Contain("The interrupted content deployment was completed");
        gate.Calls.Should().Be(1);
        gate.GameIds.Should().Equal(pack.EcosystemId);
        gate.InstanceIds.Should().Equal(ContentInstanceIds.Single);
    }

    [Fact]
    public async Task ThrowingGateFailsWithAStableLaunchGateCode()
    {
        using var root = new TempRoot();
        using var http = new HttpClient();
        var steamRoot = Path.Combine(root.Path, "steam");
        var runtime = CreateRuntime(root.Path, http, steamRoot);
        var pack = runtime.Find("valheim")!;
        WriteSteamApp(steamRoot, pack, "valheim");
        var commands = RecipeTestRuntime.Commands(runtime, new ThrowingLaunchGate());

        var result = await PlayAsync(commands, pack.Id);

        var failure = result.Should().BeAssignableTo<RecipeActionResult>().Subject;
        failure.Succeeded.Should().BeFalse();
        failure.Code.Should().Be(RecipePackageCodes.LaunchGateFailed);
        failure.Error.Should().Contain("gate unavailable");
        failure.Next.Should().Be("rl recipe status " + pack.Id);
    }

    [Fact]
    public async Task PlayRefusesAProfileSwitchDuringTheAwaitedGate()
    {
        if (OperatingSystem.IsWindows())
            return;
        using var root = new TempRoot();
        using var http = new HttpClient();
        var steamRoot = Path.Combine(root.Path, "steam");
        var runtime = CreateRuntime(root.Path, http, steamRoot);
        var pack = runtime.Find("valheim")!;
        WriteSteamApp(steamRoot, pack, "valheim");
        var gameDir = Path.Combine(steamRoot, "steamapps", "common", "valheim");
        var marker = Path.Combine(gameDir, "launched.marker");
        WriteExecutableScript(
            Path.Combine(gameDir, OperatingSystem.IsWindows() ? "valheim.exe" : "valheim.x86_64"),
            "echo launched > launched.marker");
        var context = runtime.InspectContext(pack);
        _ = context.Profiles.Create("shared");
        _ = context.Profiles.Create("other");
        RecipeTestRuntime.Activate(runtime, pack, "shared");
        var gate = new ScriptedLaunchGate(
            new LaunchGateDecision(true),
            () => RecipeTestRuntime.Activate(runtime, pack, "other"));
        var commands = RecipeTestRuntime.Commands(runtime, gate);

        var result = await PlayAsync(commands, pack.Id);

        var failure = result.Should().BeAssignableTo<RecipeActionResult>().Subject;
        failure.Succeeded.Should().BeFalse();
        failure.Code.Should().Be(RecipePackageCodes.LaunchBlocked);
        failure.Error.Should().Contain("changed after approval");
        gate.Calls.Should().Be(1);
        File.Exists(marker).Should().BeFalse();
    }

    [Fact]
    public async Task PreviewDoesNotCallTheLaunchGate()
    {
        using var root = new TempRoot();
        using var http = new HttpClient();
        var steamRoot = Path.Combine(root.Path, "steam");
        var runtime = CreateRuntime(root.Path, http, steamRoot);
        var pack = runtime.Find("valheim")!;
        WriteSteamApp(steamRoot, pack, "valheim");
        var gate = new ScriptedLaunchGate(new LaunchGateDecision(true));
        var commands = RecipeTestRuntime.Commands(runtime, gate);

        var result = await commands.ExecuteAsync(new DynamicCommandInvocation(
            "recipe/recipe.play",
            new Dictionary<string, object?> { ["id"] = pack.Id },
            [],
            false));

        var view = result.Should().BeAssignableTo<RecipePlayView>().Subject;
        view.Mode.Should().Be("preview");
        gate.Calls.Should().Be(0);
    }

    private static RecipeRuntime CreateRuntime(
        string root,
        HttpClient http,
        string steamRoot) =>
        RecipeTestRuntime.Create(
            root,
            http,
            configuration: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["RL_STEAM_ROOT"] = steamRoot,
            });

    private static Task<object?> PlayAsync(RecipeCommandSource commands, string packId) =>
        commands.ExecuteAsync(new DynamicCommandInvocation(
            "recipe/recipe.play",
            new Dictionary<string, object?>
            {
                ["id"] = packId,
                ["allow-launch"] = true,
            },
            [],
            false)).AsTask();

    private static void WriteSteamApp(string steamRoot, GamePack pack, string installDir)
    {
        var appId = pack.Game.Stores[0].AppId;
        var steamApps = Path.Combine(steamRoot, "steamapps");
        Directory.CreateDirectory(Path.Combine(steamApps, "common", installDir));
        File.WriteAllText(
            Path.Combine(steamApps, $"appmanifest_{appId}.acf"),
            $$"""
            "AppState"
            {
                "appid" "{{appId}}"
                "name" "{{pack.DisplayName}}"
                "StateFlags" "4"
                "installdir" "{{installDir}}"
                "buildid" "123"
                "LastUpdated" "1795704300"
            }
            """);
    }

    private static void WriteExecutableScript(string path, string body)
    {
        File.WriteAllText(path, "#!/bin/sh\n" + body + "\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                path,
                UnixFileMode.UserRead
                | UnixFileMode.UserWrite
                | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead
                | UnixFileMode.GroupExecute
                | UnixFileMode.OtherRead
                | UnixFileMode.OtherExecute);
        }
    }

    private sealed class ScriptedLaunchGate(
        LaunchGateDecision decision,
        Action? onPrepare = null) : IGameLaunchGate
    {
        public int Calls { get; private set; }

        public List<string> GameIds { get; } = [];

        public List<string?> InstanceIds { get; } = [];

        public Task<LaunchGateDecision> PrepareLaunchAsync(
            string gameId,
            string? instanceId,
            CancellationToken ct = default)
        {
            Calls++;
            GameIds.Add(gameId);
            InstanceIds.Add(instanceId);
            onPrepare?.Invoke();
            return Task.FromResult(decision);
        }
    }

    private sealed class ThrowingLaunchGate : IGameLaunchGate
    {
        public Task<LaunchGateDecision> PrepareLaunchAsync(
            string gameId,
            string? instanceId,
            CancellationToken ct = default) =>
            throw new InvalidOperationException("gate unavailable");
    }

    private sealed class TempRoot : IDisposable
    {
        internal string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "recipes-play-gate-" + Guid.NewGuid().ToString("N"));

        public TempRoot() => Directory.CreateDirectory(Path);

        public void Dispose()
        {
            if (Directory.Exists(Path))
                Directory.Delete(Path, recursive: true);
        }
    }
}
