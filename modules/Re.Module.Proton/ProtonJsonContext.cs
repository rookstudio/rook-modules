using System.Text.Json.Serialization;
using Re.Module.Proton.Compatibility;

namespace Re.Module.Proton;

/// <summary>Source-generated JSON metadata for every machine payload this module returns.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(ProtonCatalogEntry))]
[JsonSerializable(typeof(ProtonCatalogView))]
[JsonSerializable(typeof(ProtonToolView))]
[JsonSerializable(typeof(ProtonToolsView))]
[JsonSerializable(typeof(ProtonManagedTool))]
[JsonSerializable(typeof(ProtonManagedState))]
[JsonSerializable(typeof(ProtonGameView))]
[JsonSerializable(typeof(ProtonGamesView))]
[JsonSerializable(typeof(ProtonMappingResult))]
[JsonSerializable(typeof(ProtonMappingBatchView))]
[JsonSerializable(typeof(ProtonLaunchOptionsResult))]
[JsonSerializable(typeof(ProtonLaunchOptionToken))]
[JsonSerializable(typeof(ProtonLaunchOptionsBatchView))]
[JsonSerializable(typeof(ProtonCatalogRefreshResult))]
[JsonSerializable(typeof(ProtonCatalogResetResult))]
[JsonSerializable(typeof(ProtonCacheCleanResult))]
[JsonSerializable(typeof(ProtonActionResult))]
[JsonSerializable(typeof(ProtonUpdateView))]
[JsonSerializable(typeof(LibraryRunnerList))]
[JsonSerializable(typeof(DiscoveredRunner))]
[JsonSerializable(typeof(RunnerCatalog))]
[JsonSerializable(typeof(RunnerCatalogEntry))]
[JsonSerializable(typeof(RunnerUpdateResult))]
[JsonSerializable(typeof(RunnerUpdateEntry))]
[JsonSerializable(typeof(ManagedRunner))]
[JsonSerializable(typeof(ManagedRunnerList))]
[JsonSerializable(typeof(ManagedRunnerActionResult))]
[JsonSerializable(typeof(ComponentCatalog))]
[JsonSerializable(typeof(ComponentCatalogEntry))]
[JsonSerializable(typeof(ComponentView))]
[JsonSerializable(typeof(ComponentListResult))]
[JsonSerializable(typeof(ManagedComponentFile))]
[JsonSerializable(typeof(ManagedComponent))]
[JsonSerializable(typeof(ManagedComponentActionResult))]
[JsonSerializable(typeof(PrefixComponentView))]
[JsonSerializable(typeof(PrefixComponentStatus))]
internal sealed partial class ProtonJsonContext : JsonSerializerContext;
