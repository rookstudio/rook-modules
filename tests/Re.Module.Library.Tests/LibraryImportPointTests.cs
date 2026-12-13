using System.Text.Json;
using FluentAssertions;
using Re.Abi;
using Re.Module.Library.Import;
using Re.Module.Library.Local;
using Re.Module.Sdk;
using Re.Module.Testing;
using Re.Product;

namespace Re.Module.Library.Tests;

/// <summary>The import surface is an extension point: built-ins come from the owner and an extra
/// scanner reaches the same command and authority without a production hook.</summary>
public sealed class LibraryImportPointTests
{
    [Fact]
    public async Task ComposingImportModuleExposesEveryBuiltInSource()
    {
        await using var host = await StartAsync(
            new LocalLibraryModule(), new ImportLibraryModule());

        var point = host.Host.ExtensionPoint<ILibraryImportSource>(LibraryExtensionPoints.Import);

        point.Status.Should().Be(ExtensionPointStatus.Ready);
        point.Contributions.Should().HaveCount(9);
        point.Contributions.Select(contribution => contribution.Value.Id).Should().BeEquivalentTo(
        [
            "lutris",
            "steam",
            "steam-apps",
            "heroic",
            "gog",
            "epic",
            "bottles",
            "retroarch",
            "rook",
        ]);
    }

    [Fact]
    public async Task ExtraProviderIsDiscoverableAndImportsThroughTheAuthority()
    {
        var root = Path.Combine(
            Path.GetTempPath(), "re-library-tests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(root);
        var executable = Path.Combine(root, "rogue.sh");
        File.WriteAllText(executable, "#!/bin/sh\n");
        var game = new LocalGame(
            "rogue-game",
            "Rogue Game",
            Profiles:
            [
                new LocalLaunchProfile("default", "Default", executable, IsDefault: true),
            ]);
        var extra = new ExtraImportSource("rogue", game);

        await using var host = await StartAsync(
            new LocalLibraryModule(),
            new ImportLibraryModule(),
            new ExtraImportModule(extra));

        var point = host.Host.ExtensionPoint<ILibraryImportSource>(LibraryExtensionPoints.Import);
        point.Contributions.Select(contribution => contribution.Value.Id).Should().Contain("rogue");

        var imported = await host.RunAsync(
            "--json", "library", "import", "--from", "rogue", "--yes");
        imported.Succeeded.Should().BeTrue(imported.StandardOutput + imported.StandardError);
        var payload = Payload(imported.StandardOutput);
        payload.GetProperty("imported").GetInt32().Should().Be(1);
        payload.GetProperty("entries")[0].GetProperty("id").GetString().Should()
            .Be("rogue-game");

        var status = await host.RunAsync("--json", "library", "status", "rogue-game");
        status.Succeeded.Should().BeTrue(status.StandardOutput + status.StandardError);
        Payload(status.StandardOutput).GetProperty("name").GetString().Should().Be("Rogue Game");
    }

    private static async Task<ModuleTestHost> StartAsync(params ILauncherModule[] modules) =>
        await ModuleTestHost.StartAsync(new CompositeModule(modules));

    private static JsonElement Payload(string output)
    {
        using var document = JsonDocument.Parse(output.Trim());
        return document.RootElement.GetProperty("data").GetProperty("payload").Clone();
    }

    private sealed class CompositeModule(params ILauncherModule[] modules) : ILauncherModule
    {
        public string Id => "library.tests.import-point";

        public IReadOnlyList<ModuleCommandGroup> Groups =>
            modules.SelectMany(module => module.Groups).ToArray();

        public void Register(IModuleBuilder builder)
        {
            foreach (var module in modules)
                module.Register(builder);
        }
    }

    private sealed class ExtraImportModule(ILibraryImportSource source) : ILauncherModule
    {
        public string Id => "library.tests.import-extra";

        public IReadOnlyList<ModuleCommandGroup> Groups => [];

        public void Register(IModuleBuilder builder) =>
            builder.AddPlugin(
                new PluginId("re.product.library.import.extra"), new ExtraImportPlugin(source));
    }

    private sealed class ExtraImportPlugin(ILibraryImportSource source) : IPlugin
    {
        public void Configure(IPluginBuilder builder) =>
            builder.Contribute(
                LibraryExtensionPoints.Import, source, new ContributionMeta(50));

        public Task ActivateAsync(IActivationContext context, CancellationToken ct) =>
            Task.CompletedTask;

        public Task DeactivateAsync(CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class ExtraImportSource(string id, LocalGame game) : ILibraryImportSource
    {
        public string Id { get; } = id;

        public bool IsSupportedOnCurrentHost => true;

        public IReadOnlyList<LibraryImportCandidate> Discover(LibraryImportRequest request) =>
            [new LibraryImportCandidate(game, "Extra provider")];
    }
}
