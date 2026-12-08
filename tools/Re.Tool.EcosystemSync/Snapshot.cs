using System.Globalization;
using System.Text.RegularExpressions;

namespace Re.Tool.EcosystemSync;

/// <summary>The pinned, normalized upstream snapshot. It contains only the fields the catalog and
/// the pack generator consume; the full two-megabyte schema is never committed.</summary>
internal sealed record SnapshotDocument
{
    public const int SupportedSchema = 1;
    public const string SourceName = "thunderstore-ecosystem";
    public const string DefaultUrl = "https://thunderstore.io/api/experimental/schema/dev/latest/";

    public int Schema { get; init; }
    public string Source { get; init; } = string.Empty;
    public string Url { get; init; } = string.Empty;
    public string Revision { get; init; } = string.Empty;
    public string SchemaVersion { get; init; } = string.Empty;
    public string LastModified { get; init; } = string.Empty;
    public string Sha256 { get; init; } = string.Empty;
    public IReadOnlyList<SnapshotGame>? Games { get; init; }
    public IReadOnlyList<SnapshotLoader>? Loaders { get; init; }

    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (Schema != SupportedSchema)
            errors.Add($"snapshot schema {Schema} is not {SupportedSchema}");
        if (Source != SourceName)
            errors.Add($"snapshot source '{Source}' is not '{SourceName}'");
        if (!IsDate(Revision))
            errors.Add($"snapshot revision '{Revision}' is not a UTC date");
        if (string.IsNullOrWhiteSpace(SchemaVersion))
            errors.Add("snapshot schemaVersion is empty");
        if (Sha256.Length != 64 || !Sha256.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f'))
            errors.Add("snapshot sha256 is not lower-case SHA-256");
        if (Games is null || Games.Count == 0)
        {
            errors.Add("snapshot games is empty");
            return errors;
        }
        if (Loaders is null || Loaders.Count == 0)
            errors.Add("snapshot loaders is empty");
        if (Games.Count > 4096)
            errors.Add("snapshot games lists too many entries");

        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? previous = null;
        foreach (var game in Games)
        {
            if (game is null)
            {
                errors.Add("snapshot games contains a null entry");
                continue;
            }
            errors.AddRange(game.Validate().Select(error => $"snapshot {game.Id}: {error}"));
            if (!seen.Add(game.Id))
                errors.Add($"snapshot lists '{game.Id}' more than once");
            if (previous is not null && string.CompareOrdinal(previous, game.Id) > 0)
                errors.Add($"snapshot games are not sorted at '{game.Id}'");
            previous = game.Id;
        }

        var loaderSeen = new HashSet<string>(StringComparer.Ordinal);
        string? previousLoader = null;
        foreach (var loader in Loaders ?? [])
        {
            if (loader is null)
            {
                errors.Add("snapshot loaders contains a null entry");
                continue;
            }
            errors.AddRange(loader.Validate());
            if (!loaderSeen.Add(loader.PackageId))
                errors.Add($"snapshot lists loader '{loader.PackageId}' more than once");
            if (previousLoader is not null
                && string.CompareOrdinal(previousLoader, loader.PackageId) > 0)
                errors.Add($"snapshot loaders are not sorted at '{loader.PackageId}'");
            previousLoader = loader.PackageId;
        }
        return errors;
    }

