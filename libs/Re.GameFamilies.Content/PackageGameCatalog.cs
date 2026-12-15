using System.Text.Json;
using System.Text.Json.Serialization;
using Re.GameKit;

namespace Re.GameFamilies.Content;

/// <summary>One community in a source's game catalog. A catalog entry is display/search data plus
/// the reason a game is or is not backed by a game pack; it never selects behavior.
/// <see cref="Support"/> is one of <see cref="SupportPack"/>, <see cref="SupportCurated"/> or
/// <see cref="SupportCatalog"/>.</summary>
public sealed record PackageCatalogGame
{
    /// <summary>A game with a generated, effect-capable pack.</summary>
    public const string SupportPack = "pack";

    /// <summary>A game with a hand-curated pack.</summary>
    public const string SupportCurated = "curated";

    /// <summary>A known game that no pack in this family can manage yet.</summary>
    public const string SupportCatalog = "catalog";

    /// <summary>A game that uses another loader family.</summary>
    public const string ReasonLoader = "loader";

    /// <summary>A game with no store distribution, so store primitives cannot discover it.</summary>
    public const string ReasonStore = "store";

    /// <summary>A game whose executable or data-folder facts are missing or unsafe.</summary>
    public const string ReasonFacts = "facts";

    /// <summary>A community with no loader package the generator can pin.</summary>
    public const string ReasonLoaderPackage = "loader-package";

    /// <summary>A game already owned by a compiled module in this launcher.</summary>
    public const string ReasonCompiledModule = "compiled-module";

    /// <summary>A game with no game instance at all.</summary>
    public const string ReasonInstances = "instances";

    /// <summary>A community the source no longer lists.</summary>
    public const string ReasonUnlisted = "unlisted";

    /// <summary>A loader package that would overwrite the game executable.</summary>
    public const string ReasonLoaderOverlap = "loader-overlap";

    /// <summary>A known loader package from a loader generation this family does not install.</summary>
    public const string ReasonLoaderVersion = "loader-version";

    /// <summary>A loader archive whose files fall outside the closed loader layout.</summary>
    public const string ReasonLoaderLayout = "loader-layout";

    /// <summary>A game whose mod placement needs per-community install rules this pack family
    /// deliberately does not express.</summary>
    public const string ReasonInstallRules = "install-rules";

    /// <summary>The pack id (the community label).</summary>
    public string Id { get; init; } = string.Empty;

    /// <summary>The display name from the ecosystem schema.</summary>
    public string DisplayName { get; init; } = string.Empty;

    /// <summary>The community slug; equal to <see cref="Id"/> in schema 1.</summary>
    public string Community { get; init; } = string.Empty;

    /// <summary>One of <see cref="SupportPack"/>, <see cref="SupportCurated"/> or
    /// <see cref="SupportCatalog"/>.</summary>
    public string Support { get; init; } = string.Empty;

    /// <summary>For <see cref="SupportCatalog"/>, why this game has no pack; otherwise null.</summary>
    public string? Reason { get; init; }

