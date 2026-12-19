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

        public Task<CompatibilityRunner?> FindRunnerAsync(
            string id,
            CancellationToken ct = default) =>
            Task.FromResult<CompatibilityRunner?>(
                string.Equals(id, RunnerId, StringComparison.Ordinal)
                    ? new CompatibilityRunner(RunnerId, "proton", "9.0", Executable)
                    : null);
    }
}
