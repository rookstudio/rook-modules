using Re.Abi;

namespace Re.Module.Proton.Compatibility;

/// <summary>Durable managed-component records. The extracted tree is owned by this module; the
/// record is written only after the archive has been verified and unpacked.</summary>
internal sealed class ManagedComponentRepository(IStore store)
{
    internal const string Kind = "library.component";

    private readonly IStoreAtomic? _atomic = store as IStoreAtomic;
    private readonly SemaphoreSlim _writeGate = new(1, 1);

    public async Task<IReadOnlyList<ManagedComponent>> ListAsync(
        CancellationToken ct = default)
    {
        var components = new List<ManagedComponent>();
        await foreach (var (entity, component) in store.QueryAsync<ManagedComponent>(ct)
            .ConfigureAwait(false))
        {
            if (entity.Kind == Kind)
                components.Add(component);
        }

        return components
            .OrderBy(component => component.Kind, StringComparer.Ordinal)
            .ThenBy(component => component.Id, StringComparer.Ordinal)
            .ToArray();
    }

    public Task<ManagedComponent?> GetAsync(string id, CancellationToken ct = default) =>
        store.GetAsync<ManagedComponent>(Entity(id), ct);

    public async Task<bool> TryAddAsync(
        ManagedComponent component,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(component);
        if (_atomic is not null)
            return (await _atomic.TryAddAsync(
                Entity(component.Id), component, ct).ConfigureAwait(false)).Written;

        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (await store.GetAsync<ManagedComponent>(Entity(component.Id), ct)
                .ConfigureAwait(false) is not null)
                return false;
            await store.SetAsync(Entity(component.Id), component, ct).ConfigureAwait(false);
            return true;
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public Task SaveAsync(ManagedComponent component, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(component);
        return WriteAsync(
            () => store.SetAsync(Entity(component.Id), component, ct), ct);
    }

    public Task<bool> DeleteAsync(string id, CancellationToken ct = default) =>
        WriteAsync(() => store.DeleteAsync<ManagedComponent>(Entity(id), ct), ct);

    private async Task<T> WriteAsync<T>(Func<Task<T>> write, CancellationToken ct)
    {
        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await write().ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private async Task WriteAsync(Func<Task> write, CancellationToken ct)
    {
        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await write().ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private static EntityRef Entity(string id) => new(Kind, id);
}
