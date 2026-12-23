using System.Runtime.CompilerServices;
using Re.Abi;

namespace Re.Module.Library;

/// <summary>Stable collection error codes shared by the CLI and the catalog surface.</summary>
public static class LibraryCollectionErrors
{
    /// <summary>A collection name, member or edit field is invalid.</summary>
    public const string Invalid = "library.collection-invalid";

    /// <summary>The named collection does not exist.</summary>
    public const string NotFound = "library.collection-not-found";

    /// <summary>A collection with that name already exists.</summary>
    public const string Conflict = "library.collection-exists";

    /// <summary>A destructive collection action needs explicit confirmation.</summary>
    public const string Confirmation = "library.collection-confirmation";
}

/// <summary>One named, ordered user collection of canonical library entry ids. Empty
/// collections are durable rows; unknown/missing game keys are preserved verbatim.</summary>
public sealed record LibraryCollectionRecord(string Name, IReadOnlyList<string> Members);

/// <summary>The single durable collections document stored beside the overlay in the product
/// store. Version advances only when a mutation actually changes the document.</summary>
public sealed record LibraryCollectionsDocument(
    IReadOnlyList<LibraryCollectionRecord> Collections,
    long Version = 1);

/// <summary>A typed collection refusal that both CLI commands and the module surface map.</summary>
public sealed class LibraryCollectionException(string code, string message) : Exception(message)
{
    /// <summary>The stable machine-readable refusal code.</summary>
    public string Code { get; } = code;
}

/// <summary>Durable storage for user collections in the shared product store. One document keeps
/// create, rename, delete, membership and import atomic across processes on an atomic store.</summary>
internal sealed class LibraryCollectionRepository(IStore store)
{
    /// <summary>The store kind for named collections. It is distinct from overlays and snapshots.</summary>
    public const string Kind = "library.collections";

    internal const string DocumentId = "state";

    private static readonly ConditionalWeakTable<IStore, SemaphoreSlim> Gates = new();

    private readonly IStoreAtomic? _atomic = store as IStoreAtomic;
    private readonly SemaphoreSlim _writeGate =
        Gates.GetValue(store, _ => new SemaphoreSlim(1, 1));

    public async Task<IReadOnlyList<LibraryCollectionRecord>> ListAsync(
        CancellationToken ct = default)
    {
        var document = await store
            .GetAsync<LibraryCollectionsDocument>(Entity, ct)
            .ConfigureAwait(false);
        return document?.Collections ?? [];
    }

    /// <summary>Applies one mutation. The mutation reports whether it changed the document, so
    /// an idempotent write leaves both the stored version and the store untouched.</summary>
    public async Task<IReadOnlyList<LibraryCollectionRecord>> UpdateAsync(
        Func<IReadOnlyList<LibraryCollectionRecord>, CollectionMutation> mutate,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(mutate);
        if (_atomic is not null)
        {
            try
            {
                return await UpdateAtomicAsync(mutate, ct).ConfigureAwait(false);
            }
            catch (CollectionNoChangeException noChange)
            {
                return noChange.Collections;
            }
        }

        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var document = await store
                .GetAsync<LibraryCollectionsDocument>(Entity, ct)
                .ConfigureAwait(false);
            var next = mutate(document?.Collections ?? []);
            if (!next.Changed)
                return next.Collections;
            await store
                .SetAsync(
                    Entity,
                    new LibraryCollectionsDocument(next.Collections, (document?.Version ?? 0) + 1),
                    ct)
                .ConfigureAwait(false);
            return next.Collections;
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private async Task<IReadOnlyList<LibraryCollectionRecord>> UpdateAtomicAsync(
        Func<IReadOnlyList<LibraryCollectionRecord>, CollectionMutation> mutate,
        CancellationToken ct)
    {
        var atomic = _atomic!;
        // Short-circuit a no-op against the current document before opening a write
        // transaction. A changed mutation is recomputed atomically below.
        var current = await ListAsync(ct).ConfigureAwait(false);
        var probe = mutate(current);
        if (!probe.Changed)
            return probe.Collections;

        for (var attempt = 0; attempt < 4; attempt++)
        {
            var document = await store
                .GetAsync<LibraryCollectionsDocument>(Entity, ct)
                .ConfigureAwait(false);
            if (document is null)
            {
                var initial = mutate([]);
                if (!initial.Changed)
                    return initial.Collections;
                var added = await atomic
                    .TryAddAsync(
                        Entity,
                        new LibraryCollectionsDocument(initial.Collections, 1),
                        ct)
                    .ConfigureAwait(false);
                if (added.Written)
                    return initial.Collections;
                if (added.Status != StoreWriteStatus.AlreadyExists)
                {
                    throw new InvalidOperationException(
                        $"Collection document insert failed with status {added.Status}.");
                }

                continue;
            }

            CollectionMutation? applied = null;
            var updated = await atomic
                .UpdateAsync<LibraryCollectionsDocument>(
                    Entity,
                    stored =>
                    {
                        var next = mutate(stored.Collections);
                        applied = next;
                        if (!next.Changed)
                            throw new CollectionNoChangeException(next.Collections);
                        return new LibraryCollectionsDocument(
                            next.Collections, stored.Version + 1);
                    },
                    ct)
                .ConfigureAwait(false);
            if (updated.Written)
                return applied!.Collections;
            if (updated.Status != StoreWriteStatus.Missing)
            {
                throw new InvalidOperationException(
                    $"Collection document update failed with status {updated.Status}.");
            }
        }

        throw new InvalidOperationException(
            "The collection document changed repeatedly during the update.");
    }

    private static EntityRef Entity => new(Kind, DocumentId);
}

/// <summary>Aborts an atomic update transaction without writing when a concurrent writer
/// already made the requested mutation a no-op.</summary>
internal sealed class CollectionNoChangeException(
    IReadOnlyList<LibraryCollectionRecord> collections) : Exception
{
    public IReadOnlyList<LibraryCollectionRecord> Collections { get; } = collections;
}

/// <summary>The result of a collection mutation: the resulting list and whether it differs from
/// the input in any stored field or order.</summary>
internal sealed record CollectionMutation(
    IReadOnlyList<LibraryCollectionRecord> Collections,
    bool Changed);

/// <summary>Collection validation and canonical membership resolution shared by CLI and surface.</summary>
internal static class LibraryCollectionRules
{
    public const int MaxNameLength = 128;

