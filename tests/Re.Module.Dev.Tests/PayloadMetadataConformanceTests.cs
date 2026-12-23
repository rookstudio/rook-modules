using FluentAssertions;
using Re.Module.Testing;
using Re.Product;

namespace Re.Module.Dev.Tests;

/// <summary>Every machine payload declared by a Dev command must come from an explicitly
/// registered source-generated context, not reflection.</summary>
public sealed class PayloadMetadataConformanceTests
{
    [Fact]
    public async Task EveryDeclaredPayloadHasRegisteredGeneratedMetadata()
    {
        await using var host = await ModuleTestHost.StartAsync(new DevModule());

        PayloadMetadata.Register(DevJsonContext.Default)
            .Should().Be(
                PayloadMetadataRegistration.AlreadyRegistered,
                "DevModule registration must register DevJsonContext once");
        ModulePayloadConformance.AssertGenerated(
            typeof(DevModule).Assembly,
            inheritAttributes: true);
    }
}