    /// <summary>Store kind to provider-owned app id, when the game names a store distribution.</summary>
    public IReadOnlyDictionary<string, string> Stores { get; init; } =
        new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>Legacy catalog documents named the first Steam app id directly. Accepted on read
    /// and normalized into <see cref="Stores"/>; never written by the generator.</summary>
    [JsonPropertyName("steamAppId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public uint? LegacySteamAppId { get; init; }

    /// <summary>The instance's package loader key, for diagnostics and search.</summary>
    public string? Loader { get; init; }

    /// <summary>The instance's executable basenames, for diagnostics and search.</summary>
    public IReadOnlyList<string>? Executables { get; init; }

    /// <summary>The Unity data folder basename, when the schema names one.</summary>
    public string? DataFolder { get; init; }

    /// <summary>The pack id that backs this game, or null for a catalog-only game.</summary>
    public string? PackId { get; init; }
}

/// <summary>The generated catalog document published by one package source.</summary>
public sealed record PackageGameCatalogDocument
{
    /// <summary>The catalog document schema this reader accepts.</summary>
    public const int SupportedSchema = 1;

    /// <summary>The document schema.</summary>
    public int Schema { get; init; }

    /// <summary>The document kind, declared by the source descriptor.</summary>
    public string Kind { get; init; } = string.Empty;

    /// <summary>The upstream source, declared by the source descriptor.</summary>
    public string Source { get; init; } = string.Empty;

    /// <summary>The pinned upstream revision (a UTC date).</summary>
    public string Revision { get; init; } = string.Empty;

    /// <summary>The upstream ecosystem schema version.</summary>
    public string SchemaVersion { get; init; } = string.Empty;

    /// <summary>Every catalog entry, sorted by id.</summary>
    public IReadOnlyList<PackageCatalogGame>? Games { get; init; }
}

/// <summary>A parsed catalog plus per-entry diagnostics. A malformed entry is a diagnostic and
/// does not hide the healthy entries.</summary>
public sealed class PackageGameCatalog
{
    private static readonly string[] Supports =
    [
        PackageCatalogGame.SupportPack,
        PackageCatalogGame.SupportCurated,
        PackageCatalogGame.SupportCatalog,
    ];

    private static readonly string[] Reasons =
    [
        PackageCatalogGame.ReasonLoader,
        PackageCatalogGame.ReasonStore,
        PackageCatalogGame.ReasonFacts,
        PackageCatalogGame.ReasonLoaderPackage,
        PackageCatalogGame.ReasonCompiledModule,
        PackageCatalogGame.ReasonInstances,
        PackageCatalogGame.ReasonUnlisted,
        PackageCatalogGame.ReasonLoaderOverlap,
        PackageCatalogGame.ReasonLoaderVersion,
        PackageCatalogGame.ReasonLoaderLayout,
        PackageCatalogGame.ReasonInstallRules,
    ];

    private readonly Dictionary<string, PackageCatalogGame> _byId;

    private PackageGameCatalog(
        IReadOnlyList<PackageCatalogGame> games,
        IReadOnlyList<string> errors)
    {
        Games = games;
        Errors = errors;
        _byId = games.ToDictionary(game => game.Id, StringComparer.Ordinal);
    }

    /// <summary>The valid catalog entries, sorted by id.</summary>
    public IReadOnlyList<PackageCatalogGame> Games { get; }

    /// <summary>Document and per-entry diagnostics; empty for a catalog the generator wrote.</summary>
    public IReadOnlyList<string> Errors { get; }

    /// <summary>An empty catalog with diagnostics, for a source whose resource is missing.</summary>
    public static PackageGameCatalog Empty(params string[] errors) => new([], errors);

    /// <summary>Finds a catalog entry by the community label.</summary>
    public PackageCatalogGame? Find(string id) =>
        _byId.TryGetValue(id, out var game) ? game : null;

    /// <summary>Combines every registered source catalog into one read view.</summary>
    public static PackageGameCatalog Combine(IEnumerable<PackageGameCatalog> catalogs)
    {
        ArgumentNullException.ThrowIfNull(catalogs);
        var games = new List<PackageCatalogGame>();
        var errors = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var any = false;
        foreach (var catalog in catalogs)
        {
            any = true;
            errors.AddRange(catalog.Errors);
            foreach (var game in catalog.Games)
            {
                if (!seen.Add(game.Id))
                {
                    errors.Add($"catalog: duplicate game id '{game.Id}' across sources");
                    continue;
                }
                games.Add(game);
            }
        }
        if (!any)
            errors.Add("No package source provider is registered.");
        return new PackageGameCatalog(
            games.OrderBy(game => game.Id, StringComparer.Ordinal).ToArray(),
            errors);
    }

    /// <summary>Parses a catalog document for one descriptor. Unknown fields are refused.</summary>
    public static PackageGameCatalog Parse(string json, PackageSourceDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(json);
        PackageGameCatalogDocument? document;
        try
        {
            document = JsonSerializer.Deserialize<PackageGameCatalogDocument>(
                json, PackageGameCatalogJson.Options);
        }
        catch (JsonException exception)
        {
            return new PackageGameCatalog([], [$"catalog: {exception.Message}"]);
        }
        return FromDocument(document, descriptor);
    }

    /// <summary>Parses a catalog document directly from its UTF-8 bytes. Unknown fields are
    /// refused and diagnostics are identical to <see cref="Parse(string, PackageSourceDescriptor)"/>.</summary>
    public static PackageGameCatalog Parse(
        ReadOnlySpan<byte> utf8Json,
        PackageSourceDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        PackageGameCatalogDocument? document;
        try
        {
            document = JsonSerializer.Deserialize<PackageGameCatalogDocument>(
                utf8Json, PackageGameCatalogJson.Options);
        }
        catch (JsonException exception)
        {
            return new PackageGameCatalog([], [$"catalog: {exception.Message}"]);
        }
        return FromDocument(document, descriptor);
    }

    private static PackageGameCatalog FromDocument(
        PackageGameCatalogDocument? document,
        PackageSourceDescriptor descriptor)
    {
        if (document is null)
            return new PackageGameCatalog([], ["catalog: the document is empty."]);

        var errors = new List<string>();
        if (document.Schema != PackageGameCatalogDocument.SupportedSchema)
            errors.Add($"catalog: schema {document.Schema} is not {PackageGameCatalogDocument.SupportedSchema}");
        if (document.Kind != descriptor.CatalogKind)
            errors.Add($"catalog: kind '{document.Kind}' is not '{descriptor.CatalogKind}'");
        if (document.Source != descriptor.UpstreamSource)
            errors.Add($"catalog: source '{document.Source}' is not '{descriptor.UpstreamSource}'");
        if (string.IsNullOrWhiteSpace(document.Revision))
            errors.Add("catalog: revision is empty");
        if (string.IsNullOrWhiteSpace(document.SchemaVersion))
            errors.Add("catalog: schemaVersion is empty");
        if (document.Games is null || document.Games.Count == 0)
        {
            errors.Add("catalog: games is empty");
            return new PackageGameCatalog([], errors);
        }
        if (document.Games.Count > 4096)
        {
            errors.Add("catalog: games lists too many entries");
            return new PackageGameCatalog([], errors);
        }

        var games = new List<PackageCatalogGame>(document.Games.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var game in document.Games)
        {
            if (game is null)
            {
                errors.Add("catalog: games contains a null entry");
                continue;
            }
            if (game.LegacySteamAppId is 0)
            {
                errors.Add($"catalog {game.Id}: steamAppId is zero");
                continue;
            }
            var normalized = NormalizeStores(game);
            var entryErrors = Validate(normalized);
            if (entryErrors.Count > 0)
            {
                errors.AddRange(entryErrors.Select(error => $"catalog {game.Id}: {error}"));
                continue;
            }
            if (!seen.Add(game.Id))
            {
                errors.Add($"catalog: duplicate game id '{game.Id}'");
                continue;
            }
            games.Add(normalized);
        }
        return new PackageGameCatalog(
            games.OrderBy(game => game.Id, StringComparer.Ordinal).ToArray(),
            errors);
    }

    private static bool IsId(string value)
    {
        if (value.Length is 0 or > 64)
            return false;
        var first = value[0];
        if (!char.IsAsciiLetterLower(first) && !char.IsAsciiDigit(first))
            return false;
        for (var index = 1; index < value.Length; index++)
        {
            var character = value[index];
            if (!char.IsAsciiLetterLower(character)
                && !char.IsAsciiDigit(character)
                && character != '-')
            {
                return false;
            }
        }
        return true;
    }

    private static PackageCatalogGame NormalizeStores(PackageCatalogGame game)
    {
        if (game.LegacySteamAppId is not { } legacy)
        {
            return game.Stores is null
                ? game with { Stores = new Dictionary<string, string>(StringComparer.Ordinal) }
                : game;
        }
        var stores = new Dictionary<string, string>(StringComparer.Ordinal);
        if (game.Stores is not null)
        {
            foreach (var (kind, id) in game.Stores)
                stores[kind] = id;
        }
        stores.TryAdd(
            "steam",
            legacy.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return game with { Stores = stores, LegacySteamAppId = null };
    }

    private static IReadOnlyList<string> Validate(PackageCatalogGame game)
    {
        var errors = new List<string>();
        if (!IsId(game.Id))
            errors.Add("id is not a lowercase token");
        if (string.IsNullOrWhiteSpace(game.DisplayName) || game.DisplayName.Length > 120
            || game.DisplayName.Any(char.IsControl))
            errors.Add("displayName is empty, too long or contains a control character");
        if (!string.Equals(game.Community, game.Id, StringComparison.Ordinal))
            errors.Add("community does not match id");
        if (!Supports.Contains(game.Support, StringComparer.Ordinal))
        {
            errors.Add($"support '{game.Support}' is not a known value");
        }
        else if (string.Equals(game.Support, PackageCatalogGame.SupportCatalog, StringComparison.Ordinal))
        {
            if (game.Reason is null || !Reasons.Contains(game.Reason, StringComparer.Ordinal))
                errors.Add($"reason '{game.Reason}' is not a known catalog reason");
            if (game.PackId is not null)
                errors.Add("a catalog-only game must not name a pack id");
        }
        else if (game.Reason is not null)
        {
            errors.Add("a supported game must not carry a reason");
        }
        else if (!string.Equals(game.PackId, game.Id, StringComparison.Ordinal))
        {
            errors.Add("packId must equal the game id");
        }
        if (game.Stores is not null)
        {
            foreach (var (kind, id) in game.Stores)
            {
                if (!IsId(kind))
                    errors.Add($"store kind '{kind}' is not a lowercase token");
                if (string.IsNullOrWhiteSpace(id)
                    || id.Length > 128
                    || id.Any(char.IsControl)
                    || id.Any(char.IsWhiteSpace))
                {
                    errors.Add($"store '{kind}' has an empty or invalid app id");
                }
            }
        }
        if (game.Loader is not null && game.Loader.Length is 0 or > 64)
            errors.Add("loader is empty or too long");
        if (game.Executables is not null)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var executable in game.Executables)
            {
                if (executable is null
                    || !PathSafety.TryFileStem(executable, 128, out _)
                    || !seen.Add(executable))
                {
                    errors.Add($"executable '{executable}' is not a unique basename");
                }
            }
        }
        if (game.DataFolder is not null
            && !PathSafety.TryFileStem(game.DataFolder, 128, out _))
        {
            errors.Add("dataFolder is not a basename");
        }
        return errors;
    }
}

/// <summary>The strict reader options for a generated catalog.</summary>
public static class PackageGameCatalogJson
{
    /// <summary>Refuses unknown fields, comments and trailing commas.</summary>
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        ReadCommentHandling = JsonCommentHandling.Disallow,
        AllowTrailingCommas = false,
    };
}
