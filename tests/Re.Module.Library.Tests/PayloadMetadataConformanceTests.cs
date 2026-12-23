using System.Reflection;
using System.Text.Json.Serialization;
using FluentAssertions;
using Re.Module.Library.Install;
using Re.Module.Library.Local;
using Re.Module.Library.Metadata;
using Re.Module.Proton;
using Re.Module.Proton.Compatibility;
using Re.Module.Sdk;
using Re.Module.Testing;
using Re.Product;

namespace Re.Module.Library.Tests;

/// <summary>Library and compatibility modules must register their source-generated contexts and
/// must not redeclare the host-shared payload roots.</summary>
public sealed class PayloadMetadataConformanceTests
{
    private static readonly Type[] SharedPayloads =
    [
        typeof(LibraryExport),
        typeof(LibraryImportEntry),
        typeof(LibraryImportResult),
        typeof(LocalGameActionResult),
        typeof(LocalGameStatus),
        typeof(PrefixToolResult),
    ];

    [Fact]
    public async Task EveryDeclaredPayloadHasRegisteredGeneratedMetadataWithoutSharedDuplicates()
    {
        await using var host = await ModuleTestHost.StartAsync(
            new ILauncherModule[]
            {
                new LibraryModule(),
                new LocalLibraryModule(),
                new ProtonCompatibilityModule(),
                new InstallLibraryModule(),
                new MetadataLibraryModule(),
            });

        var modules = new (string AssemblyName, Type ContextType, JsonSerializerContext Context)[]
        {
            ("Re.Module.Library", typeof(LibraryJsonContext), LibraryJsonContext.Default),
            ("Re.Module.Library.Local", typeof(LocalLibraryJsonContext), LocalLibraryJsonContext.Default),
            ("Re.Module.Library.Install", typeof(InstallLibraryJsonContext), InstallLibraryJsonContext.Default),
            ("Re.Module.Library.Metadata", typeof(MetadataLibraryJsonContext), MetadataLibraryJsonContext.Default),
            ("Re.Module.Proton", typeof(ProtonJsonContext), ProtonJsonContext.Default),
        };

        foreach (var (assemblyName, contextType, context) in modules)
        {
            PayloadMetadata.Register(context).Should().Be(
                PayloadMetadataRegistration.AlreadyRegistered,
                $"{assemblyName} registration must register {contextType.Name} once");
            ModulePayloadConformance.AssertGenerated(
                Assembly.Load(assemblyName),
                inheritAttributes: true);
            foreach (var shared in SharedPayloads)
            {
                HasContextMetadata(context, shared).Should().BeFalse(
                    $"{assemblyName} must not redeclare host-shared payload {shared.FullName}");
            }
        }

        foreach (var shared in SharedPayloads)
            ModulePayloadConformance.AssertGenerated(
                shared,
                $"the host shared context must own {shared.FullName}");
    }

    private static bool HasContextMetadata(JsonSerializerContext context, Type payload)
    {
        try
        {
            return context.GetTypeInfo(payload) is not null;
        }
        catch (NotSupportedException)
        {
            return false;
        }
    }
}
