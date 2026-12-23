using System.Globalization;
using Re.Module.Sdk;
using Re.Product;
using Re.Steam;
using Re.Vocab.Core;

namespace Re.Module.Library;

/// <summary>Artwork resolved from one contribution's external identity when no store card for that
/// identity is present in the registry: a module or recipe winner still keeps the store's cached
/// art, and a store card filtered out of the listing does not erase what is already on disk.</summary>
internal sealed record LibraryExternalArtwork(ImageRef? Image, GameBranding? Branding);

/// <summary>Reads the local Steam cache for a card whose <see cref="GameExternalIdentity"/> is
/// <c>steam-app</c>. Status reads stay offline: this is file-only evidence from Steam's own
/// library cache and never fetches metadata or starts Steam.</summary>
internal static class LibrarySteamArtwork
{
    /// <summary>Builds the resolver used by the live library module from the declared Steam
    /// settings. Undeclared settings are ignored rather than throwing so a host or test that did
    /// not seed options still falls back to default local discovery.</summary>
    public static Func<GameExternalIdentity, LibraryExternalArtwork?> CreateResolver(
        ModuleOptions? options)
    {
        var root = Setting(options, "RL_STEAM_ROOT")
            ?? Setting(options, "RELIB_STEAM_ROOT");
        var home = Setting(options, "RL_STEAM_HOME");
        return CreateResolver(new SteamDiscoveryOptions(Root: root, Home: home));
    }

    public static Func<GameExternalIdentity, LibraryExternalArtwork?> CreateResolver(
        SteamDiscoveryOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return identity => Resolve(identity, options);
    }

    public static LibraryExternalArtwork? Resolve(
        GameExternalIdentity? identity,
        SteamDiscoveryOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (identity is null
            || !string.Equals(identity.Kind, SteamIdentity.AppKind, StringComparison.Ordinal)
            || !uint.TryParse(
                identity.Value,
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var appId)
            || appId == 0)
        {
            return null;
        }

        var environment = SteamEnvironment.Discover([appId], options);
        return environment is null ? null : From(environment.Artworks(appId));
    }

    /// <summary>Maps Steam's named cache roles the same way a Steam store card does: logo to the
    /// wordmark, hero to the scene, a real capsule/header/hero cover before a square icon.</summary>
    public static LibraryExternalArtwork? From(IReadOnlyList<SteamArtwork> artworks)
    {
        ArgumentNullException.ThrowIfNull(artworks);
        if (artworks.Count == 0)
            return null;
        var logo = artworks.FirstOrDefault(art => art.Kind == SteamArtworkKind.Logo);
        var backdrop = artworks.FirstOrDefault(art => art.Kind == SteamArtworkKind.Hero);
        var cover = artworks.FirstOrDefault(art => art.Kind is
            SteamArtworkKind.Capsule or SteamArtworkKind.Header or SteamArtworkKind.Hero
            or SteamArtworkKind.Icon);
        ImageRef? image = cover is null
            ? null
            : new ImageRef(
                cover.Kind == SteamArtworkKind.Icon ? ImageRole.Icon : ImageRole.Emblem,
                cover.Path);
        GameBranding? branding = logo is null && backdrop is null
            ? null
            : new GameBranding
            {
                Logo = logo is null ? null : new ImageRef(ImageRole.Emblem, logo.Path),
                Backdrop = backdrop is null ? null : new ImageRef(ImageRole.Generic, backdrop.Path),
            };
        return image is null && branding is null
            ? null
            : new LibraryExternalArtwork(image, branding);
    }

    private static string? Setting(ModuleOptions? options, string name) =>
        options is { DeclaredSettings: { } declared } && declared.Contains(name)
            ? options.Setting(name)
            : null;
}
