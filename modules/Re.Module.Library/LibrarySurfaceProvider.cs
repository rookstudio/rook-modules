using Re.Module.Library.Runtime;
using Re.Product;
using Re.Vocab.Core;

namespace Re.Module.Library;

/// <summary>The real library catalog surface: games, canonical aliases, overlay favorites and
/// artwork roles, and durable named collections. It owns no layout and executes nothing.</summary>
internal sealed class LibrarySurfaceProvider(
    LibraryCatalog catalog,
    LibraryOverlayRepository overlay,
    LibraryCollectionsService collections) : IModuleSurfaceProvider
{
    public const string SurfaceId = "library.catalog";

    public async Task<ModuleSurface> ReadAsync(CancellationToken ct = default)
    {
        // A dynamic provider can change its games without changing the registry revision.
        // The first surface read after a write must not reuse the CLI's short-lived list.
        var index = await catalog.IndexAsync(refresh: true, ct).ConfigureAwait(false);
        var overlays = await overlay.ListAsync(ct).ConfigureAwait(false);
        var rawCollections = await collections.ListAsync(ct).ConfigureAwait(false);

        var games = new SurfaceGame[index.Entries.Count];
        for (var position = 0; position < index.Entries.Count; position++)
        {
            var entry = index.Entries[position];
            var aliasIds = index.AliasEntries
                .Where(pair => pair.Value.Equals(entry.GameId, StringComparison.Ordinal))
                .Select(pair => pair.Key)
                .ToArray();
            var loserOverlays = aliasIds
                .Select(id => overlays.TryGetValue(id, out var value) ? value : null)
                .Where(value => value is not null)
                .Select(value => value!);
            var merged = LibraryCatalog.MergeOverlays(
                overlays.TryGetValue(entry.GameId, out var winner) ? winner : null,
                loserOverlays);
            var (image, branding) = ResolveArtwork(entry, merged);
            games[position] = new SurfaceGame(
                entry.Id,
                entry.GameId,
                entry.Name,
                entry.Favorite,
                entry.Hidden)
            {
                Aliases = index.AliasesOf(entry),
                Image = image,
                Branding = branding,
            };
        }

        var surfaceCollections = rawCollections
            .Select(record => new SurfaceCollection(
                record.Name,
                LibraryCollectionRules.Dedupe(record.Members
                    .Select(member => index.CanonicalId(member) ?? member))))
            .ToArray();

        return new ModuleSurface(
            SurfaceId,
            "Library",
            [])
        {
            Version = 1,
            Catalog = new SurfaceCatalog(games, surfaceCollections),
        };
    }

    public async Task<ModuleSurface> EditAsync(
        SurfaceEdit edit,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(edit);
        if (!SurfaceId.Equals(edit.SurfaceId, StringComparison.Ordinal))
        {
            throw new SurfaceEditException(
                SurfaceErrorCodes.SurfaceInvalid,
                $"This provider only edits surface '{SurfaceId}'.");
        }

        try
        {
            switch (edit.Kind)
            {
                case SurfaceEditKinds.SetFavorite:
                    RequireOnly(edit, itemId: true, collection: false, newName: false,
                        value: true, favorites: false, collections: false);
                    await collections.SetFavoriteAsync(
                        Required(edit.ItemId, "ItemId"),
                        RequiredValue(edit.Value),
                        ct).ConfigureAwait(false);
                    break;
                case SurfaceEditKinds.CreateCollection:
                    RequireOnly(edit, itemId: false, collection: true, newName: false,
                        value: false, favorites: false, collections: false);
                    await collections.CreateAsync(
                        Required(edit.Collection, "Collection"),
                        ct).ConfigureAwait(false);
                    break;
                case SurfaceEditKinds.RenameCollection:
                    RequireOnly(edit, itemId: false, collection: true, newName: true,
                        value: false, favorites: false, collections: false);
                    await collections.RenameAsync(
                        Required(edit.Collection, "Collection"),
                        Required(edit.NewName, "NewName"),
                        ct).ConfigureAwait(false);
                    break;
                case SurfaceEditKinds.DeleteCollection:
                    RequireOnly(edit, itemId: false, collection: true, newName: false,
                        value: false, favorites: false, collections: false);
                    await collections.DeleteAsync(
                        Required(edit.Collection, "Collection"),
                        ct).ConfigureAwait(false);
                    break;
                case SurfaceEditKinds.SetMember:
                    RequireOnly(edit, itemId: true, collection: true, newName: false,
                        value: true, favorites: false, collections: false);
                    await collections.SetMemberAsync(
                        Required(edit.Collection, "Collection"),
                        Required(edit.ItemId, "ItemId"),
                        RequiredValue(edit.Value),
                        ct).ConfigureAwait(false);
                    break;
                case SurfaceEditKinds.Import:
                    RequireOnly(edit, itemId: false, collection: false, newName: false,
                        value: false, favorites: true, collections: true);
                    if (edit.Favorites is null && edit.Collections is null)
                    {
                        throw new SurfaceEditException(
                            SurfaceErrorCodes.SurfaceInvalid,
                            "An import must supply Favorites and/or Collections.");
                    }
                    await collections.ImportAsync(
                        edit.Favorites,
                        edit.Collections,
                        ct).ConfigureAwait(false);
                    break;
                default:
                    throw new SurfaceEditException(
                        SurfaceErrorCodes.SurfaceEditUnsupported,
                        $"Unsupported library surface edit kind '{edit.Kind}'.");
            }
        }
        catch (LibraryCollectionException exception)
        {
            throw new SurfaceEditException(
                SurfaceErrorCodes.SurfaceEditRejected,
                exception.Message);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (exception is not SurfaceEditException
            and not OutOfMemoryException)
        {
            throw new SurfaceEditException(
                SurfaceErrorCodes.SurfaceEditRejected,
                exception.Message);
        }

        return await ReadAsync(ct).ConfigureAwait(false);
    }

    private static string Required(string? value, string field)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new SurfaceEditException(
                SurfaceErrorCodes.SurfaceInvalid,
                $"Surface edit field '{field}' is required.");
        }
        return value;
    }

    private static void RequireOnly(
        SurfaceEdit edit,
        bool itemId,
        bool collection,
        bool newName,
        bool value,
        bool favorites,
        bool collections)
    {
        if (!itemId && edit.ItemId is not null)
            Reject(nameof(edit.ItemId));
        if (!collection && edit.Collection is not null)
            Reject(nameof(edit.Collection));
        if (!newName && edit.NewName is not null)
            Reject(nameof(edit.NewName));
        if (!value && edit.Value is not null)
            Reject(nameof(edit.Value));
        if (!favorites && edit.Favorites is not null)
            Reject(nameof(edit.Favorites));
        if (!collections && edit.Collections is not null)
            Reject(nameof(edit.Collections));

        static void Reject(string field) =>
            throw new SurfaceEditException(
                SurfaceErrorCodes.SurfaceInvalid,
                $"Surface edit field '{field}' is not valid for this edit kind.");
    }

    private static bool RequiredValue(bool? value)
    {
        if (value is null)
        {
            throw new SurfaceEditException(
                SurfaceErrorCodes.SurfaceInvalid,
                "Surface edit field 'Value' is required.");
        }
        return value.Value;
    }

    private static (ImageRef? Image, GameBranding? Branding) ResolveArtwork(
        LibraryEntryView entry,
        LibraryOverlayEntry? user)
    {
        var source = entry.SourceBranding;
        var sourceImage = LibraryArtwork.SourceImageOf(entry);
        var artwork = user?.Artwork;
        var logoPath = LibraryArtwork.ValidPath(artwork?.Logo) ? artwork!.Logo : null;
        var backdropPath = LibraryArtwork.ValidPath(artwork?.Hero)
            ? artwork!.Hero
            : LibraryArtwork.ValidPath(artwork?.Banner)
                ? artwork!.Banner
                : null;
        var coverPath = LibraryArtwork.ValidPath(artwork?.Cover) ? artwork!.Cover : null;
        var iconPath = LibraryArtwork.ValidPath(artwork?.Icon) ? artwork!.Icon : null;

        var logo = logoPath is not null
            ? new ImageRef(
                source?.Logo?.Role ?? sourceImage?.Role ?? ImageRole.Emblem,
                logoPath)
            : LibraryArtwork.ValidImage(source?.Logo) ? source?.Logo : null;
        var backdrop = backdropPath is not null
            ? new ImageRef(
                source?.Backdrop?.Role ?? ImageRole.Generic,
                backdropPath)
            : LibraryArtwork.ValidImage(source?.Backdrop) ? source?.Backdrop : null;
        var lettering = LibraryArtwork.ValidText(source?.Lettering, 64);
        var branding = logo is not null || backdrop is not null || lettering is not null
            ? new GameBranding
            {
                Logo = logo,
                Backdrop = backdrop,
                Lettering = lettering,
            }
            : null;

        var sourceLogo = LibraryArtwork.ValidImage(source?.Logo)
            ? source?.Logo?.Source
            : null;
        var sourceBackdrop = LibraryArtwork.ValidImage(source?.Backdrop)
            ? source?.Backdrop?.Source
            : null;
        var adjustedSourceImage = sourceImage;
        if (logoPath is not null
            && sourceImage is not null
            && string.Equals(sourceImage.Source, sourceLogo, StringComparison.Ordinal))
        {
            adjustedSourceImage = new ImageRef(sourceImage.Role, logoPath)
            {
                FallbackSeed = sourceImage.FallbackSeed,
                Caption = sourceImage.Caption,
                Crop = sourceImage.Crop,
            };
        }
        else if (backdropPath is not null
            && sourceImage is not null
            && string.Equals(sourceImage.Source, sourceBackdrop, StringComparison.Ordinal))
        {
            adjustedSourceImage = new ImageRef(sourceImage.Role, backdropPath)
            {
                FallbackSeed = sourceImage.FallbackSeed,
                Caption = sourceImage.Caption,
                Crop = sourceImage.Crop,
            };
        }

        var image = coverPath is not null
            ? new ImageRef(sourceImage?.Role ?? ImageRole.Generic, coverPath)
            : iconPath is not null
                ? new ImageRef(ImageRole.Icon, iconPath)
                : adjustedSourceImage ?? backdrop ?? logo;
        return (image, branding);
    }
}
