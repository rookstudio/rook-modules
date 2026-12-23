using FluentAssertions;
using Re.Module.Testing;
using Re.Product;

namespace Re.Module.Steam.Tests;

/// <summary>Every machine payload declared by a Steam command must come from an explicitly
/// registered source-generated context, not reflection.</summary>
public sealed class PayloadMetadataConformanceTests
{
    [Fact]
    public async Task EveryDeclaredPayloadHasRegisteredGeneratedMetadata()
    {
        var root = Path.Combine(
            Path.GetTempPath(), "re-steam-payload-conformance", Guid.NewGuid().ToString("n"));
        await using var host = await ModuleTestHost.StartAsync(
            new SteamModule(),
            new ModuleTestHostOptions
            {
                Configuration = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["RL_STEAM_ROOT"] = Path.Combine(root, "absent-steam"),
                    ["RL_STEAM_HOME"] = root,
                },
                Settings = ["RL_STEAM_ROOT", "RELIB_STEAM_ROOT", "RL_STEAM_HOME"],
            });

        PayloadMetadata.Register(SteamJsonContext.Default)
            .Should().Be(
                PayloadMetadataRegistration.AlreadyRegistered,
                "SteamProductPlugin registration must register SteamJsonContext once");
        ModulePayloadConformance.AssertGenerated(
            typeof(SteamModule).Assembly,
            inheritAttributes: true);
    }
}
