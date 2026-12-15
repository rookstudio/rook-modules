using System.Globalization;
using System.Text.RegularExpressions;
using Re.GameFamilies.Content;
using Re.GameFamilies.Loaders;
using Re.GameFamilies.Thunderstore;
using Re.Module.Loaders;
using Re.Module.Thunderstore;
using Re.Product;

namespace Re.Module.Recipes.Tests;

/// <summary>The first-party providers a recipe test composes deliberately, plus the fake store
/// adapters that satisfy the generic store integration seam without reaching a real client.</summary>
internal static class RecipeTestProviders
{
    public const string SteamKind = "steam";
    public const string SteamIdentityKind = "steam-app";

    public static LoaderFamilyRegistry Families { get; } =
        FirstPartyLoaderFamilies.CreateRegistry("recipes-tests");

    public static PackageSourceRegistry Sources { get; } =
        PackageSourceRegistry.FromProviders(
            "recipes-tests",
            new ThunderstorePackageSourceProvider(
                ThunderstorePackageSourceProvider.DefaultDescriptor,
                PackageGameCatalog.Empty()));

    public static PackVocabulary Vocabulary { get; } = new(Families, Sources);

    public static PackageSourceRegistry SourcesWithEmbeddedCatalog =>
        PackageSourceRegistry.FromProviders(
            "recipes-tests",
            new ThunderstorePackageSourceProvider(
                ThunderstorePackageSourceProvider.DefaultDescriptor,
                ThunderstorePackageSourceProvider.LoadEmbeddedCatalog()));

    public static PackVocabulary WithCatalog(PackageGameCatalog catalog) =>
        new(
            Families,
            PackageSourceRegistry.FromProviders(
                "recipes-tests",
                new ThunderstorePackageSourceProvider(
                    ThunderstorePackageSourceProvider.DefaultDescriptor,
                    catalog)));

    public static IPackageSource Source(IThunderstoreClient client) =>
        new ThunderstorePackageSource("test", client);

    /// <summary>A fresh registry holding the test Steam adapter.</summary>
    public static StoreIntegrationRegistry Stores(string? steamRoot = null)
    {
        var registry = new StoreIntegrationRegistry();
        registry.Add(new FakeSteamStore(steamRoot));
        return registry;
    }

    public static FakeSteamStore SteamStore(string? root = null) => new(root);

    public static StoreApp SteamAppFor(GamePack pack, string? installDirectory = null) =>
        new(
            SteamKind,
            pack.Game.Stores[0].AppId.Value,
            pack.DisplayName,
            true,
            installDirectory,
            null);
}

/// <summary>A hermetic Steam adapter for recipes tests. It reads the same minimal appmanifest
/// layout the existing fixtures write, publishes the provider-owned Steam identity kind and keeps
/// Steam's identity variables, compatibility prefix and screenshot layout behind the generic
/// store seam.</summary>
internal sealed class FakeSteamStore(string? root) : IStoreIntegration
{
    private static readonly string[] ScreenshotExtensions = [".png", ".jpg", ".jpeg"];

    public string Kind => RecipeTestProviders.SteamKind;

    public string DisplayName => "Steam";

    public string InstallEvidenceKind => "steam-appmanifest";

    public bool IsAvailable =>
        !string.IsNullOrWhiteSpace(root) && Directory.Exists(root);

    public string? Root => IsAvailable ? Path.GetFullPath(root!) : null;

    public Func<StoreLaunchRequest, StoreLaunchResult>? OnLaunch { get; set; }

    public List<StoreLaunchRequest> Launches { get; } = [];

    public IReadOnlyList<StoreApp> Discover(IReadOnlyCollection<string> appIds)
    {
        ArgumentNullException.ThrowIfNull(appIds);
        if (!IsAvailable)
            return [];
        var apps = new List<StoreApp>();
        foreach (var appId in appIds.Distinct(StringComparer.Ordinal))
        {
            if (ReadApp(appId) is { } app)
                apps.Add(app);
        }
        return apps;
    }

    public StoreApp? FindApp(string appId) => IsAvailable ? ReadApp(appId) : null;

