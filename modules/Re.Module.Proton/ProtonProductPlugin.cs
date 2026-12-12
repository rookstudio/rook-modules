using Re.Abi;
using Re.Module.Sdk;
using Re.Product;
using Re.Steam;

namespace Re.Module.Proton;

/// <summary>Registers the Proton command surface and doctor probe. No game name enters shared
/// code: Steam app ids are resolved from the local manifests at command time.</summary>
internal sealed class ProtonProductPlugin(ProtonOperations operations) : IPlugin
{
    internal static readonly PluginId Id = new("re.product.proton");

    public void Configure(IPluginBuilder builder)
    {
        builder.Export<IProtonOperations>(_ => operations);
        builder.AddProtonCommands();
    }

    public Task ActivateAsync(IActivationContext context, CancellationToken ct) =>
        Task.CompletedTask;

    public Task DeactivateAsync(CancellationToken ct) => Task.CompletedTask;
}

/// <summary>The Proton module's entry point.</summary>
public sealed class ProtonModule : ILauncherModule
{
    /// <inheritdoc />
    public string Id => "proton";

    /// <inheritdoc />
    public IReadOnlyList<ModuleCommandGroup> Groups =>
    [
        new("proton", "Manage Proton compatibility tools", 31),
    ];

    /// <inheritdoc />
    public void Register(IModuleBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var options = builder.Services.Require<ModuleOptions>();
        var steam = ModuleEnvironment.Steam(options);
        var catalog = new ProtonCatalog(options);
        var state = new ProtonStateStore(options);
        var toolsRoot = ProtonPaths.ToolsRoot(options, steam);
        var discovery = new ProtonDiscovery(steam, toolsRoot, state.Read(), catalog);
        var installer = new ProtonInstaller(options, toolsRoot);
        var mapping = new ProtonMappingService(steam, discovery);
        var operations = new ProtonOperations(
            steam, discovery, catalog, installer, state, mapping);
        builder.AddPlugin(ProtonProductPlugin.Id, new ProtonProductPlugin(operations));
        builder.AddDoctorProbe(new ProtonDoctorProbe(steam, discovery, catalog, state));
    }
}
