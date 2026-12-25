using System.Globalization;
using Re.Product;
using Re.Steam;

namespace Re.Module.Steam;

/// <summary>The Steam provider's generic store integration. It owns every Steam-specific fact the
/// generic store seam needs: app discovery and its short cache, the client handoff, the Steam
/// identity variables, the Proton compatibility prefix and Steam's screenshot layout.</summary>
internal sealed class SteamStoreIntegration : IStoreIntegration
{
    internal const string KindName = "steam";
    private static readonly TimeSpan DiscoveryLifetime = TimeSpan.FromSeconds(3);
    private static readonly string[] ScreenshotExtensions = [".png", ".jpg", ".jpeg"];

    private readonly SteamDiscoveryOptions _options;
    private readonly TimeProvider _time;
    private readonly ISteamCommandRunner? _runner;
    private readonly Lock _gate = new();
    private SteamEnvironment? _environment;
    private HashSet<uint> _loadedIds = [];
    private DateTimeOffset? _refreshedAt;

    internal SteamStoreIntegration(
        SteamDiscoveryOptions options,
        TimeProvider? time = null,
        ISteamCommandRunner? runner = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _time = time ?? options.Clock ?? TimeProvider.System;
        _options = options with { Clock = _time };
        _runner = runner;
    }

    /// <summary>A convenience constructor for callers that already hold the settings values.</summary>
    internal SteamStoreIntegration(
        string? root,
        string? home = null,
        TimeProvider? time = null,
        ISteamCommandRunner? runner = null)
        : this(new SteamDiscoveryOptions(Root: root, Home: home), time, runner)
    {
    }

    /// <inheritdoc />
    public string Kind => KindName;

    /// <inheritdoc />
    public string DisplayName => "Steam";

    /// <inheritdoc />
    public string InstallEvidenceKind => "steam-appmanifest";

    /// <inheritdoc />
    public bool IsAvailable => EnvironmentFor([]) is not null;

    /// <inheritdoc />
    public string? Root => EnvironmentFor([])?.Root;

    /// <inheritdoc />
    public IReadOnlyList<string> LibraryContentRoots =>
        EnvironmentFor([])?.Libraries.Select(library => library.SteamApps).ToArray() ?? [];

    /// <inheritdoc />
    public IReadOnlyList<StoreApp> Discover(IReadOnlyCollection<string> appIds)
    {
        ArgumentNullException.ThrowIfNull(appIds);
        var requested = new List<uint>(appIds.Count);
        foreach (var appId in appIds)
        {
            if (TryParseId(appId, out var parsed))
                requested.Add(parsed);
        }
        if (requested.Count == 0)
            return [];
        var environment = EnvironmentFor(requested.Distinct().ToArray());
        if (environment is null)
            return [];
        var apps = new List<StoreApp>(requested.Count);
        var seen = new HashSet<uint>();
        foreach (var id in requested)
        {
            if (!seen.Add(id) || environment.FindApp(id) is not { } app)
                continue;
            apps.Add(ToStoreApp(app));
        }
        return apps;
    }

    /// <inheritdoc />
    public StoreApp? FindApp(string appId)
    {
        if (!TryParseId(appId, out var parsed))
            return null;
        var environment = EnvironmentFor([parsed]);
        return environment?.FindApp(parsed) is { } app ? ToStoreApp(app) : null;
    }

