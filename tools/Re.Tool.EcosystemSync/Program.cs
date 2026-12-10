using System.Globalization;
using System.Text.Json;

namespace Re.Tool.EcosystemSync;

/// <summary>Command-line entry point. `sync` refreshes the generated supply; `check` proves the
/// committed supply is exactly what the pinned inputs produce and never touches the network.</summary>
internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        try
        {
            return await RunAsync(args).ConfigureAwait(false);
        }
        catch (SyncException exception)
        {
            Console.Error.WriteLine($"ecosystem-sync: {exception.Message}");
            return 1;
        }
        catch (HttpRequestException exception)
        {
            Console.Error.WriteLine($"ecosystem-sync: network failure: {exception.Message}");
            return 1;
        }
        catch (TaskCanceledException)
        {
            Console.Error.WriteLine("ecosystem-sync: the network request timed out.");
            return 1;
        }
    }

    private static async Task<int> RunAsync(string[] args)
    {
        var options = Options.Parse(args);
        var workspace = new Workspace(options.Root);
        var overrides = workspace.ReadOverrides();
        var curatedIds = overrides.Curated ?? [];
        using var gateway = new Gateway();
        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cancellation.Cancel();
        };
        var ct = cancellation.Token;

        var snapshot = await LoadSnapshotAsync(workspace, gateway, options, ct)
            .ConfigureAwait(false);
        var loaders = await LoadLoadersAsync(workspace, snapshot, overrides, gateway, options, ct)
            .ConfigureAwait(false);
        var curated = workspace.ReadCurated(curatedIds);
        var state = workspace.ReadState();
        var art = LoadArtCache(options.ArtCache ?? workspace.ArtDirectory, options.Quiet);
        var result = SyncEngine.Build(snapshot, loaders, overrides, curated, state, art);

        if (options.Command == "check")
        {
            var drift = workspace.Check(result, state, curatedIds);
            if (drift.Count > 0)
            {
                foreach (var line in drift)
                    Console.Error.WriteLine($"drift: {line}");
                Console.Error.WriteLine(
                    "ecosystem-sync: generated supply is stale; run "
                    + "scripts/ecosystem-refresh.sh and review the diff.");
                return 1;
            }
            if (!options.Quiet)
            {
                Console.WriteLine(
                    $"ecosystem sync check: clean ({result.PackCount} packs, "
                    + $"{result.CuratedCount} curated, {result.CatalogOnlyCount} catalog-only).");
            }
            return 0;
        }

        workspace.Apply(result, state, curatedIds, Console.Out);
        if (!options.Quiet)
        {
            Console.WriteLine(
                "next: python3 scripts/build-pack-index.py  (refreshes packs/index.json)");
        }
        return 0;
    }

    private static async Task<SnapshotDocument> LoadSnapshotAsync(
        Workspace workspace,
        Gateway gateway,
        Options options,
        CancellationToken ct)
    {
        if (!options.RefreshUpstream && workspace.HasSnapshot)
            return workspace.ReadSnapshot();
        if (options.Offline)
        {
            throw new SyncException(
                "the ecosystem snapshot is missing or refresh was requested, but --offline forbids "
                + "network access.");
        }

        byte[] bytes;
        string lastModified;
        string revision;
        if (options.SchemaPath is { } schemaPath)
        {
            bytes = await File.ReadAllBytesAsync(schemaPath, ct).ConfigureAwait(false);
            lastModified = string.Empty;
            revision = options.Revision
                ?? File.GetLastWriteTimeUtc(schemaPath).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }
        else
        {
            var fetched = await gateway.FetchSchemaAsync(ct).ConfigureAwait(false);
            bytes = fetched.Bytes;
            lastModified = fetched.LastModified;
            revision = options.Revision ?? fetched.LastModified;
        }
        if (!SnapshotDocument.IsDate(revision))
            throw new SyncException($"revision '{revision}' is not a UTC date.");

        SchemaDocument? schema;
        try
        {
            schema = JsonSerializer.Deserialize<SchemaDocument>(
                bytes, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        }
        catch (JsonException exception)
        {
            throw new SyncException($"the ecosystem schema is unreadable: {exception.Message}");
        }
        if (schema is null)
            throw new SyncException("the ecosystem schema is empty.");
        var snapshot = SnapshotDocument.Normalize(
            schema, revision, lastModified, Json.Sha256(bytes));
        var errors = snapshot.Validate();
        if (errors.Count > 0)
            throw new SyncException($"normalized snapshot is invalid: {string.Join("; ", errors)}");

        snapshot = await ResolveCommunityLoadersAsync(snapshot, gateway, options, ct)
            .ConfigureAwait(false);
        workspace.WriteSnapshot(Json.Text(snapshot));
        if (!options.Quiet)
        {
            Console.WriteLine(
                $"snapshot: revision {snapshot.Revision}, schema {snapshot.SchemaVersion}, "
                + $"{snapshot.Games?.Count ?? 0} communities, {snapshot.Loaders?.Count ?? 0} loaders");
        }
        return snapshot;
    }

    private static async Task<SnapshotDocument> ResolveCommunityLoadersAsync(
        SnapshotDocument snapshot,
        Gateway gateway,
        Options options,
        CancellationToken ct)
    {
        var bepinexPackages = (snapshot.Loaders ?? [])
            .Where(loader => loader.Loader == "bepinex")
            .Select(loader => loader.PackageId)
            .ToHashSet(StringComparer.Ordinal);
        var candidates = (snapshot.Games ?? [])
            .Where(game => game.Instances.Any(instance =>
                instance is not null && instance.Type == "game" && instance.Loader == "bepinex"))
            .ToArray();
        using var gate = new SemaphoreSlim(options.Concurrency);
        var resolved = await Task.WhenAll(candidates.Select(async game =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var packageId = await gateway
                    .ResolveCommunityLoaderAsync(game, bepinexPackages, ct)
                    .ConfigureAwait(false);
                return (game.Id, PackageId: packageId ?? game.LoaderPackage);
            }
            finally
            {
                gate.Release();
            }
        })).ConfigureAwait(false);
        var byId = resolved.ToDictionary(pair => pair.Id, pair => pair.PackageId, StringComparer.Ordinal);
        return snapshot with
        {
            Games = (snapshot.Games ?? [])
                .Select(game => game with
                {
                    LoaderPackage = byId.TryGetValue(game.Id, out var packageId)
                        ? packageId
                        : game.LoaderPackage,
                })
                .ToArray(),
        };
    }

    /// <summary>Reads the optional reviewed-art cache. Only regular <c>&lt;pack-id&gt;.png</c>
    /// files are read; a link or an oversized file is refused before it enters a signed pack.</summary>
    private static IReadOnlyDictionary<string, byte[]> LoadArtCache(string directory, bool quiet)
    {
        if (!Directory.Exists(directory))
            return new Dictionary<string, byte[]>(StringComparer.Ordinal);
        if (new DirectoryInfo(directory).LinkTarget is not null)
            throw new SyncException($"art cache '{directory}' is a link; refusing to trust it.");
        var files = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var path in Directory.EnumerateFiles(directory, "*.png")
                     .Order(StringComparer.Ordinal))
        {
            var id = Path.GetFileNameWithoutExtension(path);
            if (!Re.GameKit.PathSafety.TryFileStem(id, 64, out var reason))
                throw new SyncException($"art cache file '{path}' has an unsafe id: {reason}");
            if (new FileInfo(path).LinkTarget is not null)
                throw new SyncException($"art cache file '{path}' is a link; refusing it.");
            var bytes = File.ReadAllBytes(path);
            if (bytes.Length > 64 * 1024)
                throw new SyncException($"art cache file '{path}' is larger than 64 KiB.");
            PackArtFactory.FromPng(bytes, id);
            files.Add(id, bytes);
        }
        if (!quiet && files.Count > 0)
            Console.WriteLine($"art: {files.Count} reviewed sprites from {directory}");
        return files;
    }

    private static async Task<LoaderDocument> LoadLoadersAsync(
        Workspace workspace,
        SnapshotDocument snapshot,
        OverridesDocument overrides,
        Gateway gateway,
        Options options,
        CancellationToken ct)
    {
        var existing = workspace.HasLoaders
            ? workspace.ReadLoaders()
            : new LoaderDocument { Schema = LoaderDocument.SupportedSchema, Packages = [] };
        var pins = (existing.Packages ?? [])
            .ToDictionary(pin => pin.PackageId, StringComparer.Ordinal);
        var required = RequiredLoaders(snapshot, overrides);
        var missing = required
            .Where(packageId => options.RefreshLoaders || !pins.ContainsKey(packageId))
            .Order(StringComparer.Ordinal)
            .ToArray();
        if (missing.Length == 0)
            return existing;
        if (options.Offline)
        {
            throw new SyncException(
                "loader pins are missing for " + string.Join(", ", missing)
                + " and --offline forbids network access.");
        }

        var hints = (snapshot.Loaders ?? [])
            .ToDictionary(loader => loader.PackageId, loader => loader.RootFolder, StringComparer.Ordinal);
        using var gate = new SemaphoreSlim(options.Concurrency);
        var resolved = await Task.WhenAll(missing.Select(async packageId =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var pin = await gateway
                    .ResolveLoaderAsync(
                        packageId,
                        hints.GetValueOrDefault(packageId),
                        pins.GetValueOrDefault(packageId)?.Sha256,
                        ct)
                    .ConfigureAwait(false);
                var errors = pin.Validate();
                if (errors.Count > 0)
                    throw new SyncException($"loader '{packageId}': {string.Join("; ", errors)}");
                return pin;
            }
            finally
            {
                gate.Release();
            }
        })).ConfigureAwait(false);
        foreach (var pin in resolved)
            pins[pin.PackageId] = pin;
        var document = new LoaderDocument
        {
            Schema = LoaderDocument.SupportedSchema,
            Packages = pins.Values
                .OrderBy(pin => pin.PackageId, StringComparer.Ordinal)
                .ToArray(),
        };
        var documentErrors = document.Validate();
        if (documentErrors.Count > 0)
            throw new SyncException($"loader pins: {string.Join("; ", documentErrors)}");
        workspace.WriteLoaders(Json.Text(document));
        if (!options.Quiet)
            Console.WriteLine($"loaders: {resolved.Length} pin(s) resolved, {pins.Count} total");
        return document;
    }

    private static IReadOnlyList<string> RequiredLoaders(
        SnapshotDocument snapshot,
        OverridesDocument overrides)
    {
        var curated = new HashSet<string>(overrides.Curated ?? [], StringComparer.Ordinal);
        var excluded = overrides.Exclude ?? new Dictionary<string, string>();
        var overridesById = overrides.Loaders ?? new Dictionary<string, string>();
        var required = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var game in snapshot.Games ?? [])
        {
            if (curated.Contains(game.Id) || excluded.ContainsKey(game.Id))
                continue;
            if (PackBuilder.Select(game).Reason is not null)
                continue;
            var packageId = PackBuilder.LoaderPackage(game, overridesById);
            if (!string.IsNullOrWhiteSpace(packageId))
                required.Add(packageId);
        }
        return required.ToArray();
    }

    private sealed record Options(
        string Command,
        string Root,
        string? SchemaPath,
        string? Revision,
        bool RefreshUpstream,
        bool RefreshLoaders,
        bool Offline,
        bool Quiet,
        int Concurrency,
        string? ArtCache)
    {
        public static Options Parse(string[] args)
        {
            string? command = null;
            string? root = null;
            string? schema = null;
            string? revision = null;
            var refreshUpstream = false;
            var refreshLoaders = false;
            var offline = false;
            var quiet = false;
            var concurrency = 6;
            string? artCache = null;
            for (var index = 0; index < args.Length; index++)
            {
                var argument = args[index];
                if (!argument.StartsWith("--", StringComparison.Ordinal))
                {
                    if (command is not null)
                        throw new SyncException($"unknown command '{argument}'.");
                    command = argument;
                    continue;
                }
                string Value() =>
                    index + 1 < args.Length && !args[index + 1].StartsWith("--", StringComparison.Ordinal)
                        ? args[++index]
                        : throw new SyncException($"{argument} needs a value.");
                switch (argument)
                {
                    case "--root":
                        root = Value();
                        break;
                    case "--schema":
                        schema = Value();
                        break;
                    case "--revision":
                        revision = Value();
                        break;
                    case "--concurrency":
                        concurrency = int.TryParse(Value(), out var parsed) && parsed is > 0 and <= 32
                            ? parsed
                            : throw new SyncException("--concurrency needs 1-32.");
                        break;
                    case "--refresh-upstream":
                        refreshUpstream = true;
                        break;
                    case "--refresh-loaders":
                        refreshLoaders = true;
                        break;
                    case "--offline":
                        offline = true;
                        break;
                    case "--quiet":
                        quiet = true;
                        break;
                    case "--art-cache":
                        artCache = Value();
                        break;
                    default:
                        throw new SyncException($"unknown option '{argument}'.");
                }
            }
            command ??= "sync";
            if (command is not ("sync" or "check"))
                throw new SyncException($"unknown command '{command}'.");
            if (command == "check" && (refreshUpstream || refreshLoaders || schema is not null))
                throw new SyncException("check reads the committed inputs; refresh belongs to sync.");
            return new Options(
                command!,
                FindRoot(root),
                schema,
                revision,
                refreshUpstream,
                refreshLoaders,
                offline,
                quiet,
                concurrency,
                artCache);
        }

        private static string FindRoot(string? given)
        {
            if (!string.IsNullOrWhiteSpace(given))
                return Path.GetFullPath(given);
            foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
            {
                for (var directory = new DirectoryInfo(start);
                     directory is not null;
                     directory = directory.Parent)
                {
                    if (File.Exists(Path.Combine(
                            directory.FullName, "modules", "Re.Module.Recipes",
                            "Re.Module.Recipes.csproj")))
                    {
                        return directory.FullName;
                    }
                }
            }
            throw new SyncException(
                "Pass --root <rook-modules> or run from inside the repository.");
        }
    }
}
