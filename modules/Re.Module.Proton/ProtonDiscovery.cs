using System.Text;
using System.Text.RegularExpressions;
using Re.Steam;

namespace Re.Module.Proton;

/// <summary>One Steam mapping snapshot read once per surface or mutation. It contains the
/// present games for display and the per-app mappings for usage checks, so callers never scan
/// Steam's configuration once per tool.</summary>
internal sealed record ProtonSteamSnapshot(
    bool SteamFound,
    string? SteamRoot,
    ProtonGamesView Games,
    string? GlobalTool,
    IReadOnlyDictionary<string, IReadOnlyList<uint>> ExplicitApps)
{
    internal static ProtonSteamSnapshot Empty(bool steamFound, string? steamRoot) =>
        new(steamFound, steamRoot, new ProtonGamesView(steamFound, steamRoot, []), null,
            new Dictionary<string, IReadOnlyList<uint>>(StringComparer.Ordinal));

    internal bool UsedByExplicitApp(string mappingName) =>
        ExplicitApps.TryGetValue(mappingName, out var apps) && apps.Count > 0;

    internal int ExplicitAppCount(string mappingName) =>
        ExplicitApps.TryGetValue(mappingName, out var apps) ? apps.Count : 0;

    internal bool IsGlobal(string mappingName) =>
        GlobalTool is { Length: > 0 } global
        && string.Equals(global, mappingName, StringComparison.Ordinal);
}

/// <summary>Reads Proton builds Steam can see plus the tools this module installed. Discovery only
/// stats directories and reads version/compatibility manifests; it never launches Proton or
/// writes Steam's config.</summary>
internal sealed class ProtonDiscovery
{
    private readonly Func<SteamEnvironment?> _steam;
    private readonly Func<string> _toolsRoot;
    private readonly Func<ProtonManagedState> _managed;
    private readonly Func<ProtonCatalog> _catalog;

    public ProtonDiscovery(
        SteamEnvironment? steam,
        string toolsRoot,
        ProtonManagedState managed,
        ProtonCatalog catalog)
        : this(() => steam, () => toolsRoot, () => managed, () => catalog)
    {
    }

    public ProtonDiscovery(
        Func<SteamEnvironment?> steam,
        Func<string> toolsRoot,
        Func<ProtonManagedState> managed,
        Func<ProtonCatalog> catalog)
    {
        ArgumentNullException.ThrowIfNull(steam);
        ArgumentNullException.ThrowIfNull(toolsRoot);
        ArgumentNullException.ThrowIfNull(managed);
        ArgumentNullException.ThrowIfNull(catalog);
        _steam = steam;
        _toolsRoot = toolsRoot;
        _managed = managed;
        _catalog = catalog;
    }

    public bool SteamFound => _steam() is not null;

    public string? SteamRoot => _steam()?.Root;

    public string ToolsRoot => _toolsRoot();

    public ProtonManagedState ManagedState => _managed();

    /// <summary>The CLI list. The catalog is only touched when a managed record needs an update
    /// check, so an unreferenced or broken catalog does not break a plain listing.</summary>
    public IReadOnlyList<ProtonToolView> List(bool checkUpdates = true)
    {
        ProtonCatalog? catalog = null;
        if (checkUpdates && _managed().Tools.Count > 0)
            catalog = _catalog();
        return ListCore(catalog, checkUpdates);
    }

    /// <summary>The surface list with an already-read catalog, so a broken catalog degrades to a
    /// clear catalog-unavailable notice instead of failing discovery.</summary>
    internal IReadOnlyList<ProtonToolView> List(ProtonCatalog? catalog, bool checkUpdates = false) =>
        ListCore(catalog, checkUpdates);

