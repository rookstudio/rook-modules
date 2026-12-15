using Re.Module.Thunderstore;
using FluentAssertions;
using Re.Contracts.Commands;
using Re.Module.Sdk;
using Re.Platform.Local;
using Re.Vocab.Core;

namespace Re.Module.Recipes.Tests;

public sealed class RecipeCommandSourceTests
{
    [Fact]
    public async Task CommandsAreAdmittedWithPositionsAndConsentEffects()
    {
        var source = new RecipeCommandSource(null!);

        var commands = await source.GetCommandsAsync();

        commands.Select(command => command.Id.Value).Should().Contain(
            "recipe/recipe.loader.install",
            "recipe/recipe.play",
            "recipe/recipe.profiles.export",
            "recipe/recipe.profiles.import",
            "recipe/recipe.status");
        var install = commands.Single(command => command.Id.Value == "recipe/recipe.loader.install");
        install.Params.Where(parameter => parameter.Kind == ParamKind.Argument)
            .Select(parameter => parameter.Position).Should().Equal(0);
        install.Params.Single(parameter => parameter.Name == "allow-network")
            .Effect.Should().Be(ParamEffect.Network);
        install.Params.Single(parameter => parameter.Name == "allow-write")
            .Effect.Should().Be(ParamEffect.Write);
        commands.Single(command => command.Id.Value == "recipe/recipe.profiles.import")
            .Params.Single(parameter => parameter.Name == "yes")
            .Effect.Should().Be(ParamEffect.Write);
    }

    [Fact]
    public async Task ModLifecycleAndLoaderVerifyDeclareEffectsAndCompletion()
    {
        var source = new RecipeCommandSource(null!);
        var commands = await source.GetCommandsAsync();

        var ids = commands.Select(command => command.Id.Value).ToArray();
        ids.Should().Contain(
            "recipe/recipe.mods.plan",
            "recipe/recipe.mods.search",
            "recipe/recipe.mods.outdated",
            "recipe/recipe.mods.update",
            "recipe/recipe.mods.enable",
            "recipe/recipe.mods.disable",
            "recipe/recipe.loader.verify");

        ids.Should().Contain(
            "recipe/recipe.packs.generations",
            "recipe/recipe.packs.check",
            "recipe/recipe.packs.update",
            "recipe/recipe.packs.rollback");
        var feedUpdate = commands.Single(
            command => command.Id.Value == "recipe/recipe.packs.update");
        feedUpdate.Params.Single(parameter => parameter.Name == "allow-network")
            .Effect.Should().Be(ParamEffect.Network);
        feedUpdate.Params.Single(parameter => parameter.Name == "allow-write")
            .Effect.Should().Be(ParamEffect.Write);
        feedUpdate.Params.Single(parameter => parameter.Name == "yes")
            .Effect.Should().Be(ParamEffect.Write);
        commands.Single(command => command.Id.Value == "recipe/recipe.packs.check")
            .Params.Single(parameter => parameter.Name == "allow-network")
            .Effect.Should().Be(ParamEffect.Network);

        var plan = commands.Single(command => command.Id.Value == "recipe/recipe.mods.plan");
        plan.Params.Single(parameter => parameter.Name == "allow-network")
            .Effect.Should().Be(ParamEffect.Network);
        plan.Params.Should().NotContain(parameter => parameter.Effect == ParamEffect.Write);

        var search = commands.Single(command => command.Id.Value == "recipe/recipe.mods.search");
        search.Params.Single(parameter => parameter.Name == "allow-network")
            .Effect.Should().Be(ParamEffect.Network);
        search.Params.Single(parameter => parameter.Name == "limit").WireType
            .Should().Be(WireType.Int32);
        search.Params.Single(parameter => parameter.Name == "id")
            .CompleterTypeName.Should().NotBeNullOrEmpty();

        var outdated = commands.Single(
            command => command.Id.Value == "recipe/recipe.mods.outdated");
        outdated.Params.Single(parameter => parameter.Name == "allow-network")
            .Effect.Should().Be(ParamEffect.Network);
        outdated.Params.Should().NotContain(parameter => parameter.Effect == ParamEffect.Write);

        var update = commands.Single(command => command.Id.Value == "recipe/recipe.mods.update");
        update.Params.Single(parameter => parameter.Name == "allow-network")
            .Effect.Should().Be(ParamEffect.Network);
        update.Params.Single(parameter => parameter.Name == "allow-write")
            .Effect.Should().Be(ParamEffect.Write);
        update.Params.Single(parameter => parameter.Name == "yes")
            .Effect.Should().Be(ParamEffect.Write);
        update.Params.Single(parameter => parameter.Name == "packages")
            .Required.Should().BeFalse();

        foreach (var id in new[]
        {
            "recipe/recipe.mods.enable",
            "recipe/recipe.mods.disable",
        })
        {
            var command = commands.Single(candidate => candidate.Id.Value == id);
            command.Params.Single(parameter => parameter.Name == "allow-write")
                .Effect.Should().Be(ParamEffect.Write);
            command.Params.Single(parameter => parameter.Name == "force")
                .Effect.Should().Be(ParamEffect.Write);
            command.Params.Single(parameter => parameter.Name == "packages")
                .Required.Should().BeTrue();
        }

        var verify = commands.Single(command => command.Id.Value == "recipe/recipe.loader.verify");
        verify.Params.Should().ContainSingle(parameter => parameter.Name == "id");
        verify.Params.Should().OnlyContain(parameter => parameter.Effect == ParamEffect.None);
    }

