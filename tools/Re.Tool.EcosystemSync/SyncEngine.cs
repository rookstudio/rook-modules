using System.Text.Json;
using Re.GameFamilies.Content;
using Re.GameFamilies.Recipes;
using Re.Module.Thunderstore;

namespace Re.Tool.EcosystemSync;

/// <summary>The complete generated file set and the counts a sync prints.</summary>
internal sealed record SyncResult(
    IReadOnlyDictionary<string, string> Packs,
    string Catalog,
    string State,
    int PackCount,
    int CuratedCount,
    int CatalogOnlyCount,
    IReadOnlyList<string> Warnings);

/// <summary>Turns the pinned snapshot, loader pins, overrides and curated pack bytes into the
/// exact pack/catalog/state documents. It is pure: no file or network access, so `check` and
/// `sync` build the same bytes and tests can drive every reason.</summary>
internal static class SyncEngine
{
    public static SyncResult Build(
        SnapshotDocument snapshot,
        LoaderDocument loaders,
        OverridesDocument overrides,
        IReadOnlyDictionary<string, string> curatedPacks,
        StateDocument? previousState,
        IReadOnlyDictionary<string, byte[]>? art = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(loaders);
        ArgumentNullException.ThrowIfNull(overrides);
        ArgumentNullException.ThrowIfNull(curatedPacks);
        Throw(snapshot.Validate(), "ecosystem snapshot");
        Throw(loaders.Validate(), "loader pins");
        Throw(overrides.Validate(), "overrides");
        if (previousState is not null)
            Throw(previousState.Validate(), "pack state");

        var pins = (loaders.Packages ?? [])
            .ToDictionary(pin => pin.PackageId, StringComparer.Ordinal);
        var games = (snapshot.Games ?? [])
            .ToDictionary(game => game.Id, StringComparer.Ordinal);
        var curated = new HashSet<string>(
            overrides.Curated ?? [], StringComparer.Ordinal);
        var excluded = overrides.Exclude ?? new Dictionary<string, string>();
        var loaderOverrides = overrides.Loaders ?? new Dictionary<string, string>();
        var storageOverrides = overrides.Storage ?? new Dictionary<string, StorageOverride>();
        var warnings = new List<string>();
        foreach (var id in art?.Keys ?? [])
        {
            if (!games.ContainsKey(id))
                throw new SyncException($"art cache names unknown game '{id}'.");
        }

        foreach (var id in curated)
        {
            if (!games.ContainsKey(id))
                warnings.Add($"curated pack '{id}' has no upstream community; it stays embedded.");
            if (!curatedPacks.ContainsKey(id))
                throw new SyncException($"curated pack '{id}' has no pack file.");
        }
        foreach (var id in excluded.Keys.Where(id => !games.ContainsKey(id)))
            warnings.Add($"excluded id '{id}' has no upstream community.");

        var packs = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var state = new SortedDictionary<string, StateEntry>(StringComparer.Ordinal);
        var rows = new List<PackageCatalogGame>();
        var generated = 0;
        var curatedCount = 0;
        var catalogOnly = 0;
        foreach (var game in (snapshot.Games ?? []).OrderBy(game => game.Id, StringComparer.Ordinal))
        {
            var primary = PackBuilder.PrimaryInstance(game);
            var row = new PackageCatalogGame
            {
                Id = game.Id,
                DisplayName = game.DisplayName,
                Community = game.Id,
                Stores = primary is { SteamAppIds.Count: > 0 }
                    ? new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["steam"] = primary.SteamAppIds[0].ToString(
                            System.Globalization.CultureInfo.InvariantCulture),
                    }
                    : new Dictionary<string, string>(StringComparer.Ordinal),
                Loader = string.IsNullOrWhiteSpace(primary?.Loader) ? null : primary.Loader,
                Executables = primary is { Executables.Count: > 0 } ? primary.Executables : null,
                DataFolder = primary?.DataFolder,
            };

            if (excluded.TryGetValue(game.Id, out var excludedReason))
            {
                rows.Add(row with
                {
                    Support = PackageCatalogGame.SupportCatalog,
                    Reason = excludedReason,
                });
                catalogOnly++;
                continue;
            }
            if (curated.Contains(game.Id))
            {
                var curatedJson = curatedPacks[game.Id];
                var curatedPack = ParsePack(curatedJson, game.Id);
                if (!string.Equals(curatedPack.Id, game.Id, StringComparison.Ordinal))
                {
                    throw new SyncException(
                        $"curated pack '{game.Id}' declares id '{curatedPack.Id}'.");
                }
                rows.Add(row with
                {
                    Support = PackageCatalogGame.SupportCurated,
                    PackId = game.Id,
                });
                curatedCount++;
                continue;
            }

            var selection = PackBuilder.Select(game);
            if (selection.Reason is not null)
            {
                rows.Add(row with
                {
                    Support = PackageCatalogGame.SupportCatalog,
                    Reason = selection.Reason,
                });
                catalogOnly++;
                continue;
            }
            var packageId = PackBuilder.LoaderPackage(game, loaderOverrides);
            if (string.IsNullOrWhiteSpace(packageId))
            {
                rows.Add(row with
                {
                    Support = PackageCatalogGame.SupportCatalog,
                    Reason = PackageCatalogGame.ReasonLoaderPackage,
                });
                catalogOnly++;
                continue;
            }
            if (!pins.TryGetValue(packageId, out var pin))
                throw new SyncException($"{game.Id}: loader package '{packageId}' has no pin.");
            if (!pin.IsSupported)
            {
                rows.Add(row with
                {
                    Support = PackageCatalogGame.SupportCatalog,
                    Reason = pin.Reason ?? PackageCatalogGame.ReasonLoaderVersion,
                });
                catalogOnly++;
                continue;
            }
            var executableOverlap = selection.Instance!.Executables
                .FirstOrDefault(executable => pin.AllowedPaths.Contains(
                    executable, StringComparer.Ordinal));
            if (executableOverlap is not null)
            {
                rows.Add(row with
                {
                    Support = PackageCatalogGame.SupportCatalog,
                    Reason = PackageCatalogGame.ReasonLoaderOverlap,
                });
                catalogOnly++;
                continue;
            }

            var previous = previousState?.Find(game.Id);
            var tentativeVersion = previous?.Version ?? "1.0.0";
            var tentativeRevision = previous?.Revision ?? snapshot.Revision;
            var pack = PackBuilder.Build(
                game,
                selection,
                pin,
                storageOverrides.GetValueOrDefault(game.Id),
                tentativeVersion,
                tentativeRevision,
                art is not null && art.TryGetValue(game.Id, out var bytes)
                    ? PackArtFactory.FromPng(bytes, game.Id)
                    : null);
            var fingerprint = PackBuilder.Fingerprint(pack);
            var version = tentativeVersion;
            var revision = tentativeRevision;
            if (previous is null || !string.Equals(
                    previous.Fingerprint, fingerprint, StringComparison.Ordinal))
            {
                version = PackBuilder.NextVersion(previous?.Version);
                revision = snapshot.Revision;
            }
            if (!string.Equals(version, tentativeVersion, StringComparison.Ordinal)
                || !string.Equals(revision, tentativeRevision, StringComparison.Ordinal))
            {
                pack = pack with
                {
                    Version = version,
                    Upstream = pack.Upstream with { Revision = revision },
                };
            }
            var json = Json.Text(pack);
            if (PackBuilder.Fingerprint(ParsePack(json, game.Id)) != fingerprint)
                throw new SyncException($"{game.Id}: the serialized pack changed its fingerprint.");
            packs.Add(game.Id, json);
            state.Add(game.Id, new StateEntry
            {
                Version = version,
                Fingerprint = fingerprint,
                Revision = revision,
            });
            rows.Add(row with
            {
                Support = PackageCatalogGame.SupportPack,
                PackId = game.Id,
            });
            generated++;
        }

