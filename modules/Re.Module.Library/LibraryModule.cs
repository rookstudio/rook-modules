using Re.Abi;
using Re.Application.Launching;
using Re.Kernel.Contracts;
using Re.Module.Sdk;
using Re.Platform;
using Re.Product;

[assembly: LauncherModuleContract(ModuleContract.Version)]

namespace Re.Module.Library;

/// <summary>The unified library surface: one read model over every platform game contribution,
/// the user-owned overlay and launch routing. It stores no recipe and starts no process; a local
/// recipe is contributed by <c>library.local</c> and launched through the shared workflow.</summary>
public sealed class LibraryModule : ILauncherModule
{
    /// <inheritdoc />
    public string Id => "library";

    /// <inheritdoc />
    public IReadOnlyList<ModuleCommandGroup> Groups =>
    [
        new("library", "Browse, organize and play the unified game library", 35),
    ];

    /// <inheritdoc />
    public void Register(IModuleBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var store = builder.Services.Require<IStore>();
        var overlay = new LibraryOverlayRepository(store);
        var registry = builder.Services.Find<IGameStatusRegistry>();
        var playStats = builder.Services.Find<IPlayStats>();
        var catalog = new LibraryCatalog(registry, overlay, playStats, store);
        var launchWorkflow = builder.Services.Find<LaunchWorkflow>();
        var managedProcesses = builder.Services.Find<IManagedProcessHost>();
        builder.AddPlugin(
            LibraryProductPlugin.Id,
            new LibraryProductPlugin(new LibraryOperations(
                catalog, overlay, launchWorkflow, playStats, managedProcesses)));
    }
}