    [Fact]
    public async Task ProfileAndModCommandsDeclareTheirRecoveryFlags()
    {
        var source = new RecipeCommandSource(null!);
        var commands = await source.GetCommandsAsync();

        commands.Single(command => command.Id.Value == "recipe/recipe.profiles.use")
            .Params.Should().Contain(parameter => parameter.Name == "adopt");
        commands.Single(command => command.Id.Value == "recipe/recipe.mods.remove")
            .Params.Should().Contain(parameter => parameter.Name == "force");
    }

    [Fact]
    public async Task PackAndProfileArgumentsDeclareCompletionMetadata()
    {
        var source = new RecipeCommandSource(null!);
        var commands = await source.GetCommandsAsync();

        source.CommandRoot.Should().Be("recipe");
        foreach (var command in commands.Where(command => command.Params.Any(
            parameter => parameter.Name == "id")))
        {
            command.Params.Single(parameter => parameter.Name == "id")
                .CompleterTypeName.Should().NotBeNullOrEmpty();
        }

        var use = commands.Single(command => command.Id.Value == "recipe/recipe.profiles.use");
        use.Params.Single(parameter => parameter.Name == "name")
            .Dependencies.Should().Equal("id");
    }

    [Fact]
    public async Task PlayCommandAcceptsAnArgumentTail()
    {
        var source = new RecipeCommandSource(null!);
        var commands = await source.GetCommandsAsync();

        var play = commands.Single(command => command.Id.Value == "recipe/recipe.play");
        play.Params.Single(parameter => parameter.Name == "args")
            .Kind.Should().Be(ParamKind.Option);
        play.Params.Single(parameter => parameter.Name == "allow-launch")
            .Effect.Should().Be(ParamEffect.Process);
    }

    [Fact]
    public async Task CompleteAsyncAnswersPackIds()
    {
        var catalog = PackCatalog.LoadEmbedded(typeof(RecipesModule).Assembly, RecipeTestProviders.Vocabulary);
        using var http = new HttpClient();
        var runtime = new RecipeRuntime(
            new ProductPaths("data", "config", "cache"),
            new ModuleOptions(false, null, new Dictionary<string, string>()),
            catalog,
            RecipeTestProviders.WithCatalog(
                ThunderstorePackageSourceProvider.LoadEmbeddedCatalog()),
            http,
            processes: null,
            allowEffects: false,
            stores: RecipeTestProviders.Stores());
        var source = new RecipeCommandSource(runtime);

        var candidates = await source.CompleteAsync(new DynamicCompletionRequest(
            "recipe/recipe.status",
            "id",
            new CompletionRequest("", new Dictionary<string, object?>(), Config: null)));

        candidates.Select(candidate => candidate.Value).Should().Contain(["repo", "valheim"]);
    }

    [Fact]
    public async Task ProfileConfirmationFlagsDeclareTheirEffect()
    {
        var source = new RecipeCommandSource(null!);
        var commands = await source.GetCommandsAsync();

        commands.Single(command => command.Id.Value == "recipe/recipe.profiles.create")
            .Params.Single(parameter => parameter.Name == "yes")
            .Effect.Should().Be(ParamEffect.Write);
        commands.Single(command => command.Id.Value == "recipe/recipe.profiles.use")
            .Params.Single(parameter => parameter.Name == "yes")
            .Effect.Should().Be(ParamEffect.Write);
        commands.Single(command => command.Id.Value == "recipe/recipe.profiles.delete")
            .Params.Single(parameter => parameter.Name == "yes")
            .Effect.Should().Be(ParamEffect.Delete);
    }

    [Fact]
    public void PreviewIsASuccessfulOutcome()
    {
        var view = new RecipePlayView(
            false, "preview", "steam -applaunch 1", null, "rl recipe play repo --allow-launch", null);

        view.Succeeded.Should().BeTrue();
    }

    [Fact]
    public async Task UnknownCommandIsAFailedOutcome()
    {
        var source = new RecipeCommandSource(null!);

        var result = await source.ExecuteAsync(new DynamicCommandInvocation(
            "recipe/recipe.nope", new Dictionary<string, object?>(), [], false));

        result.Should().BeAssignableTo<ICommandOutcome>()
            .Which.Succeeded.Should().BeFalse();
    }
}
