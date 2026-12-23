using Re.Module.Library.Runtime;
using Re.Product;

namespace Re.Module.Library;

/// <summary>User collections and favorites shared by the CLI and the catalog surface. Collections
/// live in the product store; favorites and artwork share the existing library overlay.</summary>
internal sealed class LibraryCollectionsService(
    LibraryCatalog catalog,
    LibraryOverlayRepository overlay,
    LibraryCollectionRepository repository)
{
    public Task<IReadOnlyList<LibraryCollectionRecord>> ListAsync(CancellationToken ct = default) =>
        repository.ListAsync(ct);

    public Task<IReadOnlyList<LibraryCollectionRecord>> CreateAsync(
        string? name,
        CancellationToken ct = default)
    {
        var valid = LibraryCollectionRules.ValidateName(name);
        return repository.UpdateAsync(collections =>
        {
            if (LibraryCollectionRules.IndexOf(collections, valid) >= 0)
            {
                throw new LibraryCollectionException(
                    LibraryCollectionErrors.Conflict,
                    $"A collection named '{valid}' already exists.");
            }

            var next = new List<LibraryCollectionRecord>(collections.Count + 1);
            next.AddRange(collections);
            next.Add(new LibraryCollectionRecord(valid, []));
            return new CollectionMutation(next, true);
        }, ct);
    }

    public Task<IReadOnlyList<LibraryCollectionRecord>> RenameAsync(
        string? name,
        string? newName,
        CancellationToken ct = default)
    {
        var oldValid = LibraryCollectionRules.ValidateName(name);
        var newValid = LibraryCollectionRules.ValidateName(newName, "New collection name");
        return repository.UpdateAsync(collections =>
        {
            var position = LibraryCollectionRules.IndexOf(collections, oldValid);
            if (position < 0)
            {
                throw new LibraryCollectionException(
                    LibraryCollectionErrors.NotFound,
                    $"No library collection matches '{oldValid}'.");
            }

            var duplicate = LibraryCollectionRules.IndexOf(collections, newValid);
            if (duplicate >= 0 && duplicate != position)
            {
                throw new LibraryCollectionException(
                    LibraryCollectionErrors.Conflict,
                    $"A collection named '{newValid}' already exists.");
            }

            if (collections[position].Name.Equals(newValid, StringComparison.Ordinal))
                return new CollectionMutation(collections, false);

            var next = new List<LibraryCollectionRecord>(collections.Count);
            for (var index = 0; index < collections.Count; index++)
            {
                var record = collections[index];
                next.Add(index == position
                    ? record with { Name = newValid }
                    : record);
            }
            return new CollectionMutation(next, true);
        }, ct);
    }

    public Task<IReadOnlyList<LibraryCollectionRecord>> DeleteAsync(
        string? name,
        CancellationToken ct = default)
    {
        var valid = LibraryCollectionRules.ValidateName(name);
        return repository.UpdateAsync(collections =>
        {
            var position = LibraryCollectionRules.IndexOf(collections, valid);
            if (position < 0)
            {
                throw new LibraryCollectionException(
                    LibraryCollectionErrors.NotFound,
                    $"No library collection matches '{valid}'.");
            }

            var next = new List<LibraryCollectionRecord>(collections.Count - 1);
            for (var index = 0; index < collections.Count; index++)
            {
                if (index != position)
                    next.Add(collections[index]);
            }
            return new CollectionMutation(next, true);
        }, ct);
    }

    public async Task<IReadOnlyList<LibraryCollectionRecord>> SetMemberAsync(
        string? name,
        string? itemId,
        bool member,
        CancellationToken ct = default)
    {
        var validName = LibraryCollectionRules.ValidateName(name);
        var token = LibraryCollectionRules.ValidateToken(itemId);
        var index = await catalog.IndexAsync(refresh: true, ct).ConfigureAwait(false);
        var canonical = index.CanonicalId(token);
        if (canonical is null && member)
        {
            throw new LibraryCollectionException(
                LibraryCollectionErrors.Invalid,
                $"No library entry matches '{token}'.");
        }

        return await repository.UpdateAsync(collections =>
        {
            var position = LibraryCollectionRules.IndexOf(collections, validName);
            if (position < 0)
            {
                throw new LibraryCollectionException(
                    LibraryCollectionErrors.NotFound,
                    $"No library collection matches '{validName}'.");
            }

            var record = collections[position];
            string? resolvedTarget = canonical;
            if (resolvedTarget is null)
            {
                var rawPresent = record.Members.Any(existing =>
                    existing.Equals(token, StringComparison.Ordinal));
                if (!rawPresent)
                {
                    throw new LibraryCollectionException(
                        LibraryCollectionErrors.Invalid,
                        $"No library entry matches '{token}'.");
                }
                resolvedTarget = token;
            }
            var target = resolvedTarget!;

            var nextMembers = new List<string>(record.Members.Count + 1);
            var found = false;
            foreach (var existing in record.Members)
            {
                var resolved = index.CanonicalId(existing) ?? existing;
                if (resolved.Equals(target, StringComparison.Ordinal)
                    || existing.Equals(token, StringComparison.Ordinal))
                {
                    found = true;
                    if (!member)
                        continue;
                }
                nextMembers.Add(existing);
            }

            if (member && !found)
                nextMembers.Add(target);

            var unchanged = LibraryCollectionRules.SameRecords(
                [record],
                [record with { Members = nextMembers }]);
            if (unchanged)
                return new CollectionMutation(collections, false);

            var next = new List<LibraryCollectionRecord>(collections.Count);
            for (var indexPosition = 0; indexPosition < collections.Count; indexPosition++)
            {
                next.Add(indexPosition == position
                    ? record with { Members = nextMembers }
                    : collections[indexPosition]);
            }
            return new CollectionMutation(next, true);
        }, ct).ConfigureAwait(false);
    }

    public async Task SetFavoriteAsync(
        string? itemId,
        bool favorite,
        CancellationToken ct = default)
    {
        var token = LibraryCollectionRules.ValidateToken(itemId, "Favorite item id");
        var index = await catalog.IndexAsync(refresh: true, ct).ConfigureAwait(false);
        var entry = index.Find(token);
        if (entry is null)
        {
            throw new LibraryCollectionException(
                LibraryCollectionErrors.Invalid,
                $"No library entry matches '{token}'.");
        }

        var aliasIds = catalog.AliasedEntryIds(entry.GameId);
        if (entry.Favorite == favorite && aliasIds.Count == 0)
            return;

        await LibraryOverlayOperations.UpdateAsync(
            catalog,
            overlay,
            entry,
            new LibraryOverlayPatch(Favorite: favorite, NoFavorite: !favorite),
            ct).ConfigureAwait(false);
    }

    /// <summary>Merges legacy favorites and named collections additively. Every input is
    /// validated and resolved before the first write; existing data, order and missing game keys
    /// are preserved, and replaying the same import is a no-op.</summary>
    public async Task ImportAsync(
        IReadOnlyList<string>? favorites,
        IReadOnlyList<SurfaceCollection>? collections,
        CancellationToken ct = default)
    {
        var index = await catalog.IndexAsync(refresh: true, ct).ConfigureAwait(false);

        var favoriteEntries = new List<LibraryEntryView>();
        var unknownFavorites = new List<string>();
        if (favorites is not null)
        {
            var seenEntries = new HashSet<string>(StringComparer.Ordinal);
            var seenUnknown = new HashSet<string>(StringComparer.Ordinal);
            foreach (var raw in favorites)
            {
                var token = LibraryCollectionRules.ValidateToken(raw, "Favorite id");
                var entry = index.Find(token);
                if (entry is not null)
                {
                    if (seenEntries.Add(entry.GameId))
                        favoriteEntries.Add(entry);
                }
                else if (seenUnknown.Add(token))
                {
                    unknownFavorites.Add(token);
                }
            }
        }

        var importedCollections = new List<(string Name, IReadOnlyList<string> Members)>();
        if (collections is not null)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var collection in collections)
            {
                if (collection is null)
                {
                    throw new LibraryCollectionException(
                        LibraryCollectionErrors.Invalid,
                        "Imported collections must not contain null entries.");
                }

                var name = LibraryCollectionRules.ValidateName(collection.Name);
                if (!names.Add(name))
                {
                    throw new LibraryCollectionException(
                        LibraryCollectionErrors.Invalid,
                        $"Imported collection name '{name}' appears more than once.");
                }

                if (collection.Members is null)
                {
                    throw new LibraryCollectionException(
                        LibraryCollectionErrors.Invalid,
                        $"Collection '{name}' must carry a member list.");
                }

                var members = new List<string>();
                var seenMembers = new HashSet<string>(StringComparer.Ordinal);
                foreach (var raw in collection.Members)
                {
                    var rawToken = LibraryCollectionRules.ValidateToken(
                        raw, $"Member id in collection '{name}'");
                    var canonical = index.CanonicalOrMissing(rawToken);
                    if (seenMembers.Add(canonical))
                        members.Add(canonical);
                }

                importedCollections.Add((name, members));
            }
        }

        // Every input is valid and canonicalized. Apply favorites through the same overlay path
        // as the CLI, then merge collections without dropping prior members or collections.
        foreach (var entry in favoriteEntries)
        {
            var aliases = catalog.AliasedEntryIds(entry.GameId);
            if (entry.Favorite && aliases.Count == 0)
                continue;
            await LibraryOverlayOperations.UpdateAsync(
                catalog,
                overlay,
                entry,
                new LibraryOverlayPatch(Favorite: true),
                ct).ConfigureAwait(false);
        }

        foreach (var token in unknownFavorites)
        {
            var current = await overlay.GetAsync(token, ct).ConfigureAwait(false);
            if (current?.Favorite == true)
                continue;
            await overlay.UpdateAsync(
                token,
                existing => LibraryOverlayMerge.Apply(
                    existing,
                    token,
                    new LibraryOverlayPatch(Favorite: true),
                    LibraryOverlayArtworkOwner.Overlay),
                ct).ConfigureAwait(false);
            catalog.Invalidate();
        }

        if (importedCollections.Count == 0)
            return;

        await repository.UpdateAsync(current =>
        {
            var next = new List<LibraryCollectionRecord>(current.Count + importedCollections.Count);
            next.AddRange(current);
            var changed = false;
            foreach (var imported in importedCollections)
            {
                var position = LibraryCollectionRules.IndexOf(next, imported.Name);
                if (position < 0)
                {
                    next.Add(new LibraryCollectionRecord(imported.Name, imported.Members));
                    changed = true;
                    continue;
                }

                var record = next[position];
                var merged = new List<string>(record.Members.Count + imported.Members.Count);
                merged.AddRange(record.Members);
                var known = new HashSet<string>(StringComparer.Ordinal);
                foreach (var existing in record.Members)
                    known.Add(index.CanonicalOrMissing(existing));
                foreach (var member in imported.Members)
                {
                    if (known.Add(member))
                        merged.Add(member);
                }

                if (merged.Count != record.Members.Count)
                {
                    next[position] = record with { Members = merged };
                    changed = true;
                }
            }

            return new CollectionMutation(next, changed);
        }, ct).ConfigureAwait(false);
    }
}
