using System.Globalization;
using Re.Product;

namespace Re.Module.Steam;

/// <summary>The compact Steam status for the window app bar. It reads the same current discovery
/// snapshot as commands, cards and doctor, never exposes local paths, account/session identifiers
/// or performs extra scans, and leaves installed games to Library cards.</summary>
internal sealed class SteamSurfaceProvider(SteamCatalogSource source) : IModuleSurfaceProvider
{
    internal const string SurfaceId = "steam.status";
    internal const string StatusSectionId = "steam.status";
    internal const string StatusItemId = "steam.status.row";
    internal const string ConnectedTitle = "Steam connected";
    internal const string NotFoundTitle = "Steam not found";

    private static readonly SurfaceGlyph StoreGlyph = new("Store")
    {
        Outline = "M2 13L7 15M5 17C5 21 11 22 12 17L18 12C24 11 23 2 17 2C14 2 12 4 12 7L8 13C10 13 12 15 12 17M2 16L8 18",
        Detail = "M17 5C20 5 20 9 17 9C14 9 14 5 17 5Z",
        Rotation = -8,
    };

    private static readonly SurfaceMount AppBarMount = new("steam.appbar", SurfaceSlots.AppBar)
    {
        Title = "Steam",
        Glyph = StoreGlyph,
        Order = 50,
    };

    /// <inheritdoc />
    public Task<ModuleSurface> ReadAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var snapshot = source.Current();
        var clientAvailable = snapshot.Client?.Available == true;
        var games = snapshot.Games.Count;
        var item = new SurfaceItem(
            StatusItemId,
            clientAvailable ? ConnectedTitle : NotFoundTitle,
            Subtitle(clientAvailable, games));
        return Task.FromResult(new ModuleSurface(
            SurfaceId,
            "Steam",
            [new SurfaceSection(StatusSectionId, "Steam", [item])])
        {
            Mounts = [AppBarMount],
        });
    }

    /// <inheritdoc />
    public Task<ModuleSurface> EditAsync(
        SurfaceEdit edit,
        CancellationToken ct = default) =>
        throw new NotSupportedException("The Steam status surface is read-only.");

    private static string Subtitle(bool clientAvailable, int games)
    {
        var count = games switch
        {
            0 => "No installed games",
            1 => "1 installed game",
            _ => $"{games.ToString(CultureInfo.InvariantCulture)} installed games",
        };
        if (clientAvailable)
            return games == 0 ? "No installed games found" : count;
        return $"{count} · Steam client unavailable to launch or install";
    }
}
