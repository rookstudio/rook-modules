using Re.Module.Sdk;
using Re.Product;

namespace Re.Module.Library.Import;

/// <summary>An import source that cannot be read, with a stable command error code.</summary>
internal sealed class LibraryImportException(string code, string message)
    : LibraryExtensionException(code, message);

/// <summary>The built-in import sources and a compatibility facade over their provider list. The
/// command surface resolves sources through the <c>library/import@1</c> extension point; the
/// facade keeps direct use and path tests reading the same host-support rule.</summary>
internal static class LibraryImportSources
{
    internal static readonly IReadOnlyList<LibraryImportSourceBase> BuiltIn =
    [
        new LutrisImportSource(),
        new SteamShortcutImportSource(),
        new SteamAppImportSource(),
        new HeroicImportSource(),
        new GogImportSource(),
        new EpicImportSource(),
        new BottlesImportSource(),
        new RetroArchImportSource(),
        new RookImportSource(),
    ];

    internal static readonly string[] Names =
        BuiltIn.Select(source => source.Id).ToArray();

    internal static bool IsKnown(string source) =>
        Find(source) is not null;

    /// <summary>Lutris, Heroic, Bottles and RetroArch are Linux launchers. Steam, GOG, Epic and a
    /// Rook export are readable on every host the importer is installed on.</summary>
    internal static bool IsSupportedOnCurrentHost(string source) =>
        Find(source)?.IsSupportedOnCurrentHost ?? true;

    internal static LibraryImportSourceBase? Find(string source) =>
        BuiltIn.FirstOrDefault(
            provider => string.Equals(provider.Id, source, StringComparison.Ordinal));

    internal static IReadOnlyList<LibraryImportCandidate> Discover(
        string source,
        ModuleOptions options,
        string? file = null) =>
        (Find(source) ?? throw new LibraryImportException(
            LocalGameErrors.ImportSourceInvalid,
            "Use --from lutris, steam, steam-apps, heroic, gog, epic, bottles, retroarch or rook."))
        .Discover(new LibraryImportRequest(source, options, file));

    internal static string List() => string.Join(", ", Names);
}
