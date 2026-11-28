using System.Net.Http;
using Re.Accounts;
using Re.Accounts.Microsoft;
using Re.Module.Sdk;

[assembly: LauncherModuleContract(ModuleContract.Version)]

namespace Re.Module.Accounts.Microsoft;

/// <summary>Optional Microsoft/Xbox provider module. Without it the account surface still works
/// for offline identities and any provider that does not require Microsoft services.</summary>
public sealed class MicrosoftAccountsModule : ILauncherModule
{
    /// <inheritdoc />
    public string Id => "accounts.microsoft";

    /// <inheritdoc />
    public IReadOnlyList<ModuleCommandGroup> Groups => [];

    /// <inheritdoc />
    public void Register(IModuleBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var services = builder.Services;
        var registry = services.Require<AccountProviderRegistry>();
        var http = services.Require<HttpClient>();
        var options = services.Require<ModuleOptions>();
        var configuredClientId = options.Setting("RELIB_MICROSOFT_CLIENT_ID");
        var clientId = string.IsNullOrWhiteSpace(configuredClientId)
            ? "6da3e803-e7d0-4b38-bc0b-e452d542fe46"
            : configuredClientId;
        registry.Register(new MicrosoftAccountProvider(http, clientId));
    }
}
