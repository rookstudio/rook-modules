using System.Globalization;
using System.Text.RegularExpressions;
using Re.GameFamilies.BepInEx;
using Re.GameFamilies.Thunderstore;
using Re.GameKit;
using Re.Module.Recipes;

namespace Re.Tool.EcosystemSync;

/// <summary>Why one game cannot become a pack, or the chosen instance when it can.</summary>
internal sealed record PackSelection(SnapshotInstance? Instance, uint AppId, string? Reason);

/// <summary>Builds one closed game pack from normalized upstream facts. It names no game and
/// makes no network call; a pack that fails the runtime validator is not written.</summary>
internal static class PackBuilder
{
    private static readonly string[] BasePrimitives =
    [
        "steam.discover",
        "steam.handoff",
        "bepinex5.loader",
        "thunderstore.source",
        "bepinex.content-profile",
    ];

    /// <summary>Picks the BepInEx game instance or names the first blocking reason.</summary>
    public static PackSelection Select(SnapshotGame game)
    {
        ArgumentNullException.ThrowIfNull(game);
        if (!game.Listed)
            return new PackSelection(null, 0, ThunderstoreCatalogGame.ReasonUnlisted);
        var instances = game.Instances ?? [];
        var candidates = instances
            .Where(instance => instance is not null
                && instance.Type == "game"
                && instance.Loader == "bepinex")
            .ToArray();
        if (candidates.Length == 0)
        {
            return new PackSelection(
                null,
                0,
                instances.Any(instance => instance is not null && instance.Type == "game")
                    ? ThunderstoreCatalogGame.ReasonLoader
                    : ThunderstoreCatalogGame.ReasonInstances);
        }
        var instance = candidates
            .OrderByDescending(candidate => candidate.SteamAppIds.Count > 0)
            .ThenByDescending(candidate =>
                candidate.Executables.Count > 0 && candidate.DataFolder is not null)
            .ThenBy(candidate => candidate.InternalFolder, StringComparer.Ordinal)
            .First();
        if (instance.SteamAppIds.Count == 0)
            return new PackSelection(instance, 0, ThunderstoreCatalogGame.ReasonStore);
        if (instance.Executables.Count == 0
            || instance.Executables.Any(executable =>
                !PathSafety.TryFileStem(executable, 128, out _))
            || instance.DataFolder is null
            || !PathSafety.TryFileStem(instance.DataFolder, 128, out _))
        {
            return new PackSelection(instance, 0, ThunderstoreCatalogGame.ReasonFacts);
        }
        return new PackSelection(instance, instance.SteamAppIds[0], null);
    }

    /// <summary>Builds and validates the pack. Version and revision must already be final; they
    /// are part of the pack identity and its fingerprint excludes only those two fields.</summary>
    public static GamePack Build(
        SnapshotGame game,
        PackSelection selection,
        LoaderPin pin,
        StorageOverride? storage,
        string version,
        string revision)
    {
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentNullException.ThrowIfNull(selection.Instance);
        ArgumentNullException.ThrowIfNull(pin);
        var instance = selection.Instance;
        var executables = instance.Executables
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var overlap = executables
            .FirstOrDefault(executable => pin.AllowedPaths.Contains(
                executable, StringComparer.Ordinal));
        if (overlap is not null)
        {
            throw new SyncException(
                $"{game.Id}: loader {pin.PackageId} would own the game executable '{overlap}'.");
        }
        var aliases = instance.InternalFolder is { } internalFolder
            && PathSafety.TryFileStem(internalFolder, 64, out _)
            && !string.Equals(internalFolder, game.Id, StringComparison.OrdinalIgnoreCase)
                ? new[] { internalFolder }
                : null;
        var primitives = new List<string>(BasePrimitives);
        if (storage is not null)
            primitives.Add("unity.local-low");
        var pack = new GamePack
        {
            Schema = GamePack.SupportedSchema,
            Kind = GamePack.KindName,
            Family = GamePack.FamilyName,
            Id = game.Id,
            Version = version,
            DisplayName = game.DisplayName,
            Aliases = aliases,
            Upstream = new PackUpstream
            {
                Source = SnapshotDocument.SourceName,
                Revision = revision,
                Label = game.Id,
            },
            Requires = new PackRequires
            {
                MinRuntime = 1,
                Primitives = primitives,
            },
            Game = new PackGame
            {
                Stores = [new PackStore { Kind = "steam", AppId = selection.AppId }],
                ProcessNames = executables,
                Executables = executables,
                UserDataFolder = instance.DataFolder!,
                StorageKey = game.Id,
            },
            Source = new PackSource { Kind = "thunderstore", Community = game.Id },
            Loader = new PackLoader
            {
                Primitive = "bepinex5.loader",
                Package = new PackLoaderPackage
                {
                    Owner = pin.Owner,
                    Name = pin.Name,
                    Version = pin.Version,
                    Sha256 = pin.Sha256,
                },
                RootFolder = pin.RootFolder,
                TopLevelFiles = pin.TopLevelFiles,
                AllowedPaths = pin.AllowedPaths,
            },
            Profile = new PackProfile { Primitive = "bepinex.content-profile" },
            Storage = storage is null
                ? null
                : new PackStorage
                {
                    Primitive = "unity.local-low",
                    Company = storage.Company,
                    Product = storage.Product,
                },
            Launch = new PackLaunch
            {
                Default = "steam-handoff",
                Modes = ["steam-handoff"],
            },
            Provenance = "official-signed",
        };
        var errors = pack.Validate();
        if (errors.Count > 0)
            throw new SyncException($"{game.Id}: generated pack is invalid: {string.Join("; ", errors)}");
        return pack;
    }

    /// <summary>The content identity without the two fields a refresh may keep stable.</summary>
    public static string Fingerprint(GamePack pack) =>
        Json.Sha256(Json.Text(pack with
        {
            Version = "0.0.0",
            Upstream = pack.Upstream with { Revision = string.Empty },
        }));

    /// <summary>The next patch version, or 1.0.0 when there is no prior version.</summary>
    public static string NextVersion(string? previous)
    {
        if (previous is null)
            return "1.0.0";
        var match = Regex.Match(previous, "^(?<major>[0-9]+)\\.(?<minor>[0-9]+)\\.(?<patch>[0-9]+)");
        if (!match.Success
            || !long.TryParse(match.Groups["major"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var major)
            || !long.TryParse(match.Groups["minor"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var minor)
            || !long.TryParse(match.Groups["patch"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var patch))
        {
            return "1.0.0";
        }
        if (patch < int.MaxValue)
            return $"{major}.{minor}.{patch + 1}";
        return $"{major}.{minor + 1}.0";
    }

    /// <summary>The primary instance for catalog facts, independent of pack support.</summary>
    public static SnapshotInstance? PrimaryInstance(SnapshotGame game) =>
        (game.Instances ?? [])
            .Where(instance => instance is not null)
            .OrderBy(instance => instance.Type == "game" ? 0 : 1)
            .ThenBy(instance => instance.Loader == "bepinex" ? 0 : 1)
            .FirstOrDefault();
}
