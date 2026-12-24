using FluentAssertions;
using Re.Abi;
using Re.Module.Library.Local;
using Re.Module.Sdk;
using Re.Module.Testing;
using Re.Product;

namespace Re.Module.Library.Tests;

public sealed class LibraryCompatibilityPointTests
{
    private const string RunnerId = "managed.proton";

    [Fact]
    public async Task ContributedRuntimeWinsTheCompatibilityPoint()
    {
        var runtime = new StubCompatibilityRuntime();
        await using var host = await StartAsync(
            new StubContributionModule("compat.one", runtime));

        var point = host.Host.ExtensionPoint<ICompatibilityRuntime>(
            LibraryExtensionPoints.Compatibility);

        point.Status.Should().Be(ExtensionPointStatus.Ready);
        point.Contributions.Should().ContainSingle().Which.Value.Should().BeSameAs(runtime);
        point.TryGetSingle(out var only).Should().BeTrue();
        only!.Value.Should().BeSameAs(runtime);
    }

    [Fact]
    public async Task TwoContributionsConflictOnTheSingleSlot()
    {
        await using var host = await StartAsync(
            new StubContributionModule("compat.one", new StubCompatibilityRuntime()),
            new StubContributionModule("compat.two", new StubCompatibilityRuntime()));

        var point = host.Host.ExtensionPoint<ICompatibilityRuntime>(
            LibraryExtensionPoints.Compatibility);

        point.Status.Should().Be(ExtensionPointStatus.Conflicted);
        point.Contributions.Should().BeEmpty();
        point.TryGetSingle(out _).Should().BeFalse();

        var run = await host.RunAsync(
            "--json", "library", "add", "demo", "--name", "Demo", "--executable", "game.exe",
            "--runner-id", RunnerId);

        run.Succeeded.Should().BeFalse();
        (run.StandardOutput + run.StandardError).Should()
            .Contain(ManagedRunnerErrors.ProviderConflict);
    }

    [Fact]
    public async Task LibraryAddResolvesTheRunnerThroughTheCompatibilityPoint()
    {
        await using var host = await StartAsync(
            new StubContributionModule("compat.one", new StubCompatibilityRuntime()));

        var run = await host.RunAsync(
            "--json", "library", "add", "demo", "--name", "Demo", "--executable", "game.exe",
            "--runner-id", RunnerId);

        run.Succeeded.Should().BeTrue(run.StandardOutput + run.StandardError);
        var game = await host.ModuleStore.GetAsync<LocalGame>(
            new EntityRef(LibraryRecipeStore.Kind, "demo"));
        game.Should().NotBeNull();
        var profile = game!.FindProfile("default");
        profile.Should().NotBeNull();
        profile!.Runner.Should().Be(StubCompatibilityRuntime.Executable);
        profile.RunnerKind.Should().Be("proton");
        profile.RunnerId.Should().Be(RunnerId);
    }