    public static string ValidateName(string? raw, string field = "Collection name")
    {
        if (string.IsNullOrWhiteSpace(raw))
            throw new LibraryCollectionException(
                LibraryCollectionErrors.Invalid, $"{field} must not be empty.");
        var name = raw.Trim();
        if (name.Length > MaxNameLength)
        {
            throw new LibraryCollectionException(
                LibraryCollectionErrors.Invalid,
                $"{field} must be at most {MaxNameLength} characters.");
        }
        if (name.Any(char.IsControl))
        {
            throw new LibraryCollectionException(
                LibraryCollectionErrors.Invalid,
                $"{field} must not contain control characters.");
        }
        return name;
    }

    /// <summary>Validates one library entry / member token with the same closed alphabet the
    /// host surface contract accepts, so CLI input can never poison a catalog surface.</summary>
    public static string ValidateToken(string? raw, string field = "Item id")
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            throw new LibraryCollectionException(
                LibraryCollectionErrors.Invalid, $"{field} must not be empty.");
        }

        var token = raw.Trim();
        if (token.Length > 512
            || token.Contains("..", StringComparison.Ordinal)
            || !char.IsAsciiLetterOrDigit(token[0])
            || token[^1] is ':' or '.')
        {
            throw new LibraryCollectionException(
                LibraryCollectionErrors.Invalid, $"{field} '{token}' is not a safe id.");
        }

        foreach (var character in token)
        {
            if (!char.IsAsciiLetterOrDigit(character)
                && character is not ('_' or '-' or ':' or '.'))
            {
                throw new LibraryCollectionException(
                    LibraryCollectionErrors.Invalid,
                    $"{field} '{token}' is not a safe id.");
            }
        }

        return token;
    }

    public static int IndexOf(IReadOnlyList<LibraryCollectionRecord> collections, string name)
    {
        for (var index = 0; index < collections.Count; index++)
        {
            if (collections[index].Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                return index;
        }
        return -1;
    }

    public static bool SameRecords(
        IReadOnlyList<LibraryCollectionRecord> left,
        IReadOnlyList<LibraryCollectionRecord> right)
    {
        if (left.Count != right.Count)
            return false;
        for (var index = 0; index < left.Count; index++)
        {
            var a = left[index];
            var b = right[index];
            if (!a.Name.Equals(b.Name, StringComparison.Ordinal))
                return false;
            if (a.Members.Count != b.Members.Count)
                return false;
            for (var member = 0; member < a.Members.Count; member++)
            {
                if (!a.Members[member].Equals(b.Members[member], StringComparison.Ordinal))
                    return false;
            }
        }
        return true;
    }

    public static IReadOnlyList<string> Dedupe(IEnumerable<string> values)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var value in values)
        {
            if (seen.Add(value))
                result.Add(value);
        }
        return result;
    }
}
