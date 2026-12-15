namespace Re.Steam;

/// <summary>The provider-owned external identity tokens a Steam integration publishes. A surface
/// renders the token and never infers a store from an identity value.</summary>
public static class SteamIdentity
{
    /// <summary>The external identity kind for a Steam app id.</summary>
    public const string AppKind = "steam-app";
}
