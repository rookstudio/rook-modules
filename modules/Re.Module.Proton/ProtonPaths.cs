using System.Reflection;
using System.Text;
using System.Text.Json;
using Re.GameKit;
using Re.Module.Sdk;
using Re.Steam;

namespace Re.Module.Proton;

internal static class ProtonPaths
{
    internal static string ToolsRoot(ModuleOptions options, SteamEnvironment? steam)
    {
        var configured = options.Setting("RL_PROTON_TOOLS");
        if (!string.IsNullOrWhiteSpace(configured))
            return Path.GetFullPath(configured);
        if (string.IsNullOrWhiteSpace(steam?.Root))
            return string.Empty;

        var root = steam.Root;
        var marker = Path.Combine(".var", "app", "com.valvesoftware.Steam");
        var index = root.IndexOf(marker, StringComparison.Ordinal);
        if (index >= 0)
        {
            var data = Path.Combine(root[..index], marker, "data", "Steam");
            if (Directory.Exists(data))
                return Path.Combine(data, "compatibilitytools.d");
        }
        return Path.Combine(root, "compatibilitytools.d");
    }

    internal static string StateRoot(ModuleOptions options) =>
        Path.GetFullPath(options.Setting("RL_PROTON_STATE")
            ?? Path.Combine(Xdg("XDG_DATA_HOME", ".local/share"), "rook", "proton"));

    internal static string CacheRoot(ModuleOptions options) =>
        Path.GetFullPath(options.Setting("RL_PROTON_CACHE")
            ?? Path.Combine(Xdg("XDG_CACHE_HOME", ".cache"), "rook", "proton"));

    internal static string StateFile(ModuleOptions options) =>
        Path.Combine(StateRoot(options), "managed.json");

    internal static bool IsSafeToken(string value) =>
        value.Length is > 0 and <= 64
        && char.IsAsciiLetterOrDigit(value[0])
        && value.All(character =>
            char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-');

    internal static IEnumerable<string> SystemToolsRoots()
    {
        yield return "/usr/share/steam/compatibilitytools.d";
        yield return "/usr/local/share/steam/compatibilitytools.d";
    }

    private static string Xdg(string name, string fallback)
    {
        var value = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(value)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), fallback)
            : value;
    }
}

internal sealed class ProtonStateStore(ModuleOptions options)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    public string Path => ProtonPaths.StateFile(options);

    public ProtonManagedState Read()
    {
        if (!File.Exists(Path))
            return ProtonManagedState.Empty;
        try
        {
            var state = JsonSerializer.Deserialize<ProtonManagedState>(
                File.ReadAllText(Path), Json);
            if (state is null || state.SchemaVersion > ProtonManagedState.CurrentSchemaVersion)
                return ProtonManagedState.Empty;
            return state with { Tools = state.Tools.ToArray() };
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException or JsonException)
        {
            return ProtonManagedState.Empty;
        }
    }

    public async Task WriteAsync(ProtonManagedState state, CancellationToken ct)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(state, Json));
        await AtomicFile.WriteAsync(Path, bytes, ct: ct).ConfigureAwait(false);
    }
}

