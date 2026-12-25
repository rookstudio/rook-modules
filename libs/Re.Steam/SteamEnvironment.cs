using System.Globalization;
using Re.GameKit;

namespace Re.Steam;

/// <summary>What discovery searched and found. Root is null when Steam is absent; the searched
/// list is still the useful diagnostic in that case.</summary>
public sealed record SteamDiscoveryReport(
    string? Root,
    IReadOnlyList<string> Searched,
    IReadOnlyList<string> Libraries,
    string Detail);

/// <summary>One app manifest that could not be read or safely resolved. A malformed optional
/// manifest is a diagnostic, not a reason to hide every other Steam app.</summary>
public sealed record SteamManifestIssue(uint AppId, string Path, string Detail);

/// <summary>Steam's on-disk view: the client root, every library it knows about, and the app
/// manifests a launcher asks for. Discovery never launches Steam and never writes to it.</summary>
public sealed class SteamEnvironment
{
    private static readonly TimeSpan DiscoveryCacheLifetime = TimeSpan.FromSeconds(4);
    private static readonly Lock DiscoveryCacheGate = new();
    private static readonly Dictionary<DiscoveryBaseKey, DiscoveryBaseEntry> BaseCache = new();
    private static readonly Dictionary<DiscoveryCacheKey, EnvironmentCacheEntry> EnvironmentCache = new();

    private readonly record struct DiscoveryBaseKey(
        string Root,
        string Home,
        string XdgDataHome,
        string ProgramFiles,
        TimeProvider Clock);

    private readonly record struct DiscoveryCacheKey(
        DiscoveryBaseKey Base,
        string Filter);

    private sealed record DiscoveryBaseEntry(
        TimeProvider Clock,
        DateTimeOffset At,
        IReadOnlyList<string> Searched,
        string? Root,
        IReadOnlyList<SteamLibrary> Libraries,
        string Detail);

    private sealed record EnvironmentCacheEntry(
        TimeProvider Clock,
        DateTimeOffset At,
        SteamEnvironment? Environment);

    private readonly Dictionary<uint, SteamApp> _apps;
    private readonly Lock _stateGate = new();
    private SteamClientState? _clientState;
    private SteamSessionState? _session;

    /// <summary>Use an admitted app manifest without granting a worker the whole Steam library.</summary>
    public static SteamEnvironment FromInstall(SteamApp app)
    {
        var root = app.LibraryRoot;
        var executable = FindExecutables(root, new SteamDiscoveryOptions(Root: root));
        return new SteamEnvironment(root, executable.Program, executable.IsFlatpak, null,
            [new SteamLibrary(root, Path.Combine(root, "steamapps"))], new() { [app.AppId] = app },
            [], [root], "Steam installation reported by the store provider.");
    }

    private SteamEnvironment(
        string root,
        string executable,
        bool isFlatpak,
        string? home,
        IReadOnlyList<SteamLibrary> libraries,
        Dictionary<uint, SteamApp> apps,
        IReadOnlyList<SteamManifestIssue> manifestIssues,
        IReadOnlyList<string> searchedRoots,
        string discoveryDetail)
    {
        Root = root;
        Executable = executable;
        IsFlatpak = isFlatpak;
        Home = home;
        Libraries = libraries;
        _apps = apps;
        ManifestIssues = manifestIssues;
        SearchedRoots = searchedRoots;
        DiscoveryDetail = discoveryDetail;
    }

    /// <summary>The Steam client directory that owns <c>steamapps</c>.</summary>
    public string Root { get; }

    /// <summary>The program a command must start: an absolute Steam executable or <c>flatpak</c>.</summary>
    public string Executable { get; }

    /// <summary>Whether <see cref="Executable"/> routes through the Flatpak client.</summary>
    public bool IsFlatpak { get; }

    /// <summary>The home directory discovery used, so client-state tests do not read the real user's
    /// pid file when a caller supplied a test home.</summary>
    public string? Home { get; }

    /// <summary>Every library, primary root first and duplicates removed.</summary>
    public IReadOnlyList<SteamLibrary> Libraries { get; }

    /// <summary>App manifests that were unreadable or resolved outside their library.</summary>
    public IReadOnlyList<SteamManifestIssue> ManifestIssues { get; }

    /// <summary>Every root shape discovery considered, in order. The chosen root is
    /// <see cref="Root"/>; this is the evidence a missing-Steam report can show.</summary>
    public IReadOnlyList<string> SearchedRoots { get; }

    /// <summary>A one-line explanation naming the chosen root and library count, or the searched
    /// roots when Steam was not found.</summary>
    public string DiscoveryDetail { get; }