    [Fact]
    public async Task ProfileRunnerAuthoritySelectsClearsAndPreservesProfileFields()
    {
        await using var host = await StartAsync(
            new StubContributionModule("compat.one", new StubCompatibilityRuntime()));
        var add = await host.RunAsync(
            "library", "add", "demo", "--name", "Demo", "--executable", "/bin/true",
            "--args", "game arg", "--env", "DEMO=1", "--dll-override", "d3d11=n",
            "--wrapper", "/bin/true", "--runner-args", "pre");
        add.Succeeded.Should().BeTrue(add.StandardOutput + add.StandardError);

        var repository = host.Services.Find<ILibraryRecipeAuthority>();
        repository.Should().NotBeNull();
        var runners = repository!.Should().BeAssignableTo<ILibraryProfileRunnerAuthority>().Which;

        var applied = await runners.SetProfileRunnerAsync("demo", "default", null, RunnerId);
        applied.Should().NotBeNull();
        var profile = applied!.FindProfile("default")!;
        profile.Runner.Should().Be(StubCompatibilityRuntime.Executable);
        profile.RunnerKind.Should().Be("proton");
        profile.RunnerId.Should().Be(RunnerId);
        profile.RunnerArguments.Should().Be("pre");
        profile.WineArch.Should().BeNull();
        profile.Name.Should().Be("Default");
        profile.Executable.Should().Be("/bin/true");
        profile.Arguments.Should().Be("game arg");
        profile.Environment!["DEMO"].Should().Be("1");
        profile.DllOverrides!["d3d11"].Should().Be("n");
        profile.Wrappers.Should().Equal("/bin/true");
        profile.IsDefault.Should().BeTrue();

        var stored = await host.ModuleStore.GetAsync<LocalGame>(
            new EntityRef(LibraryRecipeStore.Kind, "demo"));
        stored!.FindProfile("default")!.RunnerId.Should().Be(RunnerId);
        stored.FindProfile("default")!.Runner.Should().Be(StubCompatibilityRuntime.Executable);

        var switched = await runners.SetProfileRunnerAsync(
            "demo", "default", " " + RunnerId + " ", StubCompatibilityRuntime.WineId);
        switched.Should().NotBeNull();
        profile = switched!.FindProfile("default")!;
        profile.Runner.Should().Be(StubCompatibilityRuntime.WineExecutable);
        profile.RunnerKind.Should().Be("wine");
        profile.RunnerId.Should().Be(StubCompatibilityRuntime.WineId);
        profile.WineArch.Should().Be("win64");
        profile.RunnerArguments.Should().Be("pre");
        profile.Arguments.Should().Be("game arg");
        profile.Environment!["DEMO"].Should().Be("1");
        profile.IsDefault.Should().BeTrue();

        var noop = await runners.SetProfileRunnerAsync(
            "demo", "default", StubCompatibilityRuntime.WineId,
            " " + StubCompatibilityRuntime.WineId + " ");
        noop.Should().NotBeNull();
        noop!.FindProfile("default")!.RunnerId.Should().Be(StubCompatibilityRuntime.WineId);

        var stale = async () =>
            await runners.SetProfileRunnerAsync("demo", "default", RunnerId, "");
        await stale.Should().ThrowAsync<InvalidOperationException>();
        stored = await host.ModuleStore.GetAsync<LocalGame>(
            new EntityRef(LibraryRecipeStore.Kind, "demo"));
        stored!.FindProfile("default")!.RunnerId.Should().Be(StubCompatibilityRuntime.WineId);

        var cleared = await runners.SetProfileRunnerAsync(
            "demo", "default", StubCompatibilityRuntime.WineId, "");
        cleared.Should().NotBeNull();
        profile = cleared!.FindProfile("default")!;
        profile.RunnerId.Should().BeNull();
        profile.Runner.Should().Be(StubCompatibilityRuntime.WineExecutable);
        profile.RunnerKind.Should().Be("wine");
        profile.WineArch.Should().Be("win64");
        profile.RunnerArguments.Should().Be("pre");
        profile.Arguments.Should().Be("game arg");
        profile.IsDefault.Should().BeTrue();

        var noopClear = await runners.SetProfileRunnerAsync("demo", "default", null, "");
        noopClear.Should().NotBeNull();
        noopClear!.FindProfile("default")!.RunnerId.Should().BeNull();
    }

    [Fact]
    public async Task ProfileRunnerAuthorityDefaultsProtonRunnerArguments()
    {
        await using var host = await StartAsync(
            new StubContributionModule("compat.one", new StubCompatibilityRuntime()));
        var add = await host.RunAsync(
            "library", "add", "demo", "--name", "Demo", "--executable", "/bin/true");
        add.Succeeded.Should().BeTrue(add.StandardOutput + add.StandardError);
        var runners = (ILibraryProfileRunnerAuthority)host.Services
            .Find<ILibraryRecipeAuthority>()!;

        var applied = await runners.SetProfileRunnerAsync("demo", "default", null, RunnerId);
        applied!.FindProfile("default")!.RunnerArguments.Should().Be("run");
    }

