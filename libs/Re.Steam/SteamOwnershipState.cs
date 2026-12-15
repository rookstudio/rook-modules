namespace Re.Steam;

/// <summary>Whether local state can prove that the signed-in Steam account owns an app. Local
/// manifests describe installation, not licenses or family sharing, so the launcher reports unknown
/// instead of inferring ownership from a directory.</summary>
public sealed record SteamOwnershipState(bool Known, bool Owned, string Detail)
{
    /// <summary>The only answer local Steam files support without a Web API credential.</summary>
    public static SteamOwnershipState Unknown { get; } = new(
        false,
        false,
        "Steam's local files do not prove app ownership; a launch refusal is authoritative.");
}