    /// <summary>The client process state, read once per discovery snapshot without starting
    /// Steam. A status page asks for it once per Steam card; the client cannot change between
    /// those reads within one command.</summary>
    public SteamClientState ClientState
    {
        get
        {
            lock (_stateGate)
                return _clientState ??= SteamClientProbe.Inspect(Root, home: Home);
        }
    }

    /// <summary>Whether a remembered local login exists. Identity is deliberately not read:
    /// SteamID and account names are personal data and are not needed for launch or install.</summary>
    public SteamSessionState Session
    {
        get
        {
            lock (_stateGate)
                return _session ??= SteamSessionProbe.InspectWithoutIdentity(Root);
        }
    }

    /// <summary>Ownership cannot be proven from local Steam files; expose the honest unknown.</summary>
    public SteamOwnershipState Ownership => SteamOwnershipState.Unknown;

    /// <summary>The remembered user's launch options and Steam's compatibility-tool mapping for
    /// one app, read from the client's own files.</summary>
    public SteamLaunchConfiguration LaunchConfiguration(uint appId) =>
        SteamLaunchConfigurationProbe.Inspect(Root, appId, Libraries);

    /// <summary>The best locally cached image for an app, or null when Steam has not downloaded
    /// one. Logos win over capsules, headers, heroes and icons so a status page shows the game's
    /// own mark before a store banner.</summary>
    public SteamArtwork? Artwork(uint appId) => Artworks(appId).FirstOrDefault();

    /// <summary>Locally cached artwork, best first. Use the original file role and
    /// image dimensions to distinguish covers, wordmarks, scenes and icons.</summary>
    public IReadOnlyList<SteamArtwork> Artworks(uint appId)
    {
        var id = appId.ToString(CultureInfo.InvariantCulture);
        var cache = Path.Combine(Root, "appcache", "librarycache");
        var appCache = Path.Combine(cache, id);
        var artworks = new List<SteamArtwork>();
        var considered = new HashSet<string>(StringComparer.Ordinal);

        var files = Directory.Exists(appCache)
            ? EnumerateFilesSafe(appCache, "*")
            : [];
        var byName = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in files)
        {
            var name = Path.GetFileName(path);
            if (!byName.TryGetValue(name, out var matching))
                byName[name] = matching = [];
            matching.Add(path);
        }

        void Add(string path, string kind)
        {
            if (!considered.Add(path) || SteamArtworkProbe.ResolveRole(path, kind) is not { } role)
                return;
            artworks.Add(new SteamArtwork(path, role));
        }

        // Steam keeps the real library art under a content-hash directory rather than directly
        // beside the manifest; the named file inside is the stable part. Look the names up from
        // one recursive scan, then fall back to the legacy flat layout in the cache root.
        void AddNamed(string name, string kind)
        {
            if (!byName.TryGetValue(name, out var paths))
                return;
            foreach (var path in paths)
                Add(path, kind);
        }

        void AddFlat(string name, string kind) => Add(Path.Combine(cache, name), kind);

        AddNamed("logo.png", SteamArtworkKind.Logo);
        AddNamed("library_logo.png", SteamArtworkKind.Logo);
        AddFlat($"{id}_logo.png", SteamArtworkKind.Logo);

        AddNamed("library_600x900_2x.jpg", SteamArtworkKind.Capsule);
        AddNamed("library_600x900.jpg", SteamArtworkKind.Capsule);
        AddNamed("library_capsule_2x.jpg", SteamArtworkKind.Capsule);
        AddNamed("library_capsule.jpg", SteamArtworkKind.Capsule);
        AddFlat($"{id}_library_600x900.jpg", SteamArtworkKind.Capsule);
        AddFlat($"{id}_library_capsule.jpg", SteamArtworkKind.Capsule);

        AddNamed("library_header_2x.jpg", SteamArtworkKind.Header);
        AddNamed("library_header.jpg", SteamArtworkKind.Header);
        AddNamed("header_2x.jpg", SteamArtworkKind.Header);
        AddNamed("header.jpg", SteamArtworkKind.Header);
        AddFlat($"{id}_library_header_2x.jpg", SteamArtworkKind.Header);
        AddFlat($"{id}_library_header.jpg", SteamArtworkKind.Header);
        AddFlat($"{id}_header_2x.jpg", SteamArtworkKind.Header);
        AddFlat($"{id}_header.jpg", SteamArtworkKind.Header);

