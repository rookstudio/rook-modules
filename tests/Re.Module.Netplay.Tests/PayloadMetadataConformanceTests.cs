using System.Reflection;
using FluentAssertions;
using Re.Abi;
using Re.Module.Testing;
using Re.Product;

namespace Re.Module.Netplay.Tests;

/// <summary>Every machine payload declared by a Netplay command must come from an explicitly
/// registered source-generated context, not reflection.</summary>
public sealed class PayloadMetadataConformanceTests
{
    private static readonly MethodInfo HasGeneratedMetadataMethod =
        typeof(PayloadMetadata).Assembly
            .GetType("Re.Product.PayloadJson", throwOnError: true)!
            .GetMethod(
                "HasGeneratedMetadata",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException("Re.Product.PayloadJson.HasGeneratedMetadata is missing.");

    [Fact]
    public async Task EveryDeclaredPayloadHasRegisteredGeneratedMetadata()
    {
        await using var host = await ModuleTestHost.StartAsync(new NetplayModule());

        PayloadMetadata.Register(NetplayJsonContext.Default)
            .Should().Be(
                PayloadMetadataRegistration.AlreadyRegistered,
                "NetplayProductPlugin registration must register NetplayJsonContext once");
        var payloads = typeof(NetplayModule).Assembly.GetTypes()
            .SelectMany(type => type.GetCustomAttributes<PayloadAttribute>(inherit: true))
            .Select(attribute => attribute.PayloadType)
            .Distinct()
            .ToArray();
        payloads.Should().NotBeEmpty();

        foreach (var payload in payloads)
            HasGeneratedMetadata(payload).Should().BeTrue(
                $"registered contexts must cover {payload.FullName}");
    }

    private static bool HasGeneratedMetadata(Type payload) =>
        (bool)HasGeneratedMetadataMethod.Invoke(null, [payload])!;
}
