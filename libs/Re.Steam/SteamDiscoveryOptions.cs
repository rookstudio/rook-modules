namespace Re.Steam;

/// <summary>Inputs to Steam discovery. Every value is explicit so a test can describe a fake
/// machine without touching the real home directory.</summary>
public sealed record SteamDiscoveryOptions(
    string? Root = null,
    string? Home = null,
    string? XdgDataHome = null,
    string? ProgramFiles = null)
{
    /// <summary>Clock governing the short discovery cache lifetime; null uses the system clock.
    /// Tests and callers with an injected clock pass it here so cache expiry follows the same
    /// time source as the module's refresh policy.</summary>
    public TimeProvider? Clock { get; init; }
}
