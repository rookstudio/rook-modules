using Re.Abi;
using Re.Module.Sdk;

namespace Re.Module.Netplay;

/// <summary>Registers the netplay use cases and the `rl party` command declarations, and owns the
/// party providers this composition contributes. Registration is side-effect free; the providers
/// join the registry only while the plugin is active.</summary>
internal sealed class NetplayProductPlugin(
    IPartyOperations operations,
    PartyInviteRegistry? parties,
    PartySessionStore? sessions,
    TimeProvider time) : IPlugin
{
    internal static readonly PluginId Id = new("re.product.netplay");

    private readonly NetplayPartyJoinService _joiner = new(operations);
    private readonly NetplayPartyInviteSource? _source =
        sessions is null ? null : new NetplayPartyInviteSource(sessions, time);

    /// <inheritdoc />
    public void Configure(IPluginBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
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
            parties.AddJoiner(_joiner);
            if (_source is not null)
            {
                parties.RemoveSource(_source.SourceId);
                parties.AddSource(_source);
            }
        }
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task DeactivateAsync(CancellationToken ct)
    {
        if (parties is not null)
        {
            parties.RemoveJoiner(_joiner.SourceId);
            if (_source is not null)
                parties.RemoveSource(_source.SourceId);
        }
        return Task.CompletedTask;
    }
}
