using FluentAssertions;
using Re.Module.Testing;
using Re.Product;

namespace Re.Module.Netplay.Tests;

/// <summary>Every machine payload declared by a Netplay command must come from an explicitly
/// registered source-generated context, not reflection.</summary>
public sealed class PayloadMetadataConformanceTests
{
    [Fact]
    public async Task EveryDeclaredPayloadHasRegisteredGeneratedMetadata()
    {
        await using var host = await ModuleTestHost.StartAsync(new NetplayModule());

        PayloadMetadata.Register(NetplayJsonContext.Default)
            .Should().Be(
                PayloadMetadataRegistration.AlreadyRegistered,
                "NetplayProductPlugin registration must register NetplayJsonContext once");
        ModulePayloadConformance.AssertGenerated(
            typeof(NetplayModule).Assembly,
            inheritAttributes: true);
    }
}
