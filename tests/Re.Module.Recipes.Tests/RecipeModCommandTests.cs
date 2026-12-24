using FluentAssertions;
using Re.Contracts.Commands;
using Re.GameFamilies.Content;
using Re.GameFamilies.Thunderstore;
using Re.Vocab.Core;

namespace Re.Module.Recipes.Tests;

public sealed class RecipeModCommandTests
{
    [Fact]
    public async Task SearchReturnsPresentableRowsFromTheInjectedClient()
    {
        using var root = new TempRoot();
        using var http = new HttpClient();
        var runtime = RecipeTestRuntime.Create(root.Path, http);
        var pack = RecipeTestRuntime.Pack(runtime);
        var client = new FakeThunderstoreClient().WithSearch(
            new ThunderstorePackageSummary("Author", "Mod", null, 7, null, false, null));
        var source = new RecipeCommandSource(runtime, _ => RecipeTestProviders.Source(client));

        var result = await source.ExecuteAsync(new DynamicCommandInvocation(
            "recipe/recipe.mods.search",
            new Dictionary<string, object?>
            {
                ["id"] = pack.Id,
                ["query"] = "Mod",
                ["limit"] = 5,
                ["allow-network"] = true,
            },
            [],
            false));

        var view = result.Should().BeAssignableTo<RecipeSearchView>().Subject;
        view.Packages.Should().ContainSingle();
        view.Packages[0].Name.Should().Be("Mod");
        string.Join("\n", view.Describe().Select(field => field.Value))
            .Should().Contain("Author/Mod");
    }

    [Fact]
    public async Task ThunderstoreFailuresBecomeStableCommandCodes()
    {
        using var root = new TempRoot();
        using var http = new HttpClient();
        var runtime = RecipeTestRuntime.Create(root.Path, http);
        var pack = RecipeTestRuntime.Pack(runtime);
        var client = new FakeThunderstoreClient
        {
            Failure = new ThunderstoreNetworkException("offline"),
        };
        var source = new RecipeCommandSource(runtime, _ => RecipeTestProviders.Source(client));

        var result = await source.ExecuteAsync(new DynamicCommandInvocation(
            "recipe/recipe.mods.search",
            new Dictionary<string, object?>
            {
                ["id"] = pack.Id,
                ["query"] = "Mod",
                ["allow-network"] = true,
            },
            [],
            false));

        var failure = result.Should().BeAssignableTo<RecipeActionResult>().Subject;
        failure.Succeeded.Should().BeFalse();
        failure.Code.Should().Be(RecipePackageCodes.SourceNetwork);
    }

    [Fact]
    public async Task SearchWithoutNetworkConsentIsRefusedWithAStableCode()
    {
        using var root = new TempRoot();
        using var http = new HttpClient();
        var runtime = RecipeTestRuntime.Create(root.Path, http);
        var pack = RecipeTestRuntime.Pack(runtime);
        var source = new RecipeCommandSource(runtime, _ => RecipeTestProviders.Source(new FakeThunderstoreClient()));

        var result = await source.ExecuteAsync(new DynamicCommandInvocation(
            "recipe/recipe.mods.search",
            new Dictionary<string, object?>
            {
                ["id"] = pack.Id,
                ["query"] = "Mod",
            },
            [],
            false));

        var failure = result.Should().BeAssignableTo<RecipeActionResult>().Subject;
        failure.Succeeded.Should().BeFalse();
        failure.Code.Should().Be(RecipePackageCodes.Consent);
    }