    private IReadOnlyList<ProtonToolView> ListCore(ProtonCatalog? catalog, bool checkUpdates)
    {
        var steam = _steam();
        var managed = _managed();
        var toolsRoot = _toolsRoot();
        var tools = new List<ProtonToolView>();
        var seenFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenPaths = new HashSet<string>(StringComparer.Ordinal);
        var catalogByFolder = new Dictionary<string, ProtonCatalogEntry>(
            StringComparer.OrdinalIgnoreCase);
        var catalogById = new Dictionary<string, ProtonCatalogEntry>(
            StringComparer.OrdinalIgnoreCase);
        if (catalog is not null)
        {
            foreach (var entry in catalog.Entries)
            {
                catalogByFolder.TryAdd(entry.Folder, entry);
                catalogById.TryAdd(entry.Id, entry);
            }
        }

        var managedByPath = new Dictionary<string, ProtonManagedTool>(StringComparer.Ordinal);
        foreach (var record in managed.Tools)
        {
            if (!ProtonPaths.IsSafeToken(record.Folder))
                continue;
            if (NormalizePath(record.Path) is { } path)
                managedByPath.TryAdd(path, record);
        }

        void Add(
            string folder,
            string source,
            string path,
            ProtonManagedTool? record,
            CompatibilityToolManifest? manifestOverride = null)
        {
            if (string.IsNullOrWhiteSpace(folder))
                return;
            var full = NormalizePath(path);
            if (full is null || !Directory.Exists(full))
                return;
            if (!seenPaths.Add(full) || !seenFolders.Add(folder))
                return;

            record ??= managedByPath.GetValueOrDefault(full);
            var manifest = manifestOverride ?? ReadCompatibilityManifest(
                Path.Combine(full, "compatibilitytool.vdf"));
            var mappingName = manifest.InternalName ?? MappingName(folder);
            var displayName = string.IsNullOrWhiteSpace(manifest.DisplayName)
                ? folder
                : manifest.DisplayName.Trim();
            var catalogEntry = record is null
                ? catalogByFolder.GetValueOrDefault(folder)
                    ?? catalogByFolder.GetValueOrDefault(mappingName)
                : catalogById.GetValueOrDefault(record.Id)
                    ?? catalogByFolder.GetValueOrDefault(record.Folder)
                    ?? catalogByFolder.GetValueOrDefault(mappingName);
            var version = ReadVersionFile(full)
                ?? (string.IsNullOrWhiteSpace(record?.Version) ? null : record!.Version);
            if (string.IsNullOrWhiteSpace(version) && record is null)
                version = catalogEntry?.Version;
            var inferred = record is null
                ? InferProvider(folder, mappingName, displayName)
                : null;
            var provider = record is not null
                ? (string.IsNullOrWhiteSpace(record.Provider)
                    ? "custom"
                    : record.Provider.Trim().ToLowerInvariant())
                : !string.IsNullOrWhiteSpace(catalogEntry?.Provider)
                    ? catalogEntry!.Provider.Trim().ToLowerInvariant()
                    : source == "steam" ? "valve" : inferred ?? "custom";
            var channel = record is not null
                ? (string.IsNullOrWhiteSpace(record.Channel)
                    ? "custom"
                    : record.Channel.Trim().ToLowerInvariant())
                : !string.IsNullOrWhiteSpace(catalogEntry?.Channel)
                    ? catalogEntry!.Channel.Trim().ToLowerInvariant()
                    : source == "steam"
                        ? "stable"
                        : provider == "custom"
                            ? "custom"
                            : InferChannel(folder, mappingName, displayName);
            var architecture = record is not null
                ? NormalizeArchitecture(record.Architecture) ?? ProtonArchitectures.Host
                : NormalizeArchitecture(catalogEntry?.Architecture) ?? ProtonArchitectures.Host;
            var updateAvailable = checkUpdates
                && record is not null
                && catalog is not null
                && catalog.UpdateAvailable(record);
            tools.Add(new ProtonToolView(
                folder,
                folder,
                mappingName,
                record is not null ? "managed" : source,
                version,
                full,
                record is not null,
                catalogEntry?.Id,
                updateAvailable,
                architecture,
                displayName,
                provider,
                channel,
                record?.Id));
        }

        foreach (var record in managed.Tools)
        {
            if (string.IsNullOrWhiteSpace(record.Folder)
                || string.IsNullOrWhiteSpace(record.Path)
                || !ProtonPaths.IsSafeToken(record.Folder))
            {
                continue;
            }
            Add(record.Folder, "managed", record.Path, record);
        }

        ScanRoot(toolsRoot, "custom", Add);
        foreach (var directory in ProtonPaths.SystemToolsRoots())
            ScanRoot(directory, "system", Add);

        if (steam is not null)
        {
            foreach (var library in steam.Libraries)
            {
                var common = Path.Combine(library.SteamApps, "common");
                foreach (var directory in SafeDirectories(common))
                {
                    if (IsToolDirectory(directory))
                        Add(Path.GetFileName(Path.TrimEndingDirectorySeparator(directory)),
                            "steam", directory, null);
                }
            }

            foreach (var app in steam.Apps)
            {
                if (!app.Name.StartsWith("Proton", StringComparison.OrdinalIgnoreCase)
                    || string.IsNullOrWhiteSpace(app.InstallDirectory)
                    || !File.Exists(Path.Combine(app.InstallDirectory, "proton")))
                {
                    continue;
                }

                // Steam names the manifest "Proton Experimental" but the install directory
                // "Proton - Experimental". The directory is the stable tool identity Steam's
                // CompatibilityToolMapping uses unless compatibilitytool.vdf names another.
                var folder = Path.GetFileName(
                    Path.TrimEndingDirectorySeparator(app.InstallDirectory));
                Add(folder, "steam", app.InstallDirectory, null);
            }
        }

        return tools
            .OrderBy(tool => tool.Source == "steam" ? 1 : 0)
            .ThenBy(tool => tool.DisplayName ?? tool.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(tool => tool.Folder, StringComparer.OrdinalIgnoreCase)
            .ThenBy(tool => tool.Path ?? string.Empty, StringComparer.Ordinal)
            .ToArray();
    }

    private static void ScanRoot(
        string root,
        string source,
        Action<string, string, string, ProtonManagedTool?, CompatibilityToolManifest?> add)
    {
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            return;

        // Steam also allows a compatibilitytool.vdf placed directly in compatibilitytools.d
        // whose install_path points at the tool's own directory. Process those manifests before
        // directory entries so the manifest identity wins over a bare tool directory. Only follow
        // a path that exists and actually contains compatibility-tool markers; never expose it.
        string[] manifests;
        try
        {
            manifests = Directory.EnumerateFiles(root, "*.vdf", SearchOption.TopDirectoryOnly)
                .ToArray();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            manifests = [];
        }
        foreach (var manifestPath in manifests)
        {
            var manifest = ReadCompatibilityManifest(manifestPath);
            if (manifest.InternalName is null && manifest.DisplayName is null)
                continue;
            var install = ResolveInstallPath(root, manifest.InstallPath);
            if (install is null || !IsToolDirectory(install))
                continue;
            add(Path.GetFileName(Path.TrimEndingDirectorySeparator(install)),
                source, install, null, manifest);
        }

        foreach (var directory in SafeDirectories(root))
        {
            add(Path.GetFileName(Path.TrimEndingDirectorySeparator(directory)),
                source, directory, null, null);
        }
    }

    private static string? ResolveInstallPath(string root, string? installPath)
    {
        var value = string.IsNullOrWhiteSpace(installPath) ? "." : installPath.Trim();
        try
        {
            var full = Path.GetFullPath(Path.Combine(root, value));
            return Directory.Exists(full) ? full : null;
        }
        catch (Exception exception) when (exception is ArgumentException
            or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    public ProtonToolView? Find(string selector)
    {
        var value = selector.Trim();
        return List(catalog: null, checkUpdates: false).FirstOrDefault(tool =>
            tool.Name.Equals(value, StringComparison.OrdinalIgnoreCase)
            || (tool.DisplayName is not null
                && tool.DisplayName.Equals(value, StringComparison.OrdinalIgnoreCase))
            || tool.Folder.Equals(value, StringComparison.OrdinalIgnoreCase)
            || tool.MappingName.Equals(value, StringComparison.OrdinalIgnoreCase)
            || (tool.CatalogId is not null
                && tool.CatalogId.Equals(value, StringComparison.OrdinalIgnoreCase))
            || (tool.ManagedId is not null
                && tool.ManagedId.Equals(value, StringComparison.OrdinalIgnoreCase)));
    }

    public ProtonGamesView Games() => _steam() is null
        ? new ProtonGamesView(false, null, [])
        : SteamSnapshot(List(catalog: null, checkUpdates: false)).Games;

    /// <summary>Reads every app's launch configuration once. The returned snapshot backs both the
    /// game rows and in-use checks without re-reading Steam's files per tool.</summary>
    internal ProtonSteamSnapshot SteamSnapshot(IReadOnlyList<ProtonToolView>? tools = null)
    {
        var steam = _steam();
        if (steam is null)
            return ProtonSteamSnapshot.Empty(false, null);
        HashSet<string>? mappingNames = null;
        if (tools is not null)
        {
            mappingNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var tool in tools)
                mappingNames.Add(tool.MappingName);
        }
        var games = new List<ProtonGameView>();
        var explicitApps = new Dictionary<string, List<uint>>(StringComparer.Ordinal);
        string? globalTool;
        try
        {
            globalTool = SteamLaunchConfigurationProbe.Inspect(
                steam.Root, 0, steam.Libraries).CompatTool;
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException or FormatException)
        {
            globalTool = null;
        }

        foreach (var app in steam.Apps)
        {
            if (app.IsSteamTool())
                continue;
            var configuration = SteamLaunchConfigurationProbe.Inspect(
                steam.Root, app.AppId, steam.Libraries);
            if (!configuration.CompatToolIsGlobal
                && !string.IsNullOrWhiteSpace(configuration.CompatTool))
            {
                if (!explicitApps.TryGetValue(configuration.CompatTool, out var ids))
                    explicitApps[configuration.CompatTool] = ids = [];
                ids.Add(app.AppId);
            }
            if (!SteamInstallState.IsPresent(app.InstallState))
                continue;
            var installed = configuration.CompatToolInstalled;
            if (installed != true
                && mappingNames is not null
                && !string.IsNullOrWhiteSpace(configuration.CompatTool)
                && mappingNames.Contains(configuration.CompatTool))
            {
                installed = true;
            }
            games.Add(new ProtonGameView(
                app.AppId,
                app.Name,
                app.InstallState,
                configuration.CompatTool,
                configuration.CompatToolIsGlobal,
                installed,
                configuration.LaunchOptions));
        }

        return new ProtonSteamSnapshot(
            true,
            steam.Root,
            new ProtonGamesView(
                true,
                steam.Root,
                games.OrderBy(game => game.Name, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(game => game.AppId)
                    .ToArray()),
            string.IsNullOrWhiteSpace(globalTool) ? null : globalTool,
            explicitApps.ToDictionary(
                pair => pair.Key,
                pair => (IReadOnlyList<uint>)pair.Value.ToArray(),
                StringComparer.Ordinal));
    }

    public static string MappingName(string folder)
    {
        if (folder.StartsWith("Proton - ", StringComparison.OrdinalIgnoreCase))
        {
            var suffix = folder["Proton - ".Length..];
            return "proton_" + Slug(suffix);
        }
        if (folder.StartsWith("Proton ", StringComparison.OrdinalIgnoreCase))
        {
            var rest = folder["Proton ".Length..].Trim();
            var match = Regex.Match(rest, @"^(\d+)(?:\.(\d+))?");
            if (match.Success)
            {
                var major = match.Groups[1].Value;
                var minor = match.Groups[2].Value;
                return "proton_" + major + (minor is "" or "0" ? "" : minor);
            }

            if (rest.Length == 0)
                return "proton";
            var name = Slug(rest);
            return "proton_" + name;
        }
        return folder;
    }

    /// <summary>The mapping name Steam sees for a tool directory. compatibilitytool.vdf wins
    /// when its internal name differs from the folder name; otherwise the folder rule applies.</summary>
    internal static string MappingNameFor(string path, string folder)
    {
        if (string.IsNullOrWhiteSpace(path))
            return MappingName(folder);
        var manifest = ReadCompatibilityManifest(Path.Combine(path, "compatibilitytool.vdf"));
        return manifest.InternalName ?? MappingName(folder);
    }

    internal readonly record struct CompatibilityToolManifest(
        string? InternalName,
        string? DisplayName,
        string? InstallPath);

    internal static CompatibilityToolManifest ReadCompatibilityManifest(string file)
    {
        if (!File.Exists(file))
            return default;
        try
        {
            var info = new FileInfo(file);
            if (info.Length > 64 * 1024)
                return default;
            var document = ProtonVdf.Parse(File.ReadAllText(file));
            var root = ProtonVdf.Object(document, "compatibilitytools");
            var tools = (root is null ? null : ProtonVdf.Object(root, "compat_tools"))
                ?? ProtonVdf.Object(document, "compat_tools");
            if (tools is null)
                return default;
            foreach (var pair in tools)
            {
                if (pair.Value is not IReadOnlyDictionary<string, object> body)
                    continue;
                var name = pair.Key.Trim();
                var display = ProtonVdf.String(body, "display_name")?.Trim();
                var install = ProtonVdf.String(body, "install_path")?.Trim();
                return new CompatibilityToolManifest(
                    IsSafeMappingName(name) ? name : null,
                    string.IsNullOrWhiteSpace(display) || display.Any(char.IsControl)
                        ? null
                        : display,
                    string.IsNullOrWhiteSpace(install) ? null : install);
            }
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException or FormatException or ArgumentException)
        {
            return default;
        }
        return default;
    }

    internal static bool IsSafeMappingName(string? value) =>
        !string.IsNullOrWhiteSpace(value)
        && value.Length <= 128
        && value is not ("." or "..")
        && value.All(character =>
            !char.IsControl(character) && character is not ('/' or '\\' or '"'));

    private static string? ReadVersionFile(string root)
    {
        var file = Path.Combine(root, "version");
        try
        {
            if (!File.Exists(file))
                return null;
            var info = new FileInfo(file);
            if (info.Length <= 0 || info.Length > 16 * 1024)
                return null;
            // Match Steam's own reader: the version file can hold a timestamp/token followed by
            // the human version; the final non-empty token is the version.
            var tokens = File.ReadAllText(file)
                .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length == 0)
                return null;
            var value = tokens[^1].Trim();
            return value.Length == 0 ? null : value;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? InferProvider(string folder, string mappingName, string displayName)
    {
        var text = string.Join('\n', folder, mappingName, displayName).ToLowerInvariant();
        if (text.Contains("luxtorpeda", StringComparison.Ordinal))
            return "luxtorpeda";
        if (text.Contains("cachyos", StringComparison.Ordinal))
            return "proton-cachyos";
        if (text.Contains("dw-proton", StringComparison.Ordinal)
            || text.Contains("dwproton", StringComparison.Ordinal))
            return "dw-proton";
        if (text.Contains("wineland", StringComparison.Ordinal)
            || text.Contains("salkim", StringComparison.Ordinal))
            return "proton-wineland";
        if (text.Contains("rtsp", StringComparison.Ordinal))
            return "proton-rtsp";
        if (text.Contains("proton-em", StringComparison.Ordinal)
            || text.Contains("proton em", StringComparison.Ordinal))
            return "proton-em";
        if (text.Contains("ge-proton", StringComparison.Ordinal)
            || text.Contains("proton-ge", StringComparison.Ordinal))
            return "proton-ge";
        return null;
    }

    private static string InferChannel(string folder, string mappingName, string displayName)
    {
        var text = string.Join('\n', folder, mappingName, displayName).ToLowerInvariant();
        return text.Contains("nightly", StringComparison.Ordinal)
            || text.Contains("preview", StringComparison.Ordinal)
            ? "preview"
            : "stable";
    }

    private static string? NormalizeArchitecture(string? value)
    {
        var normalized = ProtonArchitectures.Normalize(value);
        return ProtonArchitectures.IsKnown(normalized) ? normalized : null;
    }

    private static string? NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
        catch (Exception exception) when (exception is ArgumentException
            or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static bool IsToolDirectory(string directory) =>
        File.Exists(Path.Combine(directory, "proton"))
        || File.Exists(Path.Combine(directory, "compatibilitytool.vdf"))
        || (File.Exists(Path.Combine(directory, "toolmanifest.vdf"))
            && File.Exists(Path.Combine(directory, "compatibilitytool.vdf")));

    private static IEnumerable<string> SafeDirectories(string root)
    {
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            return [];
        try
        {
            return Directory.EnumerateDirectories(root)
                .Where(IsToolDirectory)
                .ToArray();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static string Slug(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var character in value)
        {
            if (char.IsAsciiLetterOrDigit(character))
                builder.Append(char.ToLowerInvariant(character));
        }
        return builder.Length == 0
            ? "custom"
            : builder.ToString();
    }
}
