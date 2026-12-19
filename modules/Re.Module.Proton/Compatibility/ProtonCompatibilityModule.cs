using Re.Abi;
using Re.Module.Sdk;
using Re.Product;

[assembly: LauncherModuleContract(ModuleContract.Version)]

namespace Re.Module.Proton.Compatibility;

/// <summary>The compatibility part of the Proton module. It owns managed Wine/Proton runners,
/// DXVK/VKD3D components and prefix tools; it requires <c>library.local</c> for the
/// <see cref="ILibraryRecipeAuthority"/> and contributes the narrow
/// <see cref="ICompatibilityRuntime"/> runtime to the point that module owns. The host entry point
/// is <c>ProtonModule</c>; this class stays public so tests can inspect the merged surface in
/// isolation.</summary>
public sealed class ProtonCompatibilityModule : ILauncherModule
{
    /// <inheritdoc />
    public string Id => "proton.compat";

    /// <inheritdoc />
    public IReadOnlyList<ModuleCommandGroup> Groups =>
    [
        new("library", "Manage Wine/Proton runners and prefix components", 35),
    ];

    /// <inheritdoc />
    public void Configure(IModuleConfiguration builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var store = builder.Services.Require<IStore>();
        var repository = builder.Services.Require<ILibraryRecipeAuthority>();
        var managedRunners = new ManagedRunnerRepository(store);
        var managedComponents = new ManagedComponentRepository(store);
        var options = builder.Services.Require<ModuleOptions>();
        var operations = new CompatibilityOperations(
            repository, managedRunners, managedComponents, options);

        builder.AddPlugin(
            ProtonCompatibilityPlugin.Id,
            new ProtonCompatibilityPlugin(operations));
        builder.AddDoctorProbe(new CompatibilityDoctorProbe(repository, options));
    }
}
