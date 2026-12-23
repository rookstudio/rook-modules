using Re.Module.Library.Runtime;

namespace Re.Module.Library;

/// <summary>The single overlay write path for the CLI organizer and the catalog surface. Both
/// resolve aliases first, migrate a losing card's overlay into the canonical winner and then
/// remove the alias row so a later clear can never resurrect it.</summary>
internal static class LibraryOverlayOperations
{
    public static async Task UpdateAsync(
        LibraryCatalog catalog,
        LibraryOverlayRepository overlay,
        LibraryEntryView entry,
        LibraryOverlayPatch patch,
        CancellationToken ct)
    {
        var aliasIds = catalog.AliasedEntryIds(entry.GameId);
        IReadOnlyDictionary<string, LibraryOverlayEntry>? existing =
            aliasIds.Count == 0 ? null : await overlay.ListAsync(ct).ConfigureAwait(false);
        await overlay.UpdateAsync(
            entry.GameId,
            current =>
            {
                var aliasOverlays = aliasIds.Count == 0
                    ? Enumerable.Empty<LibraryOverlayEntry>()
                    : aliasIds
                        .Select(id => existing is not null
                            && existing.TryGetValue(id, out var value) ? value : null)
                        .Where(value => value is not null)
                        .Select(value => value!);
                var seed = LibraryCatalog.MergeOverlays(current, aliasOverlays);
                return LibraryOverlayMerge.Apply(
                    seed,
                    entry.GameId,
                    patch,
                    LibraryOverlayArtworkOwner.Overlay);
            },
            ct).ConfigureAwait(false);
        foreach (var aliasId in aliasIds)
            await overlay.DeleteAsync(aliasId, ct).ConfigureAwait(false);
        catalog.Invalidate();
    }
}
