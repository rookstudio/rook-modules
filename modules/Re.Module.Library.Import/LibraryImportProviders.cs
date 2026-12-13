using System.Text.Json;
using System.Text.Json.Serialization;
using Re.Product;
using Re.Vocab.Core;

namespace Re.Module.Library.Import;

/// <summary>Base for the built-in scanners. The host-support rule lives here so a Linux-only
/// source declares it once and every surface reads the same answer.</summary>
internal abstract class LibraryImportSourceBase : ILibraryImportSource
{
    /// <inheritdoc />
    public abstract string Id { get; }

    /// <summary>Whether the scanner reads a Linux launcher's files.</summary>
    protected virtual bool RequiresLinux => false;

    /// <inheritdoc />
    public bool IsSupportedOnCurrentHost => !RequiresLinux || OperatingSystem.IsLinux();

    /// <summary>A hint printed when discovery found nothing; null when the source has none.</summary>
    public virtual string? EmptyResultDetail => null;

    /// <inheritdoc />
    public abstract IReadOnlyList<LibraryImportCandidate> Discover(LibraryImportRequest request);
}

/// <summary>Reads installed Lutris games from its database and per-game YAML.</summary>
internal sealed class LutrisImportSource : LibraryImportSourceBase
{
    public override string Id => LutrisImport.Source;

    protected override bool RequiresLinux => true;

    public override IReadOnlyList<LibraryImportCandidate> Discover(LibraryImportRequest request) =>
        LutrisImport.Discover(request.Options);
}

/// <summary>Reads non-Steam shortcuts from Steam's user data.</summary>
internal sealed class SteamShortcutImportSource : LibraryImportSourceBase
{
    public override string Id => SteamShortcutImport.Source;

    public override string? EmptyResultDetail =>
        "No non-Steam shortcuts were found. Use --from steam-apps for installed Steam apps.";

    public override IReadOnlyList<LibraryImportCandidate> Discover(LibraryImportRequest request) =>
        SteamShortcutImport.Discover(request.Options);
}

/// <summary>Reads installed Steam app manifests.</summary>
internal sealed class SteamAppImportSource : LibraryImportSourceBase
{
    public override string Id => SteamAppImport.Source;

    public override string? EmptyResultDetail => "Steam has no installed apps to import.";

    public override IReadOnlyList<LibraryImportCandidate> Discover(LibraryImportRequest request) =>
        SteamAppImport.Discover(request.Options);
}

/// <summary>Reads installed Heroic games from its store caches.</summary>
internal sealed class HeroicImportSource : LibraryImportSourceBase
{
    public override string Id => HeroicImport.Source;

    protected override bool RequiresLinux => true;

    public override string? EmptyResultDetail =>
        "Heroic has no installed games in its store caches.";

    public override IReadOnlyList<LibraryImportCandidate> Discover(LibraryImportRequest request) =>
        HeroicImport.Discover(request.Options);
}

/// <summary>Reads installed GOG manifests.</summary>
internal sealed class GogImportSource : LibraryImportSourceBase
{
    public override string Id => GogImport.Source;

    public override string? EmptyResultDetail => "No installed GOG manifests were found.";

    public override IReadOnlyList<LibraryImportCandidate> Discover(LibraryImportRequest request) =>
        GogImport.Discover(request.Options);
}

/// <summary>Reads Epic Games installed-game manifests.</summary>
internal sealed class EpicImportSource : LibraryImportSourceBase
{
    public override string Id => EpicImport.Source;

    public override string? EmptyResultDetail =>
        "Epic has no complete installed-game manifests.";

    public override IReadOnlyList<LibraryImportCandidate> Discover(LibraryImportRequest request) =>
        EpicImport.Discover(request.Options);
}

/// <summary>Reads Bottles external programs.</summary>
internal sealed class BottlesImportSource : LibraryImportSourceBase
{
    public override string Id => BottlesImport.Source;

    protected override bool RequiresLinux => true;

    public override string? EmptyResultDetail => "No Bottles external programs were found.";

    public override IReadOnlyList<LibraryImportCandidate> Discover(LibraryImportRequest request) =>
        BottlesImport.Discover(request.Options);
}

/// <summary>Reads RetroArch playlists.</summary>
internal sealed class RetroArchImportSource : LibraryImportSourceBase
{
    public override string Id => RetroArchImport.Source;

    protected override bool RequiresLinux => true;

    public override string? EmptyResultDetail => "No RetroArch playlists were found.";

    public override IReadOnlyList<LibraryImportCandidate> Discover(LibraryImportRequest request) =>
        RetroArchImport.Discover(request.Options);
}

/// <summary>Reads a document written by <c>rl library export</c>.</summary>
internal sealed class RookImportSource : LibraryImportSourceBase
{
    internal const string Source = "rook";
    private const int ExportSchemaVersion = 2;

    private static readonly JsonSerializerOptions ExportJson = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public override string Id => Source;

    public override string? EmptyResultDetail => "The export contains no games.";

    public override IReadOnlyList<LibraryImportCandidate> Discover(LibraryImportRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.File))
        {
            throw new LibraryImportException(
                LocalGameErrors.ImportSourceMissing,
                "--from rook needs --file with a document written by 'rl library export'.");
        }

        var path = Path.GetFullPath(LibraryText.ExpandPath(request.File));
        if (!File.Exists(path))
        {
            throw new LibraryImportException(
                LocalGameErrors.ImportSourceMissing,
                $"Rook library export not found at {path}.");
        }

        try
        {
            var document = JsonSerializer.Deserialize<LibraryExport>(
                File.ReadAllText(path), ExportJson);
            if (document is null || document.SchemaVersion != ExportSchemaVersion)
            {
                throw new LibraryImportException(
                    LocalGameErrors.ExportInvalid,
                    $"'{path}' is not a schema-{ExportSchemaVersion} Rook library export.");
            }

            return document.Games
                .Select(game => new LibraryImportCandidate(game, "Rook library export"))
                .ToArray();
        }
        catch (LibraryImportException)
        {
            throw;
        }
        catch (Exception exception) when (exception is
            IOException or UnauthorizedAccessException or JsonException)
        {
            throw new LibraryImportException(
                LocalGameErrors.ExportInvalid,
                $"Could not read '{path}': {exception.Message}");
        }
    }
}