    /// <inheritdoc />
    public StoreLaunchCommand BuildLaunchCommand(StoreLaunchRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!TryParseId(request.AppId, out var appId))
        {
            throw new InvalidOperationException(
                $"Steam app id '{request.AppId}' is not numeric.");
        }
        var environment = EnvironmentFor([appId])
            ?? throw new InvalidOperationException("The Steam client was not found.");
        var client = new SteamClient(environment, _runner);
        var spec = client.LaunchSpec(appId, request.Arguments);
        return new StoreLaunchCommand(spec.Program, spec.Arguments);
    }

    /// <inheritdoc />
    public async Task<StoreLaunchResult> LaunchAsync(
        StoreLaunchRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!TryParseId(request.AppId, out var appId))
        {
            return new StoreLaunchResult(
                false,
                "steam.invalid-app-id",
                $"Steam app id '{request.AppId}' is not numeric.");
        }
        var environment = EnvironmentFor([appId]);
        if (environment is null)
        {
            return new StoreLaunchResult(
                false,
                "steam.steam-missing",
                "The Steam client was not found.");
        }
        var client = new SteamClient(environment, _runner);
        var result = await client.LaunchAsync(appId, request.Arguments, ct).ConfigureAwait(false);
        return new StoreLaunchResult(
            result.Started,
            result.Started ? null : "steam.launch-refused",
            result.Started ? null : result.Error,
            result.Output,
            result.ExitCode);
    }

    /// <inheritdoc />
    public IReadOnlyDictionary<string, string> LaunchEnvironment(StoreApp app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["SteamAppId"] = app.Id,
            ["SteamGameId"] = app.Id,
        };
    }

    /// <inheritdoc />
    public string? CompatibilityPrefix(StoreApp app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var libraryRoot = app.LibraryRoot;
        if (string.IsNullOrWhiteSpace(libraryRoot) || !TryParseId(app.Id, out _))
            return null;
        return Path.Combine(
            libraryRoot,
            "steamapps",
            "compatdata",
            app.Id,
            "pfx");
    }

    /// <inheritdoc />
    public IReadOnlyList<CaptureRoot> CaptureRoots(string appId, string? instanceId = null)
    {
        if (!TryParseId(appId, out var parsed))
            return [];
        var root = Root;
        if (string.IsNullOrWhiteSpace(root))
            return [];
        var userdata = Path.Combine(root, "userdata");
        if (!Directory.Exists(userdata))
            return [];
        IReadOnlyList<string> accounts;
        try
        {
            accounts = Directory.EnumerateDirectories(userdata)
                .OrderBy(path => path, StringComparer.Ordinal)
                .ToArray();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return [];
        }

        var target = instanceId ?? ContentInstanceIds.Single;
        var roots = new List<CaptureRoot>();
        foreach (var account in accounts)
        {
            var path = Path.Combine(
                account,
                "760",
                "remote",
                parsed.ToString(CultureInfo.InvariantCulture),
                "screenshots");
            if (!Directory.Exists(path))
                continue;
            var index = roots.Count + 1;
            roots.Add(new CaptureRoot(
                index == 1
                    ? "screenshots"
                    : "screenshots-" + index.ToString(CultureInfo.InvariantCulture),
                target,
                path,
                ScreenshotExtensions,
                "Steam screenshots"));
        }
        return roots;
    }

    /// <inheritdoc />
    public GameExternalIdentity ExternalIdentity(string appId) =>
        new(SteamIdentity.AppKind, appId);

    /// <inheritdoc />
    public string DescribeInstall(StoreApp? app) =>
        app is null ? "Steam appmanifest" : $"Steam appmanifest {app.Id}";

    private SteamEnvironment? EnvironmentFor(IReadOnlyCollection<uint> ids)
    {
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            var fresh = _environment is not null
                && _refreshedAt is { } at
                && now >= at
                && now - at < DiscoveryLifetime;
            if (fresh && (ids.Count == 0 || ids.All(_loadedIds.Contains)))
                return _environment;

            var environment = ids.Count == 0
                ? SteamEnvironment.Discover([], _options)
                : SteamEnvironment.Discover(ids, _options);
            _environment = environment;
            _loadedIds = ids.ToHashSet();
            _refreshedAt = now;
            return environment;
        }
    }

    private static StoreApp ToStoreApp(SteamApp app) => new(
        KindName,
        app.AppId.ToString(CultureInfo.InvariantCulture),
        app.Name,
        app.FullyInstalled,
        app.InstallDirectory,
        app.LibraryRoot,
        false,
        app.BuildId,
        app.LastUpdated)
    {
        InstallState = app.InstallState,
        InstallDetail = $"Steam appmanifest {app.AppId.ToString(CultureInfo.InvariantCulture)}",
        Facts = new Dictionary<string, string>
        {
            ["stateFlags"] = app.StateFlags.ToString(CultureInfo.InvariantCulture),
        },
    };

    private static bool TryParseId(string? value, out uint appId) =>
        uint.TryParse(
            value,
            NumberStyles.None,
            CultureInfo.InvariantCulture,
            out appId);
}
