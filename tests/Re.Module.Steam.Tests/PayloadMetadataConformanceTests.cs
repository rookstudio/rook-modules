using System.Reflection;
using FluentAssertions;
using Re.Abi;
using Re.Module.Testing;
using Re.Product;

namespace Re.Module.Steam.Tests;

/// <summary>Every machine payload declared by a Steam command must come from an explicitly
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
        var payloads = typeof(SteamModule).Assembly.GetTypes()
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