        var descriptor = ThunderstorePackageSourceProvider.DefaultDescriptor;
        var catalog = new PackageGameCatalogDocument
        {
            Schema = PackageGameCatalogDocument.SupportedSchema,
            Kind = descriptor.CatalogKind,
            Source = descriptor.UpstreamSource,
            Revision = snapshot.Revision,
            SchemaVersion = snapshot.SchemaVersion,
            Games = rows.OrderBy(row => row.Id, StringComparer.Ordinal).ToArray(),
        };
        var catalogJson = Json.Text(catalog);
        var parsed = PackageGameCatalog.Parse(catalogJson, descriptor);
        if (parsed.Errors.Count > 0)
            throw new SyncException($"generated catalog is invalid: {string.Join("; ", parsed.Errors)}");
        if (parsed.Games.Count != rows.Count)
            throw new SyncException("generated catalog lost entries during validation.");

        var stateJson = Json.Text(new StateDocument
        {
            Schema = StateDocument.SupportedSchema,
            Packs = state,
        });
        return new SyncResult(
            packs,
            catalogJson,
            stateJson,
            generated,
            curatedCount,
            catalogOnly,
            warnings);
    }

    private static GamePack ParsePack(string json, string id)
    {
        GamePack? pack;
        try
        {
            pack = JsonSerializer.Deserialize<GamePack>(json, GamePackJson.Options);
        }
        catch (JsonException exception)
        {
            throw new SyncException($"{id}: pack is not readable: {exception.Message}");
        }
        if (pack is null)
            throw new SyncException($"{id}: pack document is empty.");
        var errors = GeneratorProviders.Vocabulary.Validate(pack);
        if (errors.Count > 0)
            throw new SyncException($"{id}: pack is invalid: {string.Join("; ", errors)}");
        return pack;
    }

    private static void Throw(IReadOnlyList<string> errors, string name)
    {
        if (errors.Count > 0)
            throw new SyncException($"{name}: {string.Join("; ", errors)}");
    }
}
