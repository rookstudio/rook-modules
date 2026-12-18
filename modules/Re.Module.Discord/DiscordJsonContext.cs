using System.Text.Json.Serialization;
using Re.Product.Api;

namespace Re.Module.Discord;

/// <summary>Source-generated JSON metadata for every machine payload this module returns.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(DiscordStatusView))]
[JsonSerializable(typeof(DiscordSettingsView))]
[JsonSerializable(typeof(DiscordGameModeView))]
[JsonSerializable(typeof(DiscordGamesView))]
[JsonSerializable(typeof(NextAction))]
internal sealed partial class DiscordJsonContext : JsonSerializerContext;
