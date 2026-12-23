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
        PayloadMetadata.Register(ProtonJsonContext.Default);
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
    public void Configure(IModuleConfiguration builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var options = builder.Services.Require<ModuleOptions>();
        var state = new ProtonStateStore(options);
        var steam = new Lazy<SteamEnvironment?>(
            () => ModuleEnvironment.Steam(options),
            LazyThreadSafetyMode.ExecutionAndPublication);
        var catalog = new Lazy<ProtonCatalog>(
            () => new ProtonCatalog(options),
            LazyThreadSafetyMode.ExecutionAndPublication);
        var toolsRoot = new Lazy<string>(
            () =>
            {
                var configured = options.Setting("RL_PROTON_TOOLS");
                return !string.IsNullOrWhiteSpace(configured)
                    ? Path.GetFullPath(configured)
                    : ProtonPaths.ToolsRoot(options, steam.Value);
            },
            LazyThreadSafetyMode.ExecutionAndPublication);
        var discovery = new ProtonDiscovery(
            () => steam.Value,
            () => toolsRoot.Value,
            () => state.Read(),
            () => catalog.Value);
        var installer = new ProtonInstaller(options, () => toolsRoot.Value);
        var mapping = new ProtonMappingService(() => steam.Value, discovery);
        var launchOptions = new ProtonLaunchOptionsService(() => steam.Value);
        var operations = new ProtonOperations(
            options,
            () => steam.Value,
            discovery,
            () => catalog.Value,
            installer,
            state,
            mapping,
            launchOptions);
        var store = builder.Services.Find<IStore>();
        var repository = builder.Services.Find<ILibraryRecipeAuthority>();
        var runners = store is not null && repository is not null
            ? new RookRunnerSurface(store, repository, options)
            : null;
        var surfaceRegistry = builder.Services.Find<IModuleSurfaceRegistry>();
        if (surfaceRegistry is not null)
            surfaceRegistry.Register(new ProtonSurfaceProvider(
                discovery, () => catalog.Value, operations, runners));
        builder.AddPlugin(ProtonProductPlugin.Id, new ProtonProductPlugin(operations));
        builder.AddDoctorProbe(new ProtonDoctorProbe(
            () => steam.Value, discovery, () => catalog.Value, state));

        // Compatibility is one product surface: managed Wine/Proton runners, DXVK/VKD3D and
        // prefix tools register from the same module that owns Steam's Proton mappings. The
        // recipe authority is supplied by the bundled library.local module; a standalone test
        // composition without it still gets the Proton surface.
        if (store is not null && repository is not null)
        {
            new ProtonCompatibilityModule().Configure(builder);
        }
    }
}
