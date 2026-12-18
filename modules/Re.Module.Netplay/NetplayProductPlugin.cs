using Re.Abi;
using Re.Module.Sdk;
using Re.Platform;
using Re.Product;

namespace Re.Module.Netplay;

/// <summary>Registers the netplay use cases and the `rl party` command declarations, and owns the
/// party providers this composition contributes. Registration is side-effect free; the providers
/// join the registry only while the plugin is active.</summary>
internal sealed class NetplayProductPlugin(
    IPartyOperations operations,
    PartyInviteRegistry? parties,
    PartySessionStore? sessions,
    TimeProvider time,
    IProcessSessions? processes = null) : IPlugin
{
    internal static readonly PluginId Id = new("re.product.netplay");

    private readonly NetplayPartyJoinService _joiner = new(operations);
    private readonly NetplayPartyInviteSource? _source =
        sessions is null ? null : new NetplayPartyInviteSource(sessions, time, processes);
    private ProviderRegistration<string, IPartyJoinService>? _joinerRegistration;
    private ProviderRegistration<string, IPartyInviteSource>? _sourceRegistration;

    /// <inheritdoc />
    public void Configure(IPluginBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        PayloadMetadata.Register(NetplayJsonContext.Default);
        builder.Export<IPartyOperations>(_ => operations);
        builder.AddPartyCommands();
    }

    /// <inheritdoc />
    public Task ActivateAsync(IActivationContext context, CancellationToken ct)
    {
        if (parties is not null)
        {
            // A re-activation or a stale provider left by an earlier generation must not turn the
            // composition into a duplicate-id error. Remove first so the id always names the live
            // instance.
            parties.RemoveJoiner(_joiner.SourceId);
            _joinerRegistration = parties.AddJoinerWithOwner(_joiner, Id.Value);
            if (_source is not null)
            {
                parties.RemoveSource(_source.SourceId);
                _sourceRegistration = parties.AddSourceWithOwner(_source, Id.Value);
            }
        }
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task DeactivateAsync(CancellationToken ct)
    {
        _joinerRegistration?.Dispose();
        _joinerRegistration = null;
        _sourceRegistration?.Dispose();
        _sourceRegistration = null;
        return Task.CompletedTask;
    }
}