        AddNamed("library_hero_2x.jpg", SteamArtworkKind.Hero);
        AddNamed("library_hero.jpg", SteamArtworkKind.Hero);
        AddFlat($"{id}_library_hero_2x.jpg", SteamArtworkKind.Hero);
        AddFlat($"{id}_library_hero.jpg", SteamArtworkKind.Hero);
        AddFlat($"{id}_hero.jpg", SteamArtworkKind.Hero);

        AddFlat($"{id}_icon.jpg", SteamArtworkKind.Icon);
        AddFlat($"{id}_icon.png", SteamArtworkKind.Icon);

        // Older Steam clients and some CDN misses leave only a hash-named square icon beside the
        // manifest. Accept only a real square image there, never a blur, banner or placeholder.
        foreach (var path in files)
        {
            if (Path.GetFileName(path).Contains("blur", StringComparison.OrdinalIgnoreCase))
                continue;
            var extension = Path.GetExtension(path).ToLowerInvariant();
            if (extension is not (".png" or ".jpg" or ".jpeg"))
                continue;
            Add(path, SteamArtworkKind.Icon);
        }

        return artworks;
    }

    /// <summary>Every app manifest this environment read. A targeted discovery contains only the
    /// requested ids; <see cref="DiscoverAll"/> contains every manifest across the libraries.</summary>
    public IReadOnlyCollection<SteamApp> Apps => _apps.Values;

    /// <summary>Finds one app by id, or null when Steam has no manifest for it.</summary>
    public SteamApp? FindApp(uint appId) => _apps.GetValueOrDefault(appId);

    /// <summary>Every existing <c>workshop/content/&lt;appid&gt;</c> directory, across libraries.</summary>
    public IReadOnlyList<string> WorkshopContents(uint appId)
    {
        var paths = new List<string>();
        foreach (var library in Libraries)
        {
            var path = Path.Combine(
                library.SteamApps, "workshop", "content",
                appId.ToString(CultureInfo.InvariantCulture));
            if (Directory.Exists(path))
                paths.Add(path);
        }
        return paths;
    }

    /// <summary>The first <c>workshop/content/&lt;appid&gt;</c> directory that exists, or null.</summary>
    public string? WorkshopContent(uint appId) => WorkshopContents(appId).FirstOrDefault();

    /// <summary>Steam's recorded Workshop items for one app, read from the first library that has
    /// the app's workshop manifest. An app Steam has never downloaded Workshop content for is an
    /// empty state.</summary>
    public SteamWorkshopState WorkshopState(uint appId)
    {
        foreach (var library in Libraries)
        {
            var (state, _) = SteamWorkshopManifest.Read(library, appId);
            if (state is not null)
                return state;
        }
        return SteamWorkshopState.Empty(appId);
    }

    /// <summary>One downloaded Workshop item's root directory, or null. Every library is checked:
    /// Steam puts an item wherever its content directory already is, which is not always the first
    /// library that has the app.</summary>
    public string? WorkshopItem(uint appId, ulong itemId)
    {
        var name = itemId.ToString(CultureInfo.InvariantCulture);
        foreach (var content in WorkshopContents(appId))
        {
            var path = Path.Combine(content, name);
            if (Directory.Exists(path))
                return path;
        }
        return null;
    }

    /// <summary>Measures every locally recorded Workshop item for one app. The walk is explicit:
    /// status commands do not call it, because a large Workshop library is many files.</summary>
    public IReadOnlyList<SteamWorkshopIntegrity> WorkshopIntegrity(
        uint appId,
        CancellationToken ct = default)
    {
        var state = WorkshopState(appId);
        var results = new List<SteamWorkshopIntegrity>(state.Items.Count);
        foreach (var item in state.Items)
        {
            ct.ThrowIfCancellationRequested();
            results.Add(WorkshopIntegrity(appId, item.ItemId, item, ct));
        }
        return results;
    }

    /// <summary>Compares one Workshop item's recorded size with the bytes in its content directory.
    /// A missing record, missing directory or absent size is an explicit state, not an exception.</summary>
    public SteamWorkshopIntegrity WorkshopIntegrity(
        uint appId,
        ulong itemId,
        CancellationToken ct = default) =>
        WorkshopIntegrity(appId, itemId, WorkshopState(appId).Find(itemId), ct);

    private SteamWorkshopIntegrity WorkshopIntegrity(
        uint appId,
        ulong itemId,
        SteamWorkshopItem? recorded,
        CancellationToken ct)
    {
        if (recorded is null)
        {
            return new SteamWorkshopIntegrity(
                itemId,
                SteamWorkshopIntegrityState.Unknown,
                null,
                null,
                null,
                "Steam has no manifest record for this item.");
        }

        var path = WorkshopItem(appId, recorded.ItemId);
        if (path is null)
        {
            return new SteamWorkshopIntegrity(
                recorded.ItemId,
                SteamWorkshopIntegrityState.Missing,
                recorded.Size,
                null,
                null,
                "Steam recorded the item but its content directory is missing.");
        }
        if (recorded.Size <= 0)
        {
            return new SteamWorkshopIntegrity(
                recorded.ItemId,
                SteamWorkshopIntegrityState.Unknown,
                recorded.Size,
                null,
                path,
                "Steam recorded no size for this item.");
        }

        try
        {
            var actual = MeasureWorkshopItem(path, ct);
            if (actual == recorded.Size)
            {
                return new SteamWorkshopIntegrity(
                    recorded.ItemId,
                    SteamWorkshopIntegrityState.Complete,
                    recorded.Size,
                    actual,
                    path,
                    "Measured bytes match Steam's recorded size.");
            }
            return new SteamWorkshopIntegrity(
                recorded.ItemId,
                actual < recorded.Size
                    ? SteamWorkshopIntegrityState.Incomplete
                    : SteamWorkshopIntegrityState.Extra,
                recorded.Size,
                actual,
                path,
                actual < recorded.Size
                    ? "Fewer bytes are on disk than Steam recorded."
                    : "More bytes are on disk than Steam recorded.");
        }
        catch (Exception exception) when (exception is
            IOException or UnauthorizedAccessException)
        {
            return new SteamWorkshopIntegrity(
                recorded.ItemId,
                SteamWorkshopIntegrityState.Unknown,
                recorded.Size,
                null,
                path,
                "The item directory could not be measured: " + exception.Message);
        }
    }

    private static long MeasureWorkshopItem(string root, CancellationToken ct)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = false,
            AttributesToSkip = FileAttributes.ReparsePoint,
        };
        long total = 0;
        foreach (var file in Directory.EnumerateFiles(root, "*", options))
        {
            ct.ThrowIfCancellationRequested();
            total += new FileInfo(file).Length;
        }
        return total;
    }

    /// <summary>Discovers Steam from explicit options, the environment, or the usual Linux roots.
    /// Reads only the requested app manifests. Returns null when no <c>steamapps</c> directory
    /// exists. A short read-only cache keyed by normalized options and the app filter avoids
    /// repeating the same filesystem scan for every module that starts in the same command.</summary>
    public static SteamEnvironment? Discover(
        IReadOnlyCollection<uint> appIds,
        SteamDiscoveryOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(appIds);
        options ??= new SteamDiscoveryOptions();
        var ids = appIds.Distinct().Order().ToArray();
        var filter = ids.Length == 0
            ? "ids:"
            : "ids:" + string.Join(",", ids);
        return DiscoverCached(options, filter, libraries => ReadApps(libraries, ids));
    }

    /// <summary>Discovers Steam and reads every app manifest in every library, so a generic
    /// surface can list the installed library without naming games in advance. Returns null when
    /// Steam is absent.</summary>
    public static SteamEnvironment? DiscoverAll(SteamDiscoveryOptions? options = null)
    {
        options ??= new SteamDiscoveryOptions();
        return DiscoverCached(options, "all", ReadAllApps);
    }

    /// <summary>Clears the short discovery cache. Exposed internally for deterministic tests and
    /// for a host that wants a fresh read after changing its test machine.</summary>
    internal static void ClearDiscoveryCache()
    {
        lock (DiscoveryCacheGate)
        {
            BaseCache.Clear();
            EnvironmentCache.Clear();
        }
    }

    /// <summary>Removes every cached entry keyed by one normalized options value. Used by tests
    /// that change a temporary machine between two reads without waiting for the TTL.</summary>
    internal static void InvalidateDiscoveryCache(SteamDiscoveryOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var key = NormalizeCacheKey(options);
        lock (DiscoveryCacheGate)
        {
            BaseCache.Remove(key);
            foreach (var cached in EnvironmentCache
                .Where(pair => pair.Key.Base == key)
                .Select(pair => pair.Key)
                .ToArray())
            {
                EnvironmentCache.Remove(cached);
            }
        }
    }

    private static SteamEnvironment? DiscoverCached(
        SteamDiscoveryOptions options,
        string filter,
        Func<IReadOnlyList<SteamLibrary>, AppRead> readApps)
    {
        var clock = options.Clock ?? TimeProvider.System;
        var cacheKey = new DiscoveryCacheKey(NormalizeCacheKey(options), filter);
        lock (DiscoveryCacheGate)
        {
            if (EnvironmentCache.TryGetValue(cacheKey, out var cached)
                && IsFresh(cached.Clock, cached.At))
            {
                return cached.Environment;
            }
        }

        var baseEntry = ReadDiscoveryBase(options, out _);
        SteamEnvironment? environment = null;
        if (baseEntry.Root is { } root)
        {
            var executables = FindExecutables(root, options);
            var appRead = readApps(baseEntry.Libraries);
            environment = new SteamEnvironment(
                root,
                executables.Program,
                executables.IsFlatpak,
                options.Home,
                baseEntry.Libraries,
                appRead.Apps,
                appRead.Issues,
                baseEntry.Searched,
                baseEntry.Detail);
        }

        lock (DiscoveryCacheGate)
        {
            PruneCaches();
            EnvironmentCache[cacheKey] = new EnvironmentCacheEntry(
                clock, clock.GetUtcNow(), environment);
        }
        return environment;
    }

    private static DiscoveryBaseEntry ReadDiscoveryBase(
        SteamDiscoveryOptions options,
        out DiscoveryBaseKey key)
    {
        var clock = options.Clock ?? TimeProvider.System;
        key = NormalizeCacheKey(options);
        lock (DiscoveryCacheGate)
        {
            if (BaseCache.TryGetValue(key, out var cached)
                && IsFresh(cached.Clock, cached.At))
            {
                return cached;
            }
        }

        var searched = CandidateRoots(options);
        var root = searched.Select(NormalizeRoot).FirstOrDefault(candidate => candidate is not null);
        DiscoveryBaseEntry entry;
        if (root is null)
        {
            entry = new DiscoveryBaseEntry(
                clock,
                clock.GetUtcNow(),
                searched,
                null,
                [],
                $"Steam was not found; searched {searched.Count} root(s): "
                + string.Join(", ", searched));
        }
        else
        {
            var libraries = ReadLibraries(new SteamLibrary(root, Path.Combine(root, "steamapps")));
            entry = new DiscoveryBaseEntry(
                clock,
                clock.GetUtcNow(),
                searched,
                root,
                libraries,
                $"Steam root {root}; {libraries.Count} library root(s): "
                + string.Join(", ", libraries.Select(library => library.Root)));
        }

        lock (DiscoveryCacheGate)
        {
            PruneCaches();
            BaseCache[key] = entry;
        }
        return entry;
    }

    private static bool IsFresh(TimeProvider clock, DateTimeOffset at)
    {
        var now = clock.GetUtcNow();
        return now >= at && now - at < DiscoveryCacheLifetime;
    }

    private static DiscoveryBaseKey NormalizeCacheKey(SteamDiscoveryOptions options) =>
        new(
            NormalizeOptionPath(options.Root),
            NormalizeOptionPath(options.Home),
            NormalizeOptionPath(options.XdgDataHome),
            NormalizeOptionPath(options.ProgramFiles),
            options.Clock ?? TimeProvider.System);

    private static string NormalizeOptionPath(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;
        var trimmed = value.Trim();
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(trimmed));
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
        {
            return trimmed;
        }
    }

    private static void PruneCaches()
    {
        if (BaseCache.Count <= 64 && EnvironmentCache.Count <= 128)
            return;
        foreach (var pair in BaseCache
            .Where(pair => !IsFresh(pair.Value.Clock, pair.Value.At))
            .Select(pair => pair.Key)
            .ToArray())
        {
            BaseCache.Remove(pair);
        }
        foreach (var pair in EnvironmentCache
            .Where(pair => !IsFresh(pair.Value.Clock, pair.Value.At))
            .Select(pair => pair.Key)
            .ToArray())
        {
            EnvironmentCache.Remove(pair);
        }
        if (BaseCache.Count > 256)
            BaseCache.Clear();
        if (EnvironmentCache.Count > 512)
            EnvironmentCache.Clear();
    }

    /// <summary>Describes discovery even when Steam is absent, so a status or doctor report can
    /// name the roots it tried without pretending the client exists.</summary>
    public static SteamDiscoveryReport Describe(SteamDiscoveryOptions? options = null)
    {
        options ??= new SteamDiscoveryOptions();
        var entry = ReadDiscoveryBase(options, out _);
        return new SteamDiscoveryReport(
            entry.Root,
            entry.Searched,
            entry.Libraries.Select(library => library.Root).ToArray(),
            entry.Detail);
    }

    /// <summary>Finds the Steam root without reading app manifests. Exposed for a status report
    /// that must work before any app is installed.</summary>
    public static string? FindRoot(SteamDiscoveryOptions? options = null)
    {
        options ??= new SteamDiscoveryOptions();
        return CandidateRoots(options)
            .Select(NormalizeRoot)
            .FirstOrDefault(candidate => candidate is not null);
    }

    /// <summary>The ordered path shapes discovery tries. Exposed so a diagnostic can show the same
    /// list the search used, rather than a second hand-maintained copy.</summary>
    public static IReadOnlyList<string> CandidateRoots(SteamDiscoveryOptions? options = null)
    {
        options ??= new SteamDiscoveryOptions();
        if (!string.IsNullOrWhiteSpace(options.Root))
            return [options.Root];

        var home = options.Home;
        if (string.IsNullOrWhiteSpace(home))
            home = Environment.GetEnvironmentVariable("HOME");
        if (string.IsNullOrWhiteSpace(home))
            home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        var data = options.XdgDataHome;
        if (string.IsNullOrWhiteSpace(data))
            data = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        if (string.IsNullOrWhiteSpace(data) && !string.IsNullOrWhiteSpace(home))
            data = Path.Combine(home, ".local", "share");

        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(home))
        {
            candidates.Add(Path.Combine(home, ".steam", "steam"));
            candidates.Add(Path.Combine(home, ".steam", "root"));
            candidates.Add(Path.Combine(
                home, "snap", "steam", "common", ".local", "share", "Steam"));
            candidates.Add(Path.Combine(
                home, ".var", "app", "com.valvesoftware.Steam", ".local", "share", "Steam"));
            candidates.Add(Path.Combine(
                home, "Library", "Application Support", "Steam"));
        }
        if (!string.IsNullOrWhiteSpace(data))
            candidates.Add(Path.Combine(data, "Steam"));

        var programFiles = options.ProgramFiles;
        if (string.IsNullOrWhiteSpace(programFiles) && OperatingSystem.IsWindows())
            programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!string.IsNullOrWhiteSpace(programFiles))
            candidates.Add(Path.Combine(programFiles, "Steam"));

        return candidates;
    }

    private static string Canonical(string path)
    {
        try
        {
            var target = Directory.ResolveLinkTarget(path, returnFinalTarget: true);
            var canonical = target is { } resolved && Directory.Exists(resolved.FullName)
                ? Path.GetFullPath(resolved.FullName)
                : Path.GetFullPath(path);
            return Path.TrimEndingDirectorySeparator(canonical);
        }
        catch (Exception exception) when (exception is
            IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException)
        {
            return path;
        }
    }

    private static string? NormalizeRoot(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
        {
            return null;
        }

        if (Directory.Exists(Path.Combine(full, "steamapps")))
            return Canonical(full);

        // Some callers point at steamapps directly, or at a symlinked root whose target is a
        // steamapps directory. Accept both without making the caller guess.
        if (string.Equals(Path.GetFileName(full), "steamapps", StringComparison.OrdinalIgnoreCase)
            && Directory.Exists(full))
        {
            return Directory.GetParent(full) is { } parent ? Canonical(parent.FullName) : null;
        }

        return null;
    }

    private static IReadOnlyList<SteamLibrary> ReadLibraries(SteamLibrary primary)
    {
        var libraries = new List<SteamLibrary> { primary };
        // NormalizeRoot resolves only the library boundary. Keep game and manifest
        // descendants untouched so callers can still reject links inside a library.
        var seen = new HashSet<string>(StringComparer.Ordinal) { primary.Root };
        var file = Path.Combine(primary.SteamApps, "libraryfolders.vdf");
        if (!File.Exists(file))
            return libraries;

        try
        {
            var document = ValveKeyValues.Parse(RegularFile.ReadAllText(file));
            var folders = ValveKeyValues.Object(document, "libraryfolders") ?? document;
            foreach (var (key, raw) in folders)
            {
                var path = raw as string;
                if (raw is IReadOnlyDictionary<string, object> entry)
                    path = ValveKeyValues.String(entry, "path");
                if (string.IsNullOrWhiteSpace(path)
                    || (!int.TryParse(key, out _)
                        && !string.Equals(key, "path", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(key, "contentid", StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                var normalized = NormalizeRoot(path);
                if (normalized is null || !seen.Add(normalized))
                    continue;
                libraries.Add(new SteamLibrary(
                    normalized, Path.Combine(normalized, "steamapps")));
            }
        }
        catch (Exception exception) when (exception is
            IOException or UnauthorizedAccessException or FormatException)
        {
            // A corrupt optional library list must not hide the primary library.
        }
        return libraries;
    }

    private static IReadOnlyList<string> EnumerateFilesSafe(string directory, string pattern)
    {
        try
        {
            return Directory.EnumerateFiles(directory, pattern, SearchOption.AllDirectories)
                .OrderBy(path => path, StringComparer.Ordinal)
                .ToArray();
        }
        catch (Exception exception) when (exception is
            IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static AppRead ReadApps(
        IReadOnlyList<SteamLibrary> libraries,
        IReadOnlyCollection<uint> appIds)
    {
        var apps = new Dictionary<uint, SteamApp>();
        var issues = new List<SteamManifestIssue>();
        foreach (var library in libraries)
        {
            foreach (var appId in appIds.Distinct())
            {
                if (apps.ContainsKey(appId))
                    continue;
                ReadApp(library, appId, apps, issues);
            }
        }
        return new AppRead(apps, issues);
    }

    private static AppRead ReadAllApps(IReadOnlyList<SteamLibrary> libraries)
    {
        var apps = new Dictionary<uint, SteamApp>();
        var issues = new List<SteamManifestIssue>();
        foreach (var library in libraries)
        {
            try
            {
                foreach (var manifest in Directory.EnumerateFiles(
                    library.SteamApps, "appmanifest_*.acf"))
                {
                    var fileName = Path.GetFileNameWithoutExtension(manifest);
                    if (!fileName.StartsWith("appmanifest_", StringComparison.Ordinal)
                        || !uint.TryParse(
                            fileName.AsSpan("appmanifest_".Length),
                            NumberStyles.None,
                            CultureInfo.InvariantCulture,
                            out var appId))
                    {
                        continue;
                    }
                    if (!apps.ContainsKey(appId))
                        ReadApp(library, appId, apps, issues);
                }
            }
            catch (Exception exception) when (exception is
                IOException or UnauthorizedAccessException)
            {
                // One unreadable library must not hide the manifests of the others.
            }
        }
        return new AppRead(apps, issues);
    }

    private static void ReadApp(
        SteamLibrary library,
        uint appId,
        Dictionary<uint, SteamApp> apps,
        List<SteamManifestIssue> issues)
    {
        var manifest = Path.Combine(
            library.SteamApps,
            $"appmanifest_{appId.ToString(CultureInfo.InvariantCulture)}.acf");
        if (!File.Exists(manifest))
            return;

        try
        {
            var document = ValveKeyValues.Parse(RegularFile.ReadAllText(manifest));
            var state = ValveKeyValues.Object(document, "AppState") ?? document;
            var installDir = ValveKeyValues.String(state, "installdir");
            var name = ValveKeyValues.String(state, "name") ?? $"App {appId}";
            var common = Path.Combine(library.SteamApps, "common");
            string? install = null;
            if (string.IsNullOrWhiteSpace(installDir))
            {
                issues.Add(new SteamManifestIssue(
                    appId, manifest, "manifest has no installdir"));
            }
            else
            {
                try
                {
                    install = Path.GetFullPath(Path.Combine(common, installDir));
                    var comparison = OperatingSystem.IsWindows()
                        ? StringComparison.OrdinalIgnoreCase
                        : StringComparison.Ordinal;
                    if (!install.StartsWith(
                        Path.GetFullPath(common) + Path.DirectorySeparatorChar,
                        comparison))
                    {
                        issues.Add(new SteamManifestIssue(
                            appId, manifest, "install directory escapes its Steam library"));
                        install = null;
                    }
                }
                catch (Exception exception) when (exception is
                    ArgumentException or NotSupportedException)
                {
                    issues.Add(new SteamManifestIssue(
                        appId, manifest, "install directory is invalid"));
                }
            }

            var flags = ParseFlags(ValveKeyValues.String(state, "StateFlags"));
            var updated = ParseUnixTime(
                ValveKeyValues.String(state, "LastUpdated"));
            var targetBuild = ValveKeyValues.String(state, "TargetBuildID");
            var betaKey = ValveKeyValues.String(
                ValveKeyValues.Object(state, "UserConfig"), "BetaKey");
            apps[appId] = new SteamApp(
                appId,
                name,
                install ?? common,
                library.Root,
                ValveKeyValues.String(state, "buildid"),
                updated,
                (flags & 4) != 0 && install is not null
                    && Directory.Exists(install),
                flags)
            {
                Transfer = ParseTransfer(state),
                SizeOnDisk = ParseLong(ValveKeyValues.String(state, "SizeOnDisk")),
                TargetBuildId = long.TryParse(
                    targetBuild, NumberStyles.Integer, CultureInfo.InvariantCulture, out var target)
                    && target > 0
                        ? targetBuild
                        : null,
                InstalledDepots = ParseInstalledDepots(state),
                SharedDepots = ParseSharedDepots(state),
                BetaKey = string.IsNullOrWhiteSpace(betaKey) ? null : betaKey,
            };
        }
        catch (Exception exception) when (exception is
            IOException or UnauthorizedAccessException or FormatException
            or ArgumentException or NotSupportedException)
        {
            issues.Add(new SteamManifestIssue(appId, manifest, exception.Message));
        }
    }

    private sealed record AppRead(
        Dictionary<uint, SteamApp> Apps,
        IReadOnlyList<SteamManifestIssue> Issues);

    private static ExecutableChoice FindExecutables(
        string root,
        SteamDiscoveryOptions options)
    {
        var isFlatpak = root.Contains(
            Path.Combine(".var", "app", "com.valvesoftware.Steam"),
            StringComparison.Ordinal);
        if (isFlatpak)
            return new ExecutableChoice("flatpak", true);

        var candidates = OperatingSystem.IsWindows()
            ? new[]
            {
                Path.Combine(root, "steam.exe"),
                Path.Combine(root, "..", "steam.exe"),
            }
            : OperatingSystem.IsMacOS()
                ? new[]
                {
                    Path.Combine(root, "Steam.app", "Contents", "MacOS", "steam_osx"),
                    Path.Combine(root, "..", "Steam.app", "Contents", "MacOS", "steam_osx"),
                    "/Applications/Steam.app/Contents/MacOS/steam_osx",
                }
                : new[]
                {
                    "/usr/bin/steam",
                    "/usr/games/steam",
                    Path.Combine(root, "steam.sh"),
                    Path.Combine(root, "..", "steam.sh"),
                };

        foreach (var candidate in candidates)
        {
            var full = Path.GetFullPath(candidate);
            if (File.Exists(full))
                return new ExecutableChoice(full, false);
        }

        // A Steam root without a visible wrapper is still usable when `steam` is on PATH.
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(directory, "steam");
            if (File.Exists(candidate))
                return new ExecutableChoice(candidate, false);
        }

        return new ExecutableChoice(string.Empty, false);
    }

    private static int ParseFlags(string? value) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : 0;

    private static long? ParseLong(string? value) =>
        long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;

    private static IReadOnlyList<SteamDepot> ParseInstalledDepots(
        IReadOnlyDictionary<string, object> state)
    {
        var section = ValveKeyValues.Object(state, "InstalledDepots");
        if (section is null)
            return [];
        var depots = new List<SteamDepot>();
        foreach (var (key, value) in section)
        {
            if (!uint.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var depotId)
                || value is not IReadOnlyDictionary<string, object> entry)
            {
                continue;
            }
            var dlc = ValveKeyValues.String(entry, "dlcappid");
            depots.Add(new SteamDepot(
                depotId,
                ValveKeyValues.String(entry, "manifest"),
                ParseLong(ValveKeyValues.String(entry, "size")),
                uint.TryParse(dlc, NumberStyles.None, CultureInfo.InvariantCulture, out var dlcAppId)
                    ? dlcAppId
                    : null));
        }
        return depots.OrderBy(depot => depot.DepotId).ToArray();
    }

    private static IReadOnlyList<SteamSharedDepot> ParseSharedDepots(
        IReadOnlyDictionary<string, object> state)
    {
        var section = ValveKeyValues.Object(state, "SharedDepots");
        if (section is null)
            return [];
        var depots = new List<SteamSharedDepot>();
        foreach (var (key, value) in section)
        {
            if (!uint.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var depotId)
                || value is not string appText
                || !uint.TryParse(
                    appText, NumberStyles.None, CultureInfo.InvariantCulture, out var appId))
            {
                continue;
            }
            depots.Add(new SteamSharedDepot(depotId, appId));
        }
        return depots.OrderBy(depot => depot.DepotId).ToArray();
    }

    private static SteamTransferProgress? ParseTransfer(
        IReadOnlyDictionary<string, object> state)
    {
        var downloaded = ParseLong(ValveKeyValues.String(state, "BytesDownloaded")) ?? 0;
        var toDownload = ParseLong(ValveKeyValues.String(state, "BytesToDownload")) ?? 0;
        var staged = ParseLong(ValveKeyValues.String(state, "BytesStaged")) ?? 0;
        var toStage = ParseLong(ValveKeyValues.String(state, "BytesToStage")) ?? 0;
        return downloaded == 0 && toDownload == 0 && staged == 0 && toStage == 0
            ? null
            : new SteamTransferProgress(downloaded, toDownload, staged, toStage);
    }

    private static DateTimeOffset? ParseUnixTime(string? value)
    {
        if (!long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture,
            out var seconds))
            return null;
        try
        {
            return DateTimeOffset.FromUnixTimeSeconds(seconds);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private sealed record ExecutableChoice(string Program, bool IsFlatpak);
}