    [Fact]
    public async Task ProfileRunnerAuthorityRefusesInvalidMissingAndProviderAbsent()
    {
        await using var host = await StartAsync(
            new StubContributionModule("compat.one", new StubCompatibilityRuntime()));
        var add = await host.RunAsync(
            "library", "add", "demo", "--name", "Demo", "--executable", "/bin/true");
        add.Succeeded.Should().BeTrue(add.StandardOutput + add.StandardError);
        var runners = (ILibraryProfileRunnerAuthority)host.Services
            .Find<ILibraryRecipeAuthority>()!;

        (await runners.SetProfileRunnerAsync("ghost", "default", null, RunnerId))
            .Should().BeNull();
        (await runners.SetProfileRunnerAsync("demo", "ghost", null, RunnerId))
            .Should().BeNull();

        var unknown = async () =>
            await runners.SetProfileRunnerAsync("demo", "default", null, "not-installed");
        await unknown.Should().ThrowAsync<ArgumentException>();
        var pathLike = async () => await runners.SetProfileRunnerAsync(
            "demo", "default", null, "/opt/proton/files/bin/proton");
        await pathLike.Should().ThrowAsync<ArgumentException>();
        var stale = async () =>
            await runners.SetProfileRunnerAsync("demo", "default", RunnerId, "");
        await stale.Should().ThrowAsync<InvalidOperationException>();
        var blankGame = async () =>
            await runners.SetProfileRunnerAsync(" ", "default", null, RunnerId);
        await blankGame.Should().ThrowAsync<ArgumentException>();

        var profile = (await host.ModuleStore.GetAsync<LocalGame>(
            new EntityRef(LibraryRecipeStore.Kind, "demo")))!.FindProfile("default")!;
        profile.RunnerId.Should().BeNull();
        profile.Runner.Should().Be("native");
        profile.RunnerKind.Should().Be("native");

        await using var alone = await StartAsync();
        var aloneAdd = await alone.RunAsync(
            "library", "add", "demo", "--name", "Demo", "--executable", "/bin/true");
        aloneAdd.Succeeded.Should().BeTrue(aloneAdd.StandardOutput + aloneAdd.StandardError);
        var withoutProvider = (ILibraryProfileRunnerAuthority)alone.Services
            .Find<ILibraryRecipeAuthority>()!;
        var refuse = async () =>
            await withoutProvider.SetProfileRunnerAsync("demo", "default", null, RunnerId);
        await refuse.Should().ThrowAsync<ArgumentException>();
        var unchanged = (await alone.ModuleStore.GetAsync<LocalGame>(
            new EntityRef(LibraryRecipeStore.Kind, "demo")))!.FindProfile("default")!;
        unchanged.RunnerId.Should().BeNull();
        unchanged.Runner.Should().Be("native");
    }

    private static Task<ModuleTestHost> StartAsync(params ILauncherModule[] contributors) =>
        ModuleTestHost.StartAsync(
            new ILauncherModule[] { new LocalLibraryModule() }.Concat(contributors).ToArray());

    private sealed class StubContributionModule(string id, ICompatibilityRuntime runtime)
        : ILauncherModule
    {
        public string Id => id;

        public IReadOnlyList<ModuleCommandGroup> Groups => [];

        public void Configure(IModuleConfiguration builder) =>
            builder.AddPlugin(
                new PluginId($"test.{id}"),
                new StubContributionPlugin(runtime));
    }

    private sealed class StubContributionPlugin(ICompatibilityRuntime runtime) : IPlugin
    {
        public void Configure(IPluginBuilder builder) =>
            builder.Contribute(
                LibraryExtensionPoints.Compatibility,
                runtime,
                new ContributionMeta(Description: "Test compatibility runtime"));

        public Task ActivateAsync(IActivationContext context, CancellationToken ct) =>
            Task.CompletedTask;

        public Task DeactivateAsync(CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class StubCompatibilityRuntime : ICompatibilityRuntime
    {
        internal const string Executable = "/opt/proton/files/bin/proton";
        internal const string WineId = "managed.wine";
        internal const string WineExecutable = "/opt/wine/files/bin/wine";

        private static readonly Dictionary<string, CompatibilityRunner> Runners = new(
            StringComparer.Ordinal)
        {
            [RunnerId] = new(RunnerId, "proton", "9.0", Executable),
            [WineId] = new(WineId, "wine", "9.0", WineExecutable),
        };

        public Task<CompatibilityRunner?> FindRunnerAsync(
            string id,
            CancellationToken ct = default) =>
            Task.FromResult<CompatibilityRunner?>(Runners.GetValueOrDefault(id));
    }
}