    /// <summary>Builds the normalized snapshot from a fetched ecosystem schema.</summary>
    public static SnapshotDocument Normalize(
        SchemaDocument schema,
        string revision,
        string lastModified,
        string sha256,
        string url = DefaultUrl)
    {
        ArgumentNullException.ThrowIfNull(schema);
        var loaders = (schema.ModloaderPackages ?? [])
            .Where(loader => loader is not null)
            .Select(loader => new SnapshotLoader
            {
                PackageId = loader.PackageId ?? string.Empty,
                Owner = SplitPackageId(loader.PackageId).Owner,
                Name = SplitPackageId(loader.PackageId).Name,
                Loader = loader.Loader ?? string.Empty,
                RootFolder = loader.RootFolder ?? string.Empty,
            })
            .Where(loader => loader.Validate().Count == 0)
            .GroupBy(loader => loader.PackageId, StringComparer.Ordinal)
            .Select(group => group.First())
            .OrderBy(loader => loader.PackageId, StringComparer.Ordinal)
            .ToArray();
        var byPackageId = loaders.ToDictionary(loader => loader.PackageId, StringComparer.Ordinal);

        // The r2modman list is the game list; community metadata is optional. Several large
        // communities (Valheim, Risk of Rain 2) are absent from the schema's communities object
        // while their game entry, package index and live listing exist.
        var communityById = schema.Communities ?? new Dictionary<string, SchemaCommunity>();
        var gameById = schema.Games ?? new Dictionary<string, SchemaGame>();
        var games = new List<SnapshotGame>();
        foreach (var id in gameById.Keys
                     .Concat(communityById.Keys)
                     .Distinct(StringComparer.Ordinal)
                     .Order(StringComparer.Ordinal))
        {
            gameById.TryGetValue(id, out var game);
            communityById.TryGetValue(id, out var community);
            var instances = (game?.R2modman ?? [])
                .Where(instance => instance is not null
                    && !string.IsNullOrWhiteSpace(instance.PackageLoader))
                .Select(instance => new SnapshotInstance
                {
                    Type = instance.GameInstanceType ?? "game",
                    DisplayName = string.IsNullOrWhiteSpace(instance.Meta?.DisplayName)
                        ? null
                        : instance.Meta!.DisplayName,
                    Loader = instance.PackageLoader!,
                    SteamAppIds = SteamAppIds(instance.Distributions),
                    Executables = (instance.ExeNames ?? [])
                        .Where(name => !string.IsNullOrWhiteSpace(name))
                        .ToArray(),
                    DataFolder = string.IsNullOrWhiteSpace(instance.DataFolderName)
                        ? null
                        : instance.DataFolderName,
                    InternalFolder = string.IsNullOrWhiteSpace(instance.InternalFolderName)
                        ? null
                        : instance.InternalFolderName,
                })
                .ToArray();
            var primary = instances
                .OrderBy(instance => instance.Type == "game" ? 0 : 1)
                .ThenBy(instance => instance.Loader == "bepinex" ? 0 : 1)
                .FirstOrDefault();
            var autolist = (community?.AutolistPackageIds ?? [])
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            var loaderPackage = autolist.FirstOrDefault(id =>
                byPackageId.TryGetValue(id, out var loader) && loader.Loader == "bepinex");
            var displayName = instances
                .Select(instance => instance.DisplayName)
                .FirstOrDefault(name => !string.IsNullOrWhiteSpace(name))
                ?? game?.Meta?.DisplayName
                ?? community?.DisplayName
                ?? id;
            games.Add(new SnapshotGame
            {
                Id = id,
                DisplayName = displayName,
                Listed = community?.Listed ?? true,
                SteamAppIds = instances
                    .SelectMany(instance => instance.SteamAppIds)
                    .Distinct()
                    .Order()
                    .ToArray(),
                AutolistPackageIds = autolist,
                LoaderPackage = string.IsNullOrWhiteSpace(loaderPackage) ? null : loaderPackage,
                Loader = primary?.Loader,
                Instances = instances,
            });
        }

        return new SnapshotDocument
        {
            Schema = SupportedSchema,
            Source = SourceName,
            Url = url,
            Revision = revision,
            SchemaVersion = schema.SchemaVersion ?? string.Empty,
            LastModified = lastModified,
            Sha256 = sha256,
            Games = games,
            Loaders = loaders,
        };
    }

    /// <summary>True when the text is a UTC date, the only revision shape packs accept.</summary>
    public static bool IsDate(string value) =>
        Regex.IsMatch(value, "^[0-9]{4}-[0-9]{2}-[0-9]{2}$");

    /// <summary>Splits a Thunderstore package id into owner and name.</summary>
    public static (string Owner, string Name) SplitPackageId(string? packageId)
    {
        var text = packageId ?? string.Empty;
        var dash = text.IndexOf('-', StringComparison.Ordinal);
        return dash <= 0 || dash == text.Length - 1
            ? (string.Empty, string.Empty)
            : (text[..dash], text[(dash + 1)..]);
    }

    private static uint[] SteamAppIds(IReadOnlyList<SchemaDistribution>? distributions) =>
        (distributions ?? [])
            .Where(distribution => distribution is { Platform: "steam" })
            .Select(distribution => uint.TryParse(
                distribution.Identifier,
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var appId)
                ? appId
                : 0)
            .Where(appId => appId > 0)
            .Distinct()
            .Order()
            .ToArray();
}

