using Re.Abi;

namespace Re.Module.Proton.Compatibility;

/// <summary>Durable managed-runner records in the shared product store. The archive and its
/// extracted tree are owned by this module; the record is written only after extraction succeeds.</summary>
internal sealed class ManagedRunnerRepository(IStore store)
{
    internal const string Kind = "library.runner";

    private readonly IStoreAtomic? _atomic = store as IStoreAtomic;
    private readonly SemaphoreSlim _writeGate = new(1, 1);

    public async Task<IReadOnlyList<ManagedRunner>> ListAsync(CancellationToken ct = default)
    {
        var runners = new List<ManagedRunner>();
        await foreach (var (entity, runner) in store.QueryAsync<ManagedRunner>(ct)
            .ConfigureAwait(false))
        {
            if (entity.Kind == Kind)
                runners.Add(runner);
        }

        return runners
            .OrderBy(runner => runner.Id, StringComparer.Ordinal)
            .ToArray();
    }

    public Task<ManagedRunner?> GetAsync(string id, CancellationToken ct = default) =>
        store.GetAsync<ManagedRunner>(Entity(id), ct);

    public async Task<bool> TryAddAsync(ManagedRunner runner, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(runner);
        if (_atomic is not null)
            return (await _atomic.TryAddAsync(Entity(runner.Id), runner, ct).ConfigureAwait(false))
                .Written;

        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (await store.GetAsync<ManagedRunner>(Entity(runner.Id), ct).ConfigureAwait(false)
                is not null)
                return false;
            await store.SetAsync(Entity(runner.Id), runner, ct).ConfigureAwait(false);
            return true;
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public Task<bool> DeleteAsync(string id, CancellationToken ct = default) =>
        WriteAsync(() => store.DeleteAsync<ManagedRunner>(Entity(id), ct), ct);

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

    private static EntityRef Entity(string id) => new(Kind, id);
}
