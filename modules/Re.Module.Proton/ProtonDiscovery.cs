using System.Globalization;
using System.Text.RegularExpressions;
using Re.Steam;

namespace Re.Module.Proton;

/// <summary>Reads Proton builds Steam can see plus the tools this module installed. Discovery only
/// stats directories and version files; it never launches Proton or writes Steam's config.</summary>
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

    public IReadOnlyList<ProtonToolView> List()
    {
        var steam = _steam();
        var managed = _managed();
        var toolsRoot = _toolsRoot();
        var tools = new List<ProtonToolView>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var record in managed.Tools)
        {
            if (Add(tools, seen, record.Folder, "managed", record.Path, managed, record))
                continue;
        }

        foreach (var directory in SafeDirectories(toolsRoot))
        {
            var record = managed.Tools.FirstOrDefault(item => item.Folder.Equals(
                Path.GetFileName(directory), StringComparison.OrdinalIgnoreCase));
            Add(tools, seen, Path.GetFileName(directory), "custom", directory, managed, record);
        }

        foreach (var directory in ProtonPaths.SystemToolsRoots().SelectMany(SafeDirectories))
            Add(tools, seen, Path.GetFileName(directory), "system", directory, managed, null);

        if (steam is not null)
        {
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
                // CompatibilityToolMapping uses.
                var folder = Path.GetFileName(
                    Path.TrimEndingDirectorySeparator(app.InstallDirectory));
                Add(tools, seen, folder, "steam", app.InstallDirectory, managed, null);
            }
        }

        return tools
            .OrderBy(tool => tool.Source == "steam" ? 1 : 0)
            .ThenBy(tool => tool.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public ProtonToolView? Find(string selector)
    {
        var value = selector.Trim();
        return List().FirstOrDefault(tool =>
            tool.Name.Equals(value, StringComparison.OrdinalIgnoreCase)
            || tool.Folder.Equals(value, StringComparison.OrdinalIgnoreCase)
            || tool.MappingName.Equals(value, StringComparison.OrdinalIgnoreCase)
            || (tool.CatalogId is not null
                && tool.CatalogId.Equals(value, StringComparison.OrdinalIgnoreCase)));
    }

    public ProtonGamesView Games()
    {
        var steam = _steam();
        if (steam is null)
            return new ProtonGamesView(false, null, []);
        var games = new List<ProtonGameView>();
        foreach (var app in steam.Apps)
        {
            if (!SteamInstallState.IsPresent(app.InstallState) || IsTool(app.Name))
                continue;
            var configuration = SteamLaunchConfigurationProbe.Inspect(
                steam.Root, app.AppId, steam.Libraries);
            games.Add(new ProtonGameView(
                app.AppId,
                app.Name,
                app.InstallState,
                configuration.CompatTool,
                configuration.CompatToolIsGlobal,
                configuration.CompatToolInstalled));
        }
        return new ProtonGamesView(
            true,
            steam.Root,
            games.OrderBy(game => game.Name, StringComparer.OrdinalIgnoreCase).ToArray());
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

    private bool Add(
        List<ProtonToolView> tools,
        HashSet<string> seen,
        string folder,
        string source,
        string path,
        ProtonManagedState managed,
        ProtonManagedTool? record)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(path) || !seen.Add(folder))
            return false;

        var managedRecord = record ?? managed.Tools.FirstOrDefault(item =>
            item.Folder.Equals(folder, StringComparison.OrdinalIgnoreCase));
        tools.Add(new ProtonToolView(
            folder,
            folder,
            MappingName(folder),
            managedRecord is not null ? "managed" : source,
            ReadVersion(path),
            path,
            managedRecord is not null,
            managedRecord?.Id,
            managedRecord is not null && _catalog().UpdateAvailable(managedRecord),
            managedRecord?.Architecture ?? ProtonArchitectures.Host));
        return true;
    }

    private static string? ReadVersion(string root)
    {
        var file = Path.Combine(root, "version");
        if (!File.Exists(file))
            return null;
        try
        {
            var value = File.ReadAllText(file).Trim();
            return value.Length == 0 ? null : value;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static IEnumerable<string> SafeDirectories(string root)
    {
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            return [];
        try
        {
            return Directory.EnumerateDirectories(root)
                .Where(directory => File.Exists(Path.Combine(directory, "proton"))
                    || File.Exists(Path.Combine(directory, "compatibilitytool.vdf")))
                .ToArray();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static bool IsTool(string name) =>
        name.StartsWith("Proton", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("SteamLinuxRuntime", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("Steamworks", StringComparison.OrdinalIgnoreCase)
        || name.Equals("SteamVR", StringComparison.OrdinalIgnoreCase);

    private static string Slug(string value)
    {
        var builder = new System.Text.StringBuilder(value.Length);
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
