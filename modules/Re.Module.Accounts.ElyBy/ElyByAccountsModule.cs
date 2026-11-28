using System.Net.Http;
using Re.Accounts;
using Re.Accounts.ElyBy;
using Re.Module.Sdk;

[assembly: LauncherModuleContract(ModuleContract.Version)]

namespace Re.Module.Accounts.ElyBy;

/// <summary>Optional Ely.by provider module. Its absence changes no offline or Microsoft behavior;
/// it only removes the Ely.by sign-in path and its capability advertisements.</summary>
public sealed class ElyByAccountsModule : ILauncherModule
{
    /// <inheritdoc />
    public string Id => "accounts.elyby";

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
        var configuredClientId = options.Setting("RELIB_ELYBY_CLIENT_ID");
        var clientId = string.IsNullOrWhiteSpace(configuredClientId)
            ? "relauncher2"
            : configuredClientId;
        registry.Register(new ElyByAccountProvider(http, clientId));
    }
}
