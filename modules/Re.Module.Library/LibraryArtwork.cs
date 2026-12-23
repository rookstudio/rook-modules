using Re.Product;
using Re.Vocab.Core;

namespace Re.Module.Library;

/// <summary>The one validation and precedence policy for catalog artwork shared by the catalog
/// projection and the surface provider. A generated square icon never outranks a real cover or
/// scene; a missing or malformed asset stays absent instead of becoming a broken path.</summary>
internal static class LibraryArtwork
{
    public static bool ValidPath(string? value) =>
        !string.IsNullOrWhiteSpace(value)
        && value.Length <= 2048
        && !value.Any(char.IsControl);

    public static bool ValidImage(ImageRef? image) =>
        image is not null && ValidPath(image.Source);

    public static string? ValidText(string? value, int maxLength) =>
        !string.IsNullOrWhiteSpace(value)
        && value.Length <= maxLength
        && !value.Any(char.IsControl)
            ? value
            : null;

    /// <summary>The contribution's own card image, including the legacy fact path some local
    /// contributions publish instead of a structured <see cref="ImageRef"/>.</summary>
    public static ImageRef? SourceImageOf(LibraryEntryView entry)
    {
        if (ValidImage(entry.SourceImage))
            return entry.SourceImage;
        if (entry.Facts.TryGetValue("artwork", out var path) && ValidPath(path))
            return new ImageRef(ImageRole.Generic, path!);
        return null;
    }

    /// <summary>Picks the first real image (anything but a generated square icon) across ordered
    /// contributors, then the first icon. Winner order is preserved within each class.</summary>
    public static ImageRef? SelectImage(IEnumerable<ImageRef?> sources)
    {
        ImageRef? icon = null;
        foreach (var source in sources)
        {
            if (!ValidImage(source))
                continue;
            if (source!.Role != ImageRole.Icon)
                return source;
            icon ??= source;
        }
        return icon;
    }

    /// <summary>Merges branding roles independently, with the first contributor that has a usable
    /// value for a role winning that role.</summary>
    public static GameBranding? MergeBranding(IEnumerable<GameBranding?> sources)
    {
        ImageRef? logo = null;
        ImageRef? backdrop = null;
        string? lettering = null;
        foreach (var source in sources)
        {
            if (source is null)
                continue;
            if (logo is null && ValidImage(source.Logo))
                logo = source.Logo;
            if (backdrop is null && ValidImage(source.Backdrop))
                backdrop = source.Backdrop;
            if (lettering is null && ValidText(source.Lettering, 64) is { } text)
                lettering = text;
        }
        return logo is null && backdrop is null && lettering is null
            ? null
            : new GameBranding
            {
                Logo = logo,
                Backdrop = backdrop,
                Lettering = lettering,
            };
    }
}
