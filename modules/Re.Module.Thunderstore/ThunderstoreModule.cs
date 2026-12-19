using Re.GameFamilies.Content;
using Re.Module.Sdk;
using Re.Product;

[assembly: LauncherModuleContract(ModuleContract.Version)]

namespace Re.Module.Thunderstore;

/// <summary>Publishes the first-party Thunderstore package source. Recipes selects a pack's
/// <c>source.kind</c> through this registry and never names the implementation.</summary>
public sealed class ThunderstoreModule : ILauncherModule
{
    /// <inheritdoc />
    public string Id => "thunderstore";

    /// <inheritdoc />
    public IReadOnlyList<ModuleCommandGroup> Groups => [];

    /// <inheritdoc />
    public void Configure(IModuleConfiguration builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.Provide(PackageSourceRegistry.FromProviders(
            Id,
            new ThunderstorePackageSourceProvider()));
    }
}
