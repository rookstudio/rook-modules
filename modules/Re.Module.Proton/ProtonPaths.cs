using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Re.GameKit;
using Re.Module.Library.Runtime;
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

    /// <summary>The runtime catalog cache. An explicit overlay path still wins over this file;
    /// refresh refuses to write when the overlay is configured.</summary>
    internal static string CatalogCache(ModuleOptions options) =>
        Path.GetFullPath(options.Setting("RL_PROTON_CATALOG_CACHE")
            ?? Path.Combine(CacheRoot(options), "catalog.json"));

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

    private readonly object _sync = new();
    private ProtonCatalogFile _file = Load(options);

    public IReadOnlyList<ProtonCatalogEntry> Entries => _file.Entries;

    public string Source => _file.Source;

    /// <summary>The runtime cache written by <c>proton catalog refresh</c>.</summary>
    public string CachePath => ProtonPaths.CatalogCache(options);

    /// <summary>An explicit local catalog wins over the runtime cache and the embedded data.
    /// Refresh refuses to change a catalog the user pinned by configuration.</summary>
    public bool HasConfiguredOverride =>
        !string.IsNullOrWhiteSpace(options.Setting("RL_PROTON_CATALOG"));

    public ProtonCatalogEntry? Find(string id) => Entries.FirstOrDefault(entry =>
        entry.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

    /// <summary>The newest offer in the same provider, channel and architecture as
    /// <paramref name="entry"/>. Stable and preview channels move independently.</summary>
    public ProtonCatalogEntry? LatestFor(ProtonCatalogEntry entry) =>
        LatestFor(entry.Provider, entry.Channel, entry.Architecture)
        ?? entry;

    /// <summary>The newest offer for an explicit provider, channel and host architecture.
    /// An omitted architecture selects the architecture of the current process.</summary>
    public ProtonCatalogEntry? LatestFor(
        string provider,
        string channel,
        string? architecture = null)
    {
        var host = architecture is null
            ? ProtonArchitectures.Host
            : ProtonArchitectures.Normalize(architecture);
        if (!ProtonArchitectures.IsKnown(host))
            host = ProtonArchitectures.Host;
        return Entries.FirstOrDefault(candidate =>
            candidate.Provider.Equals(provider, StringComparison.OrdinalIgnoreCase)
            && candidate.Channel.Equals(channel, StringComparison.OrdinalIgnoreCase)
            && candidate.Architecture.Equals(host, StringComparison.OrdinalIgnoreCase))
            ?? Entries.FirstOrDefault(candidate =>
                candidate.Provider.Equals(provider, StringComparison.OrdinalIgnoreCase)
                && candidate.Channel.Equals(channel, StringComparison.OrdinalIgnoreCase)
                && ProtonArchitectures.IsCompatible(host, candidate.Architecture));
    }

    /// <summary>The newest offer for a managed record. Legacy records without explicit provider
    /// metadata fall back only when their id is a GE-Proton id; custom records are skipped.</summary>
    public ProtonCatalogEntry? LatestFor(ProtonManagedTool tool)
    {
        if (Find(tool.Id) is { } entry)
            return LatestExact(entry.Provider, entry.Channel, entry.Architecture) ?? entry;
        if (tool.Provider.Equals("proton-ge", StringComparison.OrdinalIgnoreCase)
            && !tool.Id.StartsWith("ge-proton-", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        return LatestExact(tool.Provider, tool.Channel, tool.Architecture);
    }

    private ProtonCatalogEntry? LatestExact(string provider, string channel, string architecture)
    {
        var normalized = ProtonArchitectures.Normalize(architecture);
        if (!ProtonArchitectures.IsKnown(normalized))
            return null;
        return Entries.FirstOrDefault(candidate =>
            candidate.Provider.Equals(provider, StringComparison.OrdinalIgnoreCase)
            && candidate.Channel.Equals(channel, StringComparison.OrdinalIgnoreCase)
            && candidate.Architecture.Equals(normalized, StringComparison.OrdinalIgnoreCase));
    }

    public bool UpdateAvailable(ProtonManagedTool tool)
    {
        var latest = LatestFor(tool);
        return latest is not null
            && (!latest.Id.Equals(tool.Id, StringComparison.OrdinalIgnoreCase)
                || !latest.Version.Equals(tool.Version, StringComparison.Ordinal)
                || !latest.Sha512.Equals(tool.Sha512, StringComparison.OrdinalIgnoreCase)
                || !latest.Architecture.Equals(
                    tool.Architecture, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Download or read one catalog document, verify its pinned SHA-512, validate every
    /// entry and atomically replace the runtime cache. The caller owns consent.</summary>
    public async Task<ProtonCatalogRefreshResult> RefreshAsync(
        string location,
        string sha512,
        bool localFile,
        CancellationToken ct)
    {
        if (HasConfiguredOverride)
        {
            throw new InvalidOperationException(
                "RL_PROTON_CATALOG is configured; the runtime cache is not used. "
                + "Update the configured file instead.");
        }

        var expected = NormalizeSha512(sha512);
        string path;
        if (localFile)
        {
            path = Path.GetFullPath(LibraryText.ExpandPath(location.Trim()));
            if (!File.Exists(path))
                throw new InvalidOperationException($"Catalog file '{path}' does not exist.");
            var actual = Convert.ToHexString(SHA512.HashData(File.ReadAllBytes(path)))
                .ToLowerInvariant();
            if (!actual.Equals(expected, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Catalog SHA-512 mismatch: expected {expected}, got {actual}.");
            }
        }
        else
        {
            try
            {
                path = await VerifiedArchive.DownloadAsync(
                    location.Trim(),
                    ProtonPaths.CacheRoot(options),
                    expected,
                    "sha512",
                    ct).ConfigureAwait(false);
            }
            catch (ArchiveFailure failure)
            {
                throw new InvalidOperationException(failure.Message, failure);
            }
        }

        var bytes = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
        var candidate = Parse(bytes, "runtime catalog");
        Directory.CreateDirectory(Path.GetDirectoryName(CachePath)!);
        await AtomicFile.WriteAsync(CachePath, bytes, ct: ct).ConfigureAwait(false);
        if (!localFile)
            DownloadedArchive.TryDelete(path);
        Reload();
        return new ProtonCatalogRefreshResult(
            false,
            CachePath,
            CachePath,
            candidate.Entries.Count,
            "Runtime catalog verified and cached.");
    }

    /// <summary>Removes the runtime cache and falls back to the embedded or configured catalog.
    /// Returns false when there was no cache to remove.</summary>
    public bool Reset()
    {
        if (HasConfiguredOverride)
        {
            throw new InvalidOperationException(
                "RL_PROTON_CATALOG is configured; there is no runtime cache to remove.");
        }

        var removed = false;
        if (File.Exists(CachePath))
        {
            File.Delete(CachePath);
            removed = true;
        }
        Reload();
        return removed;
    }

    /// <summary>Reloads after a write so the same instance backs discovery and commands.</summary>
    public void Reload()
    {
        var next = Load(options);
        lock (_sync)
            _file = next;
    }

    private static ProtonCatalogFile Load(ModuleOptions options)
    {
        var overridePath = options.Setting("RL_PROTON_CATALOG");
        if (!string.IsNullOrWhiteSpace(overridePath))
        {
            var path = Path.GetFullPath(overridePath);
            try
            {
                return ReadFile(path, path);
            }
            catch (Exception exception) when (exception is IOException
                or UnauthorizedAccessException or JsonException or InvalidOperationException)
            {
                throw new InvalidOperationException(
                    $"Could not read proton catalog '{path}': {exception.Message}", exception);
            }
        }

        var cachePath = ProtonPaths.CatalogCache(options);
        if (File.Exists(cachePath))
        {
            try
            {
                return ReadFile(cachePath, cachePath);
            }
            catch (Exception exception) when (exception is IOException
                or UnauthorizedAccessException or JsonException or InvalidOperationException)
            {
                // A damaged cache must not brick the module. The embedded pinned catalog is the
                // last-known-good fallback; a successful refresh replaces the cache.
                _ = exception;
                return ReadEmbedded();
            }
        }

        return ReadEmbedded();
    }

    private static ProtonCatalogFile ReadEmbedded()
    {
        using var stream = Assembly.GetExecutingAssembly()
            .GetManifestResourceStream("Re.Module.Proton.catalog.json")
            ?? throw new InvalidOperationException("The embedded proton catalog is missing.");
        var pinned = JsonSerializer.Deserialize<ProtonCatalogFile>(stream, Json)
            ?? throw new InvalidOperationException("The embedded proton catalog is empty.");
        return pinned with { Source = "pinned", Entries = Validate(pinned.Entries) };
    }

    private static ProtonCatalogFile ReadFile(string path, string source)
    {
        var bytes = File.ReadAllBytes(path);
        return Parse(bytes, source);
    }

    private static ProtonCatalogFile Parse(byte[] bytes, string source)
    {
        var file = JsonSerializer.Deserialize<ProtonCatalogFile>(bytes, Json);
        if (file is null || file.SchemaVersion != 1 || file.Entries is null)
            throw new InvalidOperationException("The catalog has an unsupported schema.");
        return file with { Source = source, Entries = Validate(file.Entries) };
    }

    private static string NormalizeSha512(string value)
    {
        var hash = value.Trim().ToLowerInvariant();
        if (hash.Length != 128 || !hash.All(char.IsAsciiHexDigit))
            throw new InvalidOperationException("SHA-512 must be 128 hexadecimal characters.");
        return hash;
    }

    private static IReadOnlyList<ProtonCatalogEntry> Validate(
        IReadOnlyList<ProtonCatalogEntry> entries)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var validated = new List<ProtonCatalogEntry>(entries.Count);
        foreach (var entry in entries)
        {
            if (!seen.Add(entry.Id))
                throw new InvalidOperationException($"Duplicate catalog id '{entry.Id}'.");
            var architecture = ProtonArchitectures.Normalize(entry.Architecture);
            var channel = entry.Channel.Trim().ToLowerInvariant();
            var provider = entry.Provider.Trim().ToLowerInvariant();
            if (!ProtonPaths.IsSafeToken(entry.Id)
                || !ProtonPaths.IsSafeToken(entry.Folder)
                || !ProtonPaths.IsSafeToken(provider)
                || string.IsNullOrWhiteSpace(entry.DisplayName)
                || channel is not ("stable" or "preview" or "legacy")
                || !ProtonArchitectures.IsKnown(architecture)
                || string.IsNullOrWhiteSpace(entry.Url)
                || string.IsNullOrWhiteSpace(entry.Sha512))
            {
                throw new InvalidOperationException(
                    "A catalog entry is missing id, folder, provider, channel, architecture, "
                    + "URL or hash.");
            }
            var sha = entry.Sha512.Trim().ToLowerInvariant();
            if (sha.Length != 128 || !sha.All(char.IsAsciiHexDigit))
            {
                throw new InvalidOperationException(
                    $"Catalog entry '{entry.Id}' has an invalid SHA-512.");
            }
            if (entry.Folder.Contains(Path.DirectorySeparatorChar)
                || entry.Folder.Contains(Path.AltDirectorySeparatorChar)
                || entry.Folder is "." or "..")
            {
                throw new InvalidOperationException($"Catalog folder '{entry.Folder}' is unsafe.");
            }
            string? releaseTag = ProtonReleaseTag.Normalize(entry.ReleaseTag)
                ?? ProtonReleaseTag.FromUrl(entry.Url);

            validated.Add(entry with
            {
                Provider = provider,
                Channel = channel,
                Architecture = architecture,
                Sha512 = sha,
                ReleaseTag = releaseTag,
            });
        }
        return validated;
    }

    private sealed record ProtonCatalogFile(
        int SchemaVersion,
        IReadOnlyList<ProtonCatalogEntry> Entries,
        string Source = "pinned");
}
