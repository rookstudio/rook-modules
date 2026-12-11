using Re.Application;
using Re.Application.Operations;
using Re.Product;
using Re.Vocab.Core;

namespace Re.Module.Library.Local;

internal sealed partial class LibraryOperations
{
    private static bool IsValidId(string value) => LibraryText.IsValidId(value);

    private static bool IsWineArch(string? value) =>
        value is "win32" or "win64";

    private static IReadOnlyDictionary<string, string>? OverridesOrNull(string? value)
    {
        var overrides = LibraryText.EnvironmentAssignments(value);
        return overrides.Count == 0 ? null : overrides;
    }

    private static string NormalizeRunner(string? runner) =>
        string.IsNullOrWhiteSpace(runner)
            || runner.Trim().Equals(LibraryRunner.Native, StringComparison.OrdinalIgnoreCase)
                ? LibraryRunner.Native
                : LibraryText.NormalizeProgram(runner.Trim());

    private static string? Optional(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? Text(string? value, string? fallback) =>
        value is null ? fallback : Optional(value);

    private static string? PathText(string? value, string? fallback) =>
        value is null ? fallback : PathOrNull(value);

    private static string? PathOrNull(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? null
            : Path.GetFullPath(LibraryText.ExpandPath(value));

    private static string? DirectoryPath(string? value) => PathOrNull(value);

    private static IReadOnlyList<string>? ListOrNull(string? value)
    {
        var values = LibraryText.List(value);
        return values.Count == 0 ? null : values;
    }

    private static bool Contains(IReadOnlyList<string>? values, string needle) =>
        values is not null
        && values.Any(value => value.Equals(needle.Trim(), StringComparison.OrdinalIgnoreCase));

    private static bool EqualsText(string? value, string needle) =>
        string.Equals(value?.Trim(), needle.Trim(), StringComparison.OrdinalIgnoreCase);

    private static PresentationView ProductPanel(
        string title,
        IReadOnlyList<ResultField> fields) =>
        ProductPresentation.Panel(title, fields);

    private static LocalGame ApplyOverlay(LocalGame game, LibraryOverlayEntry? user)
    {
        if (user is null)
            return game;
        var artwork = game.ArtworkOrEmpty;
        return game with
        {
            SortName = user.SortName ?? game.SortName,
            Categories = user.Categories ?? game.Categories,
            Tags = user.Tags ?? game.Tags,
            Favorite = user.Favorite ?? game.Favorite,
            Hidden = user.Hidden ?? game.Hidden,
            Notes = user.Notes ?? game.Notes,
            Artwork = new LocalGameArtwork(
                user.Artwork?.Logo ?? artwork.Logo,
                user.Artwork?.Cover ?? artwork.Cover,
                user.Artwork?.Banner ?? artwork.Banner,
                user.Artwork?.Hero ?? artwork.Hero,
                user.Artwork?.Icon ?? artwork.Icon),
        };
    }
}