internal sealed record SnapshotGame
{
    public string Id { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public bool Listed { get; init; } = true;
    public IReadOnlyList<uint> SteamAppIds { get; init; } = [];
    public IReadOnlyList<string> AutolistPackageIds { get; init; } = [];
    public string? LoaderPackage { get; init; }
    public string? Loader { get; init; }
    public IReadOnlyList<SnapshotInstance> Instances { get; init; } = [];

    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (!Regex.IsMatch(Id, "^[a-z0-9][a-z0-9-]{0,63}$"))
            errors.Add("id is not a lowercase token");
        if (string.IsNullOrWhiteSpace(DisplayName) || DisplayName.Length > 120
            || DisplayName.Any(char.IsControl))
            errors.Add("displayName is empty, too long or contains a control character");
        if (Instances.Any(instance => instance is null))
            errors.Add("instances contains a null entry");
        foreach (var instance in Instances.Where(instance => instance is not null))
            errors.AddRange(instance.Validate());
        foreach (var appId in SteamAppIds)
            if (appId == 0)
                errors.Add("steamAppIds contains zero");
        return errors;
    }
}

internal sealed record SnapshotInstance
{
    public string Type { get; init; } = string.Empty;
    public string? DisplayName { get; init; }
    public string Loader { get; init; } = string.Empty;
    public IReadOnlyList<uint> SteamAppIds { get; init; } = [];
    public IReadOnlyList<string> Executables { get; init; } = [];
    public string? DataFolder { get; init; }
    public string? InternalFolder { get; init; }

    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(Type))
            errors.Add("instance type is empty");
        if (string.IsNullOrWhiteSpace(Loader) || Loader.Length > 64)
            errors.Add("instance loader is empty or too long");
        foreach (var appId in SteamAppIds)
            if (appId == 0)
                errors.Add("instance steam app id is zero");
        foreach (var executable in Executables)
            if (string.IsNullOrWhiteSpace(executable) || executable.Any(char.IsControl))
                errors.Add($"instance executable '{executable}' is empty or has a control character");
        return errors;
    }
}

internal sealed record SnapshotLoader
{
    public string PackageId { get; init; } = string.Empty;
    public string Owner { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string Loader { get; init; } = string.Empty;
    public string RootFolder { get; init; } = string.Empty;

    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        var (owner, name) = SnapshotDocument.SplitPackageId(PackageId);
        if (owner.Length == 0 || name.Length == 0)
            errors.Add($"packageId '{PackageId}' is not Owner-Name");
        if (Owner != owner || Name != name)
            errors.Add($"packageId '{PackageId}' disagrees with owner/name");
        if (string.IsNullOrWhiteSpace(Loader) || Loader.Length > 64)
            errors.Add($"loader for '{PackageId}' is empty or too long");
        if (string.IsNullOrWhiteSpace(RootFolder) || RootFolder.Any(char.IsControl))
            errors.Add($"rootFolder for '{PackageId}' is empty or has a control character");
        return errors;
    }
}

/// <summary>Only the upstream fields Rook consumes. Unknown fields are ignored because the
/// upstream schema may add presentation data at any time.</summary>
internal sealed class SchemaDocument
{
    public string? SchemaVersion { get; set; }
    public Dictionary<string, SchemaGame>? Games { get; set; }
    public Dictionary<string, SchemaCommunity>? Communities { get; set; }
    public List<SchemaModloaderPackage>? ModloaderPackages { get; set; }
}

internal sealed class SchemaGame
{
    public string? Label { get; set; }
    public SchemaMeta? Meta { get; set; }
    public List<SchemaDistribution>? Distributions { get; set; }
    public List<SchemaR2Modman>? R2modman { get; set; }
}

internal sealed class SchemaMeta
{
    public string? DisplayName { get; set; }
    public string? IconUrl { get; set; }
}

internal sealed class SchemaDistribution
{
    public string? Platform { get; set; }
    public string? Identifier { get; set; }
}

internal sealed class SchemaR2Modman
{
    public SchemaMeta? Meta { get; set; }
    public string? InternalFolderName { get; set; }
    public string? DataFolderName { get; set; }
    public List<SchemaDistribution>? Distributions { get; set; }
    public string? GameInstanceType { get; set; }
    public List<string>? ExeNames { get; set; }
    public string? PackageLoader { get; set; }
}

internal sealed class SchemaCommunity
{
    public string? DisplayName { get; set; }
    public bool? Listed { get; set; }
    public List<string>? AutolistPackageIds { get; set; }
}

internal sealed class SchemaModloaderPackage
{
    public string? PackageId { get; set; }
    public string? RootFolder { get; set; }
    public string? Loader { get; set; }
}
