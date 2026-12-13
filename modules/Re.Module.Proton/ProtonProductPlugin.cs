using Re.Abi;
using Re.Module.Proton.Compatibility;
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
        new("library", "Manage Wine/Proton runners and prefix components", 35),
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
        var launchOptions = new ProtonLaunchOptionsService(steam);
        var operations = new ProtonOperations(
            options, steam, discovery, catalog, installer, state, mapping, launchOptions);
        builder.AddPlugin(ProtonProductPlugin.Id, new ProtonProductPlugin(operations));
        builder.AddDoctorProbe(new ProtonDoctorProbe(steam, discovery, catalog, state));

        // Compatibility is one product surface: managed Wine/Proton runners, DXVK/VKD3D and
        // prefix tools register from the same module that owns Steam's Proton mappings. The
        // recipe authority is supplied by the bundled library.local module; a standalone test
        // composition without it still gets the Proton surface.
        if (builder.Services.Find<IStore>() is not null
            && builder.Services.Find<ILibraryRecipeAuthority>() is not null)
        {
            new ProtonCompatibilityModule().Register(builder);
        }
    }
}
