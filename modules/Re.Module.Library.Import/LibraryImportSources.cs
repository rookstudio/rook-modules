using Re.Module.Sdk;

namespace Re.Module.Library.Import;

/// <summary>One recipe found in another launcher before it is written to the local library.</summary>
internal sealed record LibraryImportCandidate(LocalGame Game, string? Detail);

/// <summary>An import source that cannot be read, with a stable command error code.</summary>
internal sealed class LibraryImportException(string code, string message) : Exception(message)
{
    internal string Code { get; } = code;
}

/// <summary>The import sources the command surface accepts. Discovery is read-only; each source
/// owns its own scanner so a missing launcher is reported without hiding the others.</summary>
internal static class LibraryImportSources
{
    internal static readonly string[] Names =
    [
        LutrisImport.Source,
        SteamShortcutImport.Source,
        SteamAppImport.Source,
        HeroicImport.Source,
        GogImport.Source,
        EpicImport.Source,
        BottlesImport.Source,
        RetroArchImport.Source,
        "rook",
    ];

    internal static bool IsKnown(string source) =>
        Names.Contains(source, StringComparer.Ordinal);

    /// <summary>Lutris, Heroic, Bottles and RetroArch are Linux launchers. Steam, GOG, Epic and a
    /// Rook export are readable on every host the importer is installed on.</summary>
    internal static bool IsSupportedOnCurrentHost(string source) =>
        source switch
        {
            LutrisImport.Source or HeroicImport.Source
                or BottlesImport.Source or RetroArchImport.Source => OperatingSystem.IsLinux(),
            _ => true,
        };

    internal static IReadOnlyList<LibraryImportCandidate> Discover(
        string source,
        ModuleOptions options) => source switch
        {
            LutrisImport.Source => LutrisImport.Discover(options),
            SteamShortcutImport.Source => SteamShortcutImport.Discover(options),
            SteamAppImport.Source => SteamAppImport.Discover(options),
            HeroicImport.Source => HeroicImport.Discover(options),
            GogImport.Source => GogImport.Discover(options),
            EpicImport.Source => EpicImport.Discover(options),
            BottlesImport.Source => BottlesImport.Discover(options),
            RetroArchImport.Source => RetroArchImport.Discover(options),
            _ => throw new LibraryImportException(
                LocalGameErrors.ImportSourceInvalid,
                "Use --from lutris, steam, steam-apps, heroic, gog, epic, bottles, retroarch or rook."),
        };

    internal static string List() => string.Join(", ", Names);
}
