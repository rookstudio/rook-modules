using FluentAssertions;
using Re.Module.Testing;
using Re.Product;

namespace Re.Module.Discord.Tests;

/// <summary>Every machine payload declared by a Discord command must come from an explicitly
/// registered source-generated context, not reflection.</summary>
public sealed class PayloadMetadataConformanceTests
{
    [Fact]
    public async Task EveryDeclaredPayloadHasRegisteredGeneratedMetadata()
    {
        await using var host = await ModuleTestHost.StartAsync(new DiscordModule());

        PayloadMetadata.Register(DiscordJsonContext.Default)
            .Should().Be(
                PayloadMetadataRegistration.AlreadyRegistered,
                "DiscordProductPlugin registration must register DiscordJsonContext once");
        ModulePayloadConformance.AssertGenerated(
            typeof(DiscordModule).Assembly,
            inheritAttributes: true);
    }
}
