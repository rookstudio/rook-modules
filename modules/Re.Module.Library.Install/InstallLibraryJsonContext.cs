using System.Text.Json.Serialization;

namespace Re.Module.Library.Install;

/// <summary>Source-generated JSON metadata for every machine payload this module returns.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(LibraryInstallPlan))]
[JsonSerializable(typeof(InstallPlanStage))]
[JsonSerializable(typeof(InstallSource))]
[JsonSerializable(typeof(LibraryInstallResult))]
[JsonSerializable(typeof(LibraryInstallStatus))]
[JsonSerializable(typeof(LibraryInstallVerification))]
[JsonSerializable(typeof(LibraryInstallVerificationIssue))]
[JsonSerializable(typeof(LibraryInstallUninstallResult))]
internal sealed partial class InstallLibraryJsonContext : JsonSerializerContext;