    [Fact]
    public async Task UpdateWritesTheLatestVersionThroughTheProfileJournal()
    {
        using var root = new TempRoot();
        using var http = new HttpClient();
        var runtime = RecipeTestRuntime.Create(root.Path, http);
        var pack = RecipeTestRuntime.Pack(runtime);
        var client = new FakeThunderstoreClient();
        client
            .Add("Author", "Mod", "1.0.0",
                RecipeTestRuntime.Archive(("plugins/mod.dll", "one")))
            .Add("Author", "Mod", "2.0.0",
                RecipeTestRuntime.Archive(("plugins/mod.dll", "two")));
        var service = new RecipePackageService(runtime, _ => RecipeTestProviders.Source(client));
        var apply = await service.ApplyExactAsync(
            pack,
            "shared",
            [new RecipePackagePin("Author", "Mod", "1.0.0", true)],
            replace: true,
            CancellationToken.None);
        apply.Succeeded.Should().BeTrue(apply.Detail);
        RecipeTestRuntime.Activate(runtime, pack, "shared");
        var source = new RecipeCommandSource(runtime, _ => RecipeTestProviders.Source(client));

        var result = await source.ExecuteAsync(new DynamicCommandInvocation(
            "recipe/recipe.mods.update",
            new Dictionary<string, object?>
            {
                ["id"] = pack.Id,
                ["packages"] = "Author/Mod",
                ["all"] = false,
                ["allow-network"] = true,
                ["allow-write"] = true,
                ["yes"] = true,
            },
            [],
            false));

        result.Should().BeAssignableTo<ICommandOutcome>().Which.Succeeded.Should().BeTrue();
        runtime.InspectContext(pack).Profiles.Read("shared").Packages.Single().Version
            .Should().Be("2.0.0");
    }

    [Fact]
    public async Task DisableFlipsTheEnabledFlagAndLeavesTheVersion()
    {
        using var root = new TempRoot();
        using var http = new HttpClient();
        var runtime = RecipeTestRuntime.Create(root.Path, http);
        var pack = RecipeTestRuntime.Pack(runtime);
        var client = new FakeThunderstoreClient().Add(
            "Author", "Mod", "1.0.0",
            RecipeTestRuntime.Archive(("plugins/mod.dll", "one")));
        var service = new RecipePackageService(runtime, _ => RecipeTestProviders.Source(client));
        var apply = await service.ApplyExactAsync(
            pack,
            "shared",
            [new RecipePackagePin("Author", "Mod", "1.0.0", true)],
            replace: true,
            CancellationToken.None);
        apply.Succeeded.Should().BeTrue(apply.Detail);
        var source = new RecipeCommandSource(runtime, _ => RecipeTestProviders.Source(client));

        var result = await source.ExecuteAsync(new DynamicCommandInvocation(
            "recipe/recipe.mods.disable",
            new Dictionary<string, object?>
            {
                ["id"] = pack.Id,
                ["packages"] = "Mod",
                ["force"] = false,
                ["allow-write"] = true,
                ["yes"] = true,
            },
            [],
            false));

        result.Should().BeAssignableTo<ICommandOutcome>().Which.Succeeded.Should().BeTrue();
        var package = runtime.InspectContext(pack).Profiles.Read("shared").Packages.Single();
        package.Enabled.Should().BeFalse();
        package.Version.Should().Be("1.0.0");
    }

