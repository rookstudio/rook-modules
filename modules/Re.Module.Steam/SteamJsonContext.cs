using System.Text.Json.Serialization;

namespace Re.Module.Steam;

/// <summary>Source-generated JSON metadata for every machine payload this module returns.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(SteamAppView))]
[JsonSerializable(typeof(SteamAppView[]))]
[JsonSerializable(typeof(SteamAppStatus))]
[JsonSerializable(typeof(SteamWorkshopView))]
[JsonSerializable(typeof(SteamWorkshopItemView))]
[JsonSerializable(typeof(SteamWorkshopDownloadView))]
[JsonSerializable(typeof(SteamWorkshopDownloadItemView))]
[JsonSerializable(typeof(SteamDoctorView))]
[JsonSerializable(typeof(SteamActionResult))]
internal sealed partial class SteamJsonContext : JsonSerializerContext;
