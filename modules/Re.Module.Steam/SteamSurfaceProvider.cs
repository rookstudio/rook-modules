using System.Globalization;
using Re.Product;

namespace Re.Module.Steam;

/// <summary>A compact read-only Steam status screen. It reads the same current discovery snapshot
/// as commands, cards and doctor, links installed games to their existing <c>steam:&lt;appid&gt;</c>
/// cards, and never exposes local paths, account/session identifiers or performs extra scans.</summary>
internal sealed class SteamSurfaceProvider(SteamCatalogSource source) : IModuleSurfaceProvider
{
    internal const string SurfaceId = "steam.status";
    internal const int MaxGameItems = 128;
    private const int MaxTitleLength = 256;
    private const int MaxSubtitleLength = 512;

    private static readonly SurfaceGlyph StoreGlyph = new("Store");

    private static readonly IReadOnlyList<SurfaceMount> SurfaceMounts =
    [
        new("steam.sidebar", SurfaceSlots.Sidebar)
        {
            Title = "Steam",
            Glyph = StoreGlyph,
        },
        new("steam.games.group", SurfaceSlots.Group)
        {
            Title = "Installed games",
            SectionId = "steam.games",
            HiddenByDefault = true,
        },
        new("steam.games.game", SurfaceSlots.Game)
        {
            Title = "Steam",
            SectionId = "steam.games",
        },
    ];

    /// <inheritdoc />
    public Task<ModuleSurface> ReadAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var snapshot = source.Current();
        var clientAvailable = snapshot.Client?.Available == true;
        var games = snapshot.Games;

        var statusItems = new List<SurfaceItem>(1)
        {
            new(
                "steam.client",
                "Steam client",
                clientAvailable ? "Available" : "Not found"),
        };
        if (games.Count > 0)
        {
            statusItems.Add(new SurfaceItem(
                "steam.games-count",
                "Installed games",
                games.Count.ToString(CultureInfo.InvariantCulture)));
        }

        var gameItems = new List<SurfaceItem>(
            Math.Min(games.Count, MaxGameItems) + 2);
        if (games.Count == 0)
        {
            gameItems.Add(new SurfaceItem(
                "steam.no-games",
                "No installed Steam games",
                clientAvailable
                    ? "No supported installed games were found."
                    : "Steam client was not found."));
        }
        else
        {
            var shown = Math.Min(games.Count, MaxGameItems);
            for (var index = 0; index < shown; index++)
            {
                var app = games[index];
                var appId = app.AppId.ToString(CultureInfo.InvariantCulture);
                gameItems.Add(new SurfaceItem(
                    "steam.game." + appId,
                    SafeText(app.Name, "Steam app " + appId, MaxTitleLength),
                    SafeText(app.InstallState, "unknown", MaxSubtitleLength),
                    SteamGameStatus.IdPrefix + appId));
            }

            if (shown < games.Count)
            {
                gameItems.Add(new SurfaceItem(
                    "steam.more-games",
                    "More installed games",
                    $"Showing {shown.ToString(CultureInfo.InvariantCulture)} of "
                    + $"{games.Count.ToString(CultureInfo.InvariantCulture)}."));
            }
        }

        return Task.FromResult(new ModuleSurface(
            SurfaceId,
            "Steam",
            [
                new SurfaceSection("steam.status", "Steam", statusItems),
                new SurfaceSection("steam.games", "Installed games", gameItems),
            ])
        {
            Mounts = SurfaceMounts,
        });
    }

    /// <inheritdoc />
    public Task<ModuleSurface> EditAsync(
        SurfaceEdit edit,
        CancellationToken ct = default) =>
        throw new NotSupportedException("The Steam status surface is read-only.");

    private static string SafeText(string? value, string fallback, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
            return fallback;
        var cleaned = new string(value.Where(character => !char.IsControl(character)).ToArray())
            .Trim();
        if (cleaned.Length == 0)
            return fallback;
        if (cleaned.Length <= maxLength)
            return cleaned;
        var truncated = cleaned[..maxLength].TrimEnd();
        return truncated.Length == 0 ? fallback : truncated;
    }
}