    public StoreLaunchCommand BuildLaunchCommand(StoreLaunchRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var executable = Path.Combine(
            Root ?? "steam",
            OperatingSystem.IsWindows() ? "steam.exe" : "steam.sh");
        var arguments = new List<string>();
        if (request.Arguments is { Count: > 0 } given)
        {
            arguments.Add("-applaunch");
            arguments.Add(request.AppId);
            arguments.AddRange(given);
        }
        else
        {
            arguments.Add($"steam://run/{request.AppId}");
        }
        return new StoreLaunchCommand(executable, arguments);
    }

    public Task<StoreLaunchResult> LaunchAsync(
        StoreLaunchRequest request,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        Launches.Add(request);
        var result = OnLaunch?.Invoke(request)
            ?? new StoreLaunchResult(
                false,
                "test.launch-refused",
                "The test Steam store does not start processes.");
        return Task.FromResult(result);
    }

    public IReadOnlyDictionary<string, string> LaunchEnvironment(StoreApp app) =>
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["SteamAppId"] = app.Id,
            ["SteamGameId"] = app.Id,
        };

    public string? CompatibilityPrefix(StoreApp app)
    {
        var libraryRoot = app.LibraryRoot;
        return string.IsNullOrWhiteSpace(libraryRoot)
            ? null
            : Path.Combine(libraryRoot, "steamapps", "compatdata", app.Id, "pfx");
    }

    public IReadOnlyList<CaptureRoot> CaptureRoots(string appId, string? instanceId = null)
    {
        var rootPath = Root;
        if (string.IsNullOrWhiteSpace(rootPath))
            return [];
        var userdata = Path.Combine(rootPath, "userdata");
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
        var roots = new List<CaptureRoot>();
        foreach (var account in accounts)
        {
            var path = Path.Combine(account, "760", "remote", appId, "screenshots");
            if (!Directory.Exists(path))
                continue;
            var index = roots.Count + 1;
            roots.Add(new CaptureRoot(
                index == 1
                    ? "screenshots"
                    : "screenshots-" + index.ToString(CultureInfo.InvariantCulture),
                instanceId,
                path,
                ScreenshotExtensions,
                "Steam screenshots"));
        }
        return roots;
    }

    public GameExternalIdentity ExternalIdentity(string appId) =>
        new(RecipeTestProviders.SteamIdentityKind, appId);

    public string DescribeInstall(StoreApp? app) =>
        app is null ? "Steam appmanifest" : $"Steam appmanifest {app.Id}";

    private StoreApp? ReadApp(string appId)
    {
        var storeRoot = Root;
        if (string.IsNullOrWhiteSpace(storeRoot))
            return null;
        var manifest = Path.Combine(storeRoot, "steamapps", $"appmanifest_{appId}.acf");
        if (!File.Exists(manifest))
            return null;
        string text;
        try
        {
            text = File.ReadAllText(manifest);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in Regex.Matches(text, "\"([^\"]+)\"\\s+\"([^\"]*)\""))
            values[match.Groups[1].Value] = match.Groups[2].Value;
        var installDirectoryName = values.GetValueOrDefault("installdir");
        var installDirectory = string.IsNullOrWhiteSpace(installDirectoryName)
            ? null
            : Path.Combine(storeRoot, "steamapps", "common", installDirectoryName);
        var flags = int.TryParse(
            values.GetValueOrDefault("StateFlags"),
            NumberStyles.Integer,
            CultureInfo.InvariantCulture,
            out var parsedFlags)
                ? parsedFlags
                : 0;
        var installed = (flags & 4) != 0
            && installDirectory is not null
            && Directory.Exists(installDirectory);
        DateTimeOffset? updated = long.TryParse(
            values.GetValueOrDefault("LastUpdated"),
            NumberStyles.Integer,
            CultureInfo.InvariantCulture,
            out var seconds)
                ? DateTimeOffset.FromUnixTimeSeconds(seconds)
                : null;
        return new StoreApp(
            Kind,
            appId,
            values.GetValueOrDefault("name") ?? appId,
            installed,
            installDirectory,
            storeRoot,
            false,
            values.GetValueOrDefault("buildid"),
            updated)
        {
            InstallState = installed ? "installed" : "not-installed",
            InstallDetail = $"Steam appmanifest {appId}",
        };
    }
}