    [Fact]
    public async Task ModsOrderUsesDeploymentOrderAndRejectsDependencyInversions()
    {
        using var root = new TempRoot();
        using var http = new HttpClient();
        var runtime = RecipeTestRuntime.Create(root.Path, http);
        var pack = RecipeTestRuntime.Pack(runtime);
        var client = new FakeThunderstoreClient()
            .Add("Author", "Base", "1.0.0",
                RecipeTestRuntime.Archive(("plugins/base.dll", "base")))
            .Add("Author", "Top", "1.0.0",
                RecipeTestRuntime.Archive(("plugins/top.dll", "top")),
                dependencies: "Author/Base@1.0.0");
        var service = new RecipePackageService(runtime, _ => RecipeTestProviders.Source(client));
        (await service.ApplyExactAsync(
            pack,
            "shared",
            [
                new RecipePackagePin("Author", "Base", "1.0.0", true),
                new RecipePackagePin("Author", "Top", "1.0.0", true),
            ],
            replace: true,
            CancellationToken.None)).Succeeded.Should().BeTrue();
        RecipeTestRuntime.Activate(runtime, pack, "shared");
        var source = new RecipeCommandSource(runtime, _ => RecipeTestProviders.Source(client));

        var shown = await source.ExecuteAsync(new DynamicCommandInvocation(
            "recipe/recipe.mods.order",
            new Dictionary<string, object?> { ["id"] = pack.Id },
            [],
            false));
        shown.Should().BeAssignableTo<RecipeOrderView>().Which.Order
            .Select(row => row.Key).Should().Equal("Author/Base", "Author/Top");

        var inverted = await source.ExecuteAsync(new DynamicCommandInvocation(
            "recipe/recipe.mods.order",
            new Dictionary<string, object?>
            {
                ["id"] = pack.Id,
                ["order"] = "Author/Top,Author/Base",
                ["allow-write"] = true,
                ["yes"] = true,
            },
            [],
            false));
        var failure = inverted.Should().BeAssignableTo<RecipeActionResult>().Subject;
        failure.Succeeded.Should().BeFalse();
        failure.Error.Should().Contain("must appear before");

        var written = await source.ExecuteAsync(new DynamicCommandInvocation(
            "recipe/recipe.mods.order",
            new Dictionary<string, object?>
            {
                ["id"] = pack.Id,
                ["order"] = "Author/Base,Author/Top",
                ["allow-write"] = true,
                ["yes"] = true,
            },
            [],
            false));
        written.Should().BeAssignableTo<RecipeOrderView>().Which.Order
            .Select(row => row.Key).Should().Equal("Author/Base", "Author/Top");
        runtime.InspectContext(pack).Profiles.Read("shared").LoadOrder
            .Should().Equal("Author/Base", "Author/Top");
    }

    [Fact]
    public async Task LoaderVerifyReportsAMissingLoaderReadOnly()
    {
        using var root = new TempRoot();
        using var http = new HttpClient();
        var runtime = RecipeTestRuntime.Create(root.Path, http);
        var pack = RecipeTestRuntime.Pack(runtime);
        var source = new RecipeCommandSource(runtime);

        var result = await source.ExecuteAsync(new DynamicCommandInvocation(
            "recipe/recipe.loader.verify",
            new Dictionary<string, object?> { ["id"] = pack.Id },
            [],
            false));

        var view = result.Should().BeAssignableTo<RecipeLoaderVerifyView>().Subject;
        view.Succeeded.Should().BeFalse();
        view.Code.Should().Be(RecipePackageCodes.LoaderNotInstalled);
        view.Next.Should().Contain("--allow-network");
    }

    [Fact]
    public void LoaderRequirementsMustMatchThePackPinnedLoader()
    {
        using var root = new TempRoot();
        using var http = new HttpClient();
        var runtime = RecipeTestRuntime.Create(root.Path, http);
        var pack = RecipeTestRuntime.Pack(runtime);
        var pinned = new PackageDependency(
            $"{pack.Loader.Package.Owner}/{pack.Loader.Package.Name}@{pack.Loader.Package.Version}",
            pack.Loader.Package.Owner,
            pack.Loader.Package.Name,
            pack.Loader.Package.Version);
        var loose = pinned with { Version = null };

        RecipeCommandSource.ValidateLoaderRequirements(pack, [pinned, loose, pinned])
            .Should().BeNull();

        var other = new PackageDependency(
            $"Another/Loader@{pack.Loader.Package.Version}",
            "Another",
            "Loader",
            pack.Loader.Package.Version);
        var refusal = RecipeCommandSource.ValidateLoaderRequirements(pack, [other]);
        refusal.Should().NotBeNull();
        refusal!.Code.Should().Be(RecipePackageCodes.LoaderRequirement);
        refusal.Error.Should().Contain("Another/Loader");
    }

    private sealed class TempRoot : IDisposable
    {
        internal string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "recipes-mod-commands-" + Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            if (Directory.Exists(Path))
                Directory.Delete(Path, recursive: true);
        }
    }
}
