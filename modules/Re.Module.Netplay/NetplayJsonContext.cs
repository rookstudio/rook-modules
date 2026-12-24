using System.Text.Json.Serialization;

namespace Re.Module.Netplay;

/// <summary>Source-generated JSON metadata for every machine payload this module returns.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(NetplayHostView))]
[JsonSerializable(typeof(NetplayJoinView))]
[JsonSerializable(typeof(NetplayLeaveView))]
[JsonSerializable(typeof(NetplayPeerActionView))]
[JsonSerializable(typeof(NetplaySessionsView))]
[JsonSerializable(typeof(NetplaySessionView))]
[JsonSerializable(typeof(NetplayPeerView))]
[JsonSerializable(typeof(NetplayInvitePreviewOutput))]
[JsonSerializable(typeof(NetplayJoinOutput))]
[JsonSerializable(typeof(NetplaySessionExchangeRow[]))]
[JsonSerializable(typeof(NetplayGameExchangeRow[]))]
internal sealed partial class NetplayJsonContext : JsonSerializerContext;
