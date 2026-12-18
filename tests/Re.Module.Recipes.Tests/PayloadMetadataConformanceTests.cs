using System.Reflection;
using FluentAssertions;
using Re.GameFamilies.Content;
using Re.GameFamilies.Loaders;
using Re.Module.Sdk;
using Re.Module.Testing;
using Re.Platform;
using Re.Platform.Local;
using Re.Product;

namespace Re.Module.Recipes.Tests;

/// <summary>Dynamic recipe commands return typed payloads without payload attributes; every
/// returned payload must still be covered by the registered Recipes context, not reflection.</summary>
public sealed class PayloadMetadataConformanceTests
{
    private static readonly MethodInfo HasGeneratedMetadataMethod =
        typeof(PayloadMetadata).Assembly
            .GetType("Re.Product.PayloadJson", throwOnError: true)!
            .GetMethod(
                "HasGeneratedMetadata",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException("Re.Product.PayloadJson.HasGeneratedMetadata is missing.");

    private static readonly Type[] Payloads =
    [
        typeof(RecipeFeedGenerationPayload),
        typeof(RecipeFeedCheck),
        typeof(RecipeFeedChange),
        typeof(RecipeCatalogPayload),
        typeof(RecipeStatusPayload),
        typeof(RecipeActionPayload),
        typeof(RecipeSearchPayload),
        typeof(RecipeOutdatedPayload),
        typeof(RecipeLoaderVerifyPayload),
        typeof(RecipeOrderPayload),
        typeof(RecipePlanPayload),
        typeof(RecipePlayPayload),
        typeof(RecipeResultPayload),
        typeof(RecipeProfileArchivePayload),
        typeof(RecipePackageResultPayload),
        typeof(RecipeModChangeView),
        typeof(RecipeModRemoveView),
        typeof(RecipeProfileResultView),
        typeof(RecipeValidationView),
        typeof(RecipePackRow[]),
        typeof(RecipeStatusRow[]),
        typeof(RecipeModRow[]),
        typeof(RecipeProfileRow[]),
        typeof(RecipeValidationRow[]),
        typeof(RecipeFeedGeneration[]),
        typeof(List<RecipeStatusRow>),
    ];

    [Fact]
    public async Task EveryRecipePayloadHasRegisteredGeneratedMetadata()
    {
        var root = Path.Combine(
            Path.GetTempPath(), "re-recipes-payload-conformance", Guid.NewGuid().ToString("n"));
        var data = Path.Combine(root, "data");
        var config = Path.Combine(root, "config");
        var cache = Path.Combine(root, "cache");
        Directory.CreateDirectory(data);
        Directory.CreateDirectory(config);
        Directory.CreateDirectory(cache);
        try
        {
            var services = new ModuleServices();
            services.Provide(RecipeTestProviders.Stores(Path.Combine(root, "absent-steam")));
            services.Provide(new ProductPaths(data, config, cache));
            services.Provide(new HttpClient());
            services.Provide<IProcessQuery>(new TestProcessQuery());
            services.Provide(RecipeTestProviders.Families);
            services.Provide(RecipeTestProviders.SourcesWithEmbeddedCatalog);
            await using var host = await ModuleTestHost.StartAsync(
                new RecipesModule(),
                new ModuleTestHostOptions
                {
                    Services = services,
                    Configuration = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["RL_RECIPE_EFFECTS"] = "0",
                        ["RL_STEAM_ROOT"] = Path.Combine(root, "absent-steam"),
                    },
                    Settings = ["RL_RECIPE_EFFECTS", "RL_STEAM_ROOT", "RELIB_STEAM_ROOT"],
                });

            PayloadMetadata.Register(RecipesJsonContext.Default)
                .Should().Be(
                    PayloadMetadataRegistration.AlreadyRegistered,
                    "RecipesModule registration must register RecipesJsonContext once");

            foreach (var payload in Payloads)
                HasGeneratedMetadata(payload).Should().BeTrue(
                    $"registered contexts must cover {payload.FullName}");
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    private static bool HasGeneratedMetadata(Type payload) =>
        (bool)HasGeneratedMetadataMethod.Invoke(null, [payload])!;
}