internal sealed class ProtonCatalog(ModuleOptions options)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly ProtonCatalogFile _file = Load(options);

    public IReadOnlyList<ProtonCatalogEntry> Entries => _file.Entries;

    public string Source => _file.Source;

    public ProtonCatalogEntry? Find(string id) => Entries.FirstOrDefault(entry =>
        entry.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

    /// <summary>The newest offer in the same provider and channel as <paramref name="entry"/>.
    /// Stable and preview channels move independently.</summary>
    public ProtonCatalogEntry? LatestFor(ProtonCatalogEntry entry) =>
        Entries.FirstOrDefault(candidate =>
            candidate.Provider.Equals(entry.Provider, StringComparison.OrdinalIgnoreCase)
            && candidate.Channel.Equals(entry.Channel, StringComparison.OrdinalIgnoreCase))
        ?? entry;

    /// <summary>The newest offer for an explicit provider and channel.</summary>
    public ProtonCatalogEntry? LatestFor(string provider, string channel) =>
        Entries.FirstOrDefault(candidate =>
            candidate.Provider.Equals(provider, StringComparison.OrdinalIgnoreCase)
            && candidate.Channel.Equals(channel, StringComparison.OrdinalIgnoreCase));

    /// <summary>The newest offer for a managed record. Legacy records without explicit provider
    /// metadata fall back only when their id is a GE-Proton id; custom records are skipped.</summary>
    public ProtonCatalogEntry? LatestFor(ProtonManagedTool tool)
    {
        if (Find(tool.Id) is { } entry)
            return LatestFor(entry);
        if (tool.Provider.Equals("proton-ge", StringComparison.OrdinalIgnoreCase)
            && !tool.Id.StartsWith("ge-proton-", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        return LatestFor(tool.Provider, tool.Channel);
    }

    public bool UpdateAvailable(ProtonManagedTool tool)
    {
        var latest = LatestFor(tool);
        return latest is not null
            && (!latest.Id.Equals(tool.Id, StringComparison.OrdinalIgnoreCase)
                || !latest.Version.Equals(tool.Version, StringComparison.Ordinal)
                || !latest.Sha512.Equals(tool.Sha512, StringComparison.OrdinalIgnoreCase));
    }

    private static ProtonCatalogFile Load(ModuleOptions options)
    {
        var overridePath = options.Setting("RL_PROTON_CATALOG");
        if (!string.IsNullOrWhiteSpace(overridePath))
        {
            var path = System.IO.Path.GetFullPath(overridePath);
            try
            {
                var file = JsonSerializer.Deserialize<ProtonCatalogFile>(
                    File.ReadAllText(path), Json);
                if (file is null)
                    throw new InvalidOperationException("Catalog is empty.");
                return file with { Source = path, Entries = Validate(file.Entries) };
            }
            catch (Exception exception) when (exception is IOException
                or UnauthorizedAccessException or JsonException or InvalidOperationException)
            {
                throw new InvalidOperationException(
                    $"Could not read proton catalog '{path}': {exception.Message}", exception);
            }
        }

        using var stream = Assembly.GetExecutingAssembly()
            .GetManifestResourceStream("Re.Module.Proton.catalog.json")
            ?? throw new InvalidOperationException("The embedded proton catalog is missing.");
        var pinned = JsonSerializer.Deserialize<ProtonCatalogFile>(stream, Json)
            ?? throw new InvalidOperationException("The embedded proton catalog is empty.");
        return pinned with { Source = "pinned", Entries = Validate(pinned.Entries) };
    }

    private static IReadOnlyList<ProtonCatalogEntry> Validate(
        IReadOnlyList<ProtonCatalogEntry> entries)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            if (!seen.Add(entry.Id))
                throw new InvalidOperationException($"Duplicate catalog id '{entry.Id}'.");
            if (!ProtonPaths.IsSafeToken(entry.Id)
                || !ProtonPaths.IsSafeToken(entry.Folder)
                || !ProtonPaths.IsSafeToken(entry.Provider)
                || entry.Channel is not ("stable" or "preview" or "legacy")
                || string.IsNullOrWhiteSpace(entry.Url)
                || string.IsNullOrWhiteSpace(entry.Sha512))
            {
                throw new InvalidOperationException(
                    "A catalog entry is missing id, folder, provider, channel, URL or hash.");
            }
            if (entry.Folder.Contains(Path.DirectorySeparatorChar)
                || entry.Folder.Contains(Path.AltDirectorySeparatorChar)
                || entry.Folder is "." or "..")
            {
                throw new InvalidOperationException($"Catalog folder '{entry.Folder}' is unsafe.");
            }
        }
        return entries;
    }

    private sealed record ProtonCatalogFile(
        int SchemaVersion,
        IReadOnlyList<ProtonCatalogEntry> Entries,
        string Source = "pinned");
}
