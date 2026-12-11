namespace Re.Module.Library.Runtime;

/// <summary>One overlay write request. The runtime merge keeps core <c>organize</c> and local
/// <c>set</c> on the same clear/merge rules; module-owned input records project into this patch
/// instead of reimplementing it.</summary>
public sealed record LibraryOverlayPatch(
    bool Favorite = false,
    bool NoFavorite = false,
    bool Hidden = false,
    bool NoHidden = false,
    string? SortName = null,
    bool ClearSortName = false,
    string? Categories = null,
    bool ClearCategories = false,
    string? Tags = null,
    bool ClearTags = false,
    string? Notes = null,
    bool ClearNotes = false,
    string? Logo = null,
    bool ClearLogo = false,
    string? Cover = null,
    bool ClearCover = false,
    string? Banner = null,
    bool ClearBanner = false,
    string? Hero = null,
    bool ClearHero = false,
    string? Icon = null,
    bool ClearIcon = false,
    bool ClearArtwork = false)
{
    /// <summary>True when the patch would write a member, so an empty command never creates an
    /// empty overlay row.</summary>
    public bool HasChanges =>
        Favorite || NoFavorite || Hidden || NoHidden
        || SortName is not null || ClearSortName
        || Categories is not null || ClearCategories
        || Tags is not null || ClearTags
        || Notes is not null || ClearNotes
        || Logo is not null || ClearLogo
        || Cover is not null || ClearCover
        || Banner is not null || ClearBanner
        || Hero is not null || ClearHero
        || Icon is not null || ClearIcon
        || ClearArtwork;
}

/// <summary>Which layer owns artwork. The core organizer writes custom artwork to the overlay;
/// a local <c>set</c> edits the recipe, so it clears the touched overlay roles and lets the recipe
/// value show through.</summary>
public enum LibraryOverlayArtworkOwner
{
    Overlay,
    Recipe,
}

/// <summary>The single merge policy for user-adjusted presentation fields. It is pure and lives
/// in the module runtime so the core and local modules cannot drift on clear or artwork rules.</summary>
public static class LibraryOverlayMerge
{
    public static LibraryOverlayEntry Apply(
        LibraryOverlayEntry? current,
        string entryId,
        LibraryOverlayPatch patch,
        LibraryOverlayArtworkOwner artworkOwner,
        DateTimeOffset? updatedAt = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(entryId);
        ArgumentNullException.ThrowIfNull(patch);

        var next = current ?? new LibraryOverlayEntry(entryId);
        return next with
        {
            EntryId = entryId,
            Favorite = patch.NoFavorite
                ? false
                : patch.Favorite
                    ? true
                    : next.Favorite,
            Hidden = patch.NoHidden
                ? false
                : patch.Hidden
                    ? true
                    : next.Hidden,
            SortName = patch.ClearSortName
                ? null
                : patch.SortName is not null
                    ? Optional(patch.SortName)
                    : next.SortName,
            Categories = patch.ClearCategories
                ? null
                : patch.Categories is not null
                    ? ListOrNull(patch.Categories)
                    : next.Categories,
            Tags = patch.ClearTags
                ? null
                : patch.Tags is not null
                    ? ListOrNull(patch.Tags)
                    : next.Tags,
            Notes = patch.ClearNotes
                ? null
                : patch.Notes is not null
                    ? Optional(patch.Notes)
                    : next.Notes,
            Artwork = MergeArtwork(next.Artwork, patch, artworkOwner),
            UpdatedAt = updatedAt ?? DateTimeOffset.UtcNow,
        };
    }

    private static LibraryOverlayArtwork? MergeArtwork(
        LibraryOverlayArtwork? current,
        LibraryOverlayPatch patch,
        LibraryOverlayArtworkOwner owner)
    {
        if (patch.ClearArtwork)
            return owner == LibraryOverlayArtworkOwner.Overlay ? null : current;

        var touched = patch.Logo is not null || patch.ClearLogo
            || patch.Cover is not null || patch.ClearCover
            || patch.Banner is not null || patch.ClearBanner
            || patch.Hero is not null || patch.ClearHero
            || patch.Icon is not null || patch.ClearIcon;
        if (!touched)
            return current;

        var overlayWins = owner == LibraryOverlayArtworkOwner.Overlay;
        var artwork = new LibraryOverlayArtwork(
            Role(current?.Logo, patch.Logo, patch.ClearLogo, overlayWins),
            Role(current?.Cover, patch.Cover, patch.ClearCover, overlayWins),
            Role(current?.Banner, patch.Banner, patch.ClearBanner, overlayWins),
            Role(current?.Hero, patch.Hero, patch.ClearHero, overlayWins),
            Role(current?.Icon, patch.Icon, patch.ClearIcon, overlayWins));
        return artwork.Logo is null && artwork.Cover is null && artwork.Banner is null
            && artwork.Hero is null && artwork.Icon is null
            ? null
            : artwork;
    }

    private static string? Role(
        string? current,
        string? requested,
        bool clear,
        bool overlayWins)
    {
        if (clear)
            return null;
        if (!overlayWins)
            return requested is null ? current : null;
        return requested is null ? current : Optional(requested);
    }

    private static string? Optional(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static IReadOnlyList<string>? ListOrNull(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var items = value
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToArray();
        return items.Length == 0 ? null : items;
    }
}
