using System.Text.Json.Serialization;

namespace Re.Module.Dev;

/// <summary>Source-generated JSON metadata for every developer view payload this module returns.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(DevProfileView))]
[JsonSerializable(typeof(DevEnvironmentView))]
[JsonSerializable(typeof(DevDoctorView))]
[JsonSerializable(typeof(DevLogsView))]
[JsonSerializable(typeof(DevLogSession))]
[JsonSerializable(typeof(DevInspectView))]
[JsonSerializable(typeof(DevCompatView))]
[JsonSerializable(typeof(DevCompatCheck))]
[JsonSerializable(typeof(DevDiffView))]
[JsonSerializable(typeof(DevDiffField))]
[JsonSerializable(typeof(DevDiffSide))]
[JsonSerializable(typeof(DevVerifyView))]
[JsonSerializable(typeof(DevRunView))]
[JsonSerializable(typeof(DevScenarioView))]
[JsonSerializable(typeof(DevScenarioStep))]
[JsonSerializable(typeof(DevTestView))]
[JsonSerializable(typeof(DevAuditView))]
[JsonSerializable(typeof(DevAuditCheck))]
[JsonSerializable(typeof(DevWatchView))]
[JsonSerializable(typeof(DevWatchRun))]
[JsonSerializable(typeof(DevBenchView))]
[JsonSerializable(typeof(DevBenchStageView))]
[JsonSerializable(typeof(DevGuiView))]
[JsonSerializable(typeof(DevFixtureView))]
[JsonSerializable(typeof(DevFixtureListView))]
[JsonSerializable(typeof(DevRegistryView))]
[JsonSerializable(typeof(DevRegistryAddView))]
[JsonSerializable(typeof(DevRegistryRemoveView))]
internal sealed partial class DevJsonContext : JsonSerializerContext;
