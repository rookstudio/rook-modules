using System.Text.Json;
using System.Text.Json.Serialization;
using Re.GameFamilies.Content;
using Re.GameFamilies.Loaders;
using Re.GameKit;

namespace Re.GameFamilies.Recipes;

/// <summary>A closed game pack: data that selects compiled primitives and carries no executable
/// behavior. The model refuses unknown JSON fields and every field is checked before a pack can
/// contribute a card or a command.</summary>
public sealed record GamePack
{
    public const string KindName = "game-pack";
    public const int SupportedSchema = 1;
    public const int SupportedRuntime = 1;

    private static readonly string[] SharedPrimitives =
    [
        "unity.local-low",
        "launch.direct",
        "launch.direct-script",
        "netplay.direct-endpoint",
    ];

    public int Schema { get; init; }
    public string Kind { get; init; } = string.Empty;
    public string Family { get; init; } = string.Empty;
    public string Id { get; init; } = string.Empty;
    public string Version { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public IReadOnlyList<string>? Aliases { get; init; }
    public PackUpstream Upstream { get; init; } = new();
    public PackRequires Requires { get; init; } = new();
    public PackGame Game { get; init; } = new();
    public PackSource Source { get; init; } = new();
    public PackLoader Loader { get; init; } = new();
    public PackProfile Profile { get; init; } = new();
    public PackStorage? Storage { get; init; }
    public PackLaunch Launch { get; init; } = new();

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PackArt? Art { get; init; }
    public JsonElement? Share { get; init; }
    public JsonElement? Netplay { get; init; }
    public string Provenance { get; init; } = string.Empty;

    [JsonIgnore]
    public string EcosystemId => $"eco:{Id}";

    /// <summary>True only when the pack's bytes were admitted by a signed source: the embedded
    /// index covered by the module signature, or a separately shipped index whose detached
    /// signature the host verified. Never read from the pack document.</summary>
    [JsonIgnore]
    public bool Trusted { get; init; }

    /// <summary>The SHA-256 the admitting index recorded for this document. Null for an untrusted
    /// pack; a revocation check uses it to match one exact version.</summary>
    [JsonIgnore]
    public string? AdmissionDigest { get; init; }

    /// <summary>True only for a pack loaded from a separately shipped feed. Embedded packs are
    /// admitted by the module signature and use module-level revocation; external packs use the
    /// host pack-admission port.</summary>
    [JsonIgnore]
    public bool External { get; init; }

    /// <summary>True only when this pack's source and loader families are registered and its
    /// declared primitives match their descriptors.</summary>
    public bool IsEffectfulSupported(
        LoaderFamilyRegistry families,
        PackageSourceRegistry sources)
    {
        ArgumentNullException.ThrowIfNull(families);
        ArgumentNullException.ThrowIfNull(sources);
        if (!Trusted || Provenance != "official-signed")
            return false;
        if (Source is null || sources.FindDescriptor(Source.Kind) is not { } source)
            return false;
        if (Requires is not { Primitives: { } primitives })
            return false;
        return primitives.Contains(source.Primitive, StringComparer.Ordinal)
            && FamilyMatchesLoader(families, primitives);
    }

    private bool FamilyMatchesLoader(
        LoaderFamilyRegistry families,
        IReadOnlyCollection<string> primitives)
    {
        if (Loader is null || Profile is null)
            return false;
        var family = families.Find(Loader.Primitive);
        return family is not null
            && string.Equals(Family, family.Family, StringComparison.Ordinal)
            && string.Equals(Profile.Primitive, family.ProfilePrimitive, StringComparison.Ordinal)
            && string.Equals(
                Profile.Variant,
                family.ProfileVariant ?? string.Empty,
                StringComparison.Ordinal)
            && primitives.Contains(family.Primitive, StringComparer.Ordinal)
            && primitives.Contains(family.ProfilePrimitive, StringComparer.Ordinal);
    }

    /// <summary>Validates against the loader and package-source providers the composition
    /// registered. A missing provider is a diagnostic, never a crash.</summary>
    public IReadOnlyList<string> Validate(
        LoaderFamilyRegistry families,
        PackageSourceRegistry sources)
    {
        ArgumentNullException.ThrowIfNull(families);
        ArgumentNullException.ThrowIfNull(sources);
        return Validate(PackVocabulary.CreateSnapshot(families, sources));
    }

    internal IReadOnlyList<string> Validate(PackValidationSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var errors = new List<string>();
        if (Upstream is null || Requires is null || Game is null || Source is null
            || Loader is null || Profile is null || Launch is null)
        {
            errors.Add("pack is missing one or more required sections");
            return errors;
        }
        if (Schema != SupportedSchema)
            errors.Add($"schema {Schema} is not {SupportedSchema}");
        if (Kind != KindName)
            errors.Add($"kind '{Kind}' is not '{KindName}'");
        if (!snapshot.SupportedFamilies.Contains(Family))
            errors.Add($"family '{Family}' is not a supported family");
        if (!IsPackId(Id))
            errors.Add($"id '{Id}' is not a lowercase pack id");
        if (!IsVersion(Version))
            errors.Add($"version '{Version}' is not semantic version text");
        if (string.IsNullOrWhiteSpace(DisplayName) || DisplayName.Length > 120
            || HasControl(DisplayName))
            errors.Add("displayName is empty, too long or contains a control character");
        if (Aliases is { Count: > 0 })
        {
            var invalidAlias = false;
            var seenAliases = new HashSet<string>(StringComparer.Ordinal);
            var duplicateAlias = false;
            foreach (var alias in Aliases)
            {
                if (alias is null || string.IsNullOrWhiteSpace(alias) || alias.Length > 64
                    || HasControl(alias))
                {
                    invalidAlias = true;
                    continue;
                }
                if (!seenAliases.Add(alias))
                    duplicateAlias = true;
            }
            if (invalidAlias)
                errors.Add("aliases contain an empty, too long or control-bearing value");
            if (duplicateAlias)
                errors.Add("aliases contain a duplicate");
        }

        var sourceDescriptors = snapshot.Sources;
        snapshot.SourceByKind.TryGetValue(Source.Kind, out var sourceDescriptor);
        var hasUpstreamSource = false;
        foreach (var candidate in sourceDescriptors)
        {
            if (string.Equals(candidate.UpstreamSource, Upstream.Source, StringComparison.Ordinal))
            {
                hasUpstreamSource = true;
                break;
            }
        }
        if (!hasUpstreamSource
            || string.IsNullOrWhiteSpace(Upstream.Revision)
            || string.IsNullOrWhiteSpace(Upstream.Label))
            errors.Add("upstream source/revision/label is incomplete");
        if (Requires.MinRuntime > SupportedRuntime)
            errors.Add($"minRuntime {Requires.MinRuntime} is newer than this runtime");
        var knownPrimitives = snapshot.KnownPrimitives;
        var declaredStores = (Game.Stores ?? [])
            .Where(store => store is not null && !string.IsNullOrWhiteSpace(store.Kind))
            .ToArray();
        var storePrimitives = new HashSet<string>(StringComparer.Ordinal);
        foreach (var store in declaredStores)
        {
            storePrimitives.Add(store.Kind + ".discover");
            storePrimitives.Add(store.Kind + ".handoff");
        }
        if (Requires.Primitives is null || Requires.Primitives.Count == 0)
        {
            errors.Add("requires.primitives is empty");
        }
        else
        {
            foreach (var primitive in Requires.Primitives)
                if (!knownPrimitives.Contains(primitive) && !storePrimitives.Contains(primitive))
                    errors.Add($"unknown primitive '{primitive}'");
            foreach (var store in declaredStores)
            {
                if (!ContainsOrdinal(Requires.Primitives, store.Kind + ".discover")
                    && !ContainsOrdinal(Requires.Primitives, store.Kind + ".handoff"))
                {
                    errors.Add(
                        $"store kind '{store.Kind}' declares no {store.Kind}.discover or "
                        + $"{store.Kind}.handoff primitive");
                }
            }
        }

        errors.AddRange(Game.Validate());
        if (sourceDescriptor is null)
        {
            errors.Add(
                $"source.kind '{Source.Kind}' is not a registered package source kind");
        }
        else if (Requires.Primitives is not null
            && !ContainsOrdinal(Requires.Primitives, sourceDescriptor.Primitive))
        {
            errors.Add(
                $"requires.primitives does not list the source primitive "
                + $"'{sourceDescriptor.Primitive}'");
        }
        if (!IsSlug(Source.Community))
            errors.Add($"source.community '{Source.Community}' is not a community slug");

        errors.AddRange(Loader.Validate(snapshot.FamilyByPrimitive.GetValueOrDefault(Loader.Primitive)));
        if (Requires.Primitives is not null
            && !ContainsOrdinal(Requires.Primitives, Loader.Primitive))
        {
            errors.Add(
                $"requires.primitives does not list the loader primitive '{Loader.Primitive}'");
        }
        if (Requires.Primitives is not null
            && !ContainsOrdinal(Requires.Primitives, Profile.Primitive))
        {
            errors.Add(
                $"requires.primitives does not list the profile primitive '{Profile.Primitive}'");
        }
        var executables = new HashSet<string>(
            Game.Executables ?? [],
            StringComparer.OrdinalIgnoreCase);
        if (Loader.TopLevelFiles is { Count: > 0 } topLevelFiles)
        {
            foreach (var top in topLevelFiles)
            {
                if (executables.Contains(top))
                    errors.Add($"loader top-level file '{top}' is a game executable");
            }
        }
        var loaderFamily = snapshot.FamilyByPrimitive.GetValueOrDefault(Loader.Primitive);
        if (loaderFamily is null)
        {
            errors.Add($"loader.primitive '{Loader.Primitive}' is not supported");
        }
        else
        {
            if (!string.Equals(Family, loaderFamily.Family, StringComparison.Ordinal))
            {
                errors.Add(
                    $"family '{Family}' does not match loader primitive "
                    + $"'{Loader.Primitive}' ({loaderFamily.Family})");
            }
            if (!string.Equals(
                    Profile.Primitive,
                    loaderFamily.ProfilePrimitive,
                    StringComparison.Ordinal))
            {
                errors.Add(
                    $"profile.primitive '{Profile.Primitive}' does not match "
                    + $"'{loaderFamily.ProfilePrimitive}'");
            }
            if (!string.Equals(
                    Profile.Variant,
                    loaderFamily.ProfileVariant ?? string.Empty,
                    StringComparison.Ordinal))
            {
                errors.Add(
                    $"profile.variant '{Profile.Variant}' is not "
                    + $"'{loaderFamily.ProfileVariant ?? string.Empty}'");
            }
        }
        if (Storage is { } storage)
        {
            if (storage.Primitive != "unity.local-low")
                errors.Add($"storage.primitive '{storage.Primitive}' is not supported");
            if (!IsFileStem(storage.Company))
                errors.Add($"storage.company '{storage.Company}' is not a single path token");
            if (!IsFileStem(storage.Product))
                errors.Add($"storage.product '{storage.Product}' is not a single path token");
            if (Requires.Primitives is null
                || !ContainsOrdinal(Requires.Primitives, "unity.local-low"))
                errors.Add("storage requires the unity.local-low primitive");
        }
        else if (Requires.Primitives is not null
            && ContainsOrdinal(Requires.Primitives, "unity.local-low"))
        {
            errors.Add("unity.local-low is listed without a storage block");
        }

        if (Launch.Modes is null || Launch.Modes.Count == 0)
        {
            errors.Add("launch.modes is empty");
        }
        else
        {
            var allowedModes = new HashSet<string>(StringComparer.Ordinal)
            {
                "store-handoff", "direct", "direct-script", "loader",
            };
            foreach (var store in declaredStores)
                allowedModes.Add(store.Kind + "-handoff");
            foreach (var mode in Launch.Modes)
                if (!allowedModes.Contains(mode))
                    errors.Add($"unknown launch mode '{mode}'");
        }
        if (Launch.Modes is null || !ContainsOrdinal(Launch.Modes, Launch.Default))
            errors.Add($"launch.default '{Launch.Default}' is not in launch.modes");
        if (Launch.Default == "loader" && string.IsNullOrWhiteSpace(Loader.Launcher))
            errors.Add("loader launch requires loader.launcher");
        if (!string.IsNullOrEmpty(Launch.Script))
        {
            if (!IsFileStem(Launch.Script))
                errors.Add($"launch.script '{Launch.Script}' is not a safe basename");
            if (Loader.TopLevelFiles is null
                || !ContainsOrdinal(Loader.TopLevelFiles, Launch.Script))
                errors.Add($"launch.script '{Launch.Script}' is not a loader top-level file");
            if (Loader.AllowedPaths is null
                || !ContainsOrdinal(Loader.AllowedPaths, Launch.Script))
                errors.Add($"launch.script '{Launch.Script}' is not a loader allowed path");
            if (Launch.Default is not ("direct" or "direct-script"))
                errors.Add("launch.script requires a direct or direct-script launch default");
        }
        else if (Launch.Default == "direct-script")
        {
            errors.Add("direct-script launch requires launch.script");
        }
        if (Requires.Primitives is not null)
        {
            string? handoffKind = null;
            if (string.Equals(Launch.Default, "store-handoff", StringComparison.Ordinal))
            {
                handoffKind = declaredStores.FirstOrDefault()?.Kind;
                if (handoffKind is null)
                    errors.Add("store-handoff launch requires a declared store");
            }
            else if (Launch.Default.EndsWith("-handoff", StringComparison.Ordinal))
            {
                var kind = Launch.Default[..^"-handoff".Length];
                handoffKind = declaredStores
                    .FirstOrDefault(store => string.Equals(store.Kind, kind, StringComparison.Ordinal))
                    ?.Kind;
                if (handoffKind is null)
                {
                    errors.Add(
                        $"launch.default '{Launch.Default}' does not match a declared store kind");
                }
            }
            if (handoffKind is not null
                && !ContainsOrdinal(Requires.Primitives, handoffKind + ".handoff"))
            {
                errors.Add(
                    $"{Launch.Default} launch lacks the {handoffKind}.handoff primitive");
            }
            if (Launch.Default is "direct" or "direct-script" or "loader"
                && !ContainsOrdinal(Requires.Primitives, "launch.direct")
                && !ContainsOrdinal(Requires.Primitives, "launch.direct-script"))
                errors.Add("direct launch lacks a launch primitive");
        }

        if (Art is { } art)
            errors.AddRange(art.Validate());
        if (Share is { } share && share.ValueKind != JsonValueKind.Null)
            errors.Add("share is not null in recipe v1");
        if (Netplay is { } netplay && netplay.ValueKind != JsonValueKind.Null)
            errors.Add("netplay is not null in recipe v1");
        if (Provenance != "official-signed")
            errors.Add($"provenance '{Provenance}' is not official-signed");

        return errors;
    }

    /// <summary>A store kind is a lowercase token with hyphens, such as <c>example-store</c>.</summary>
    public static bool IsStoreKind(string? value)
    {
        if (value is null || value.Length is 0 or > 32)
            return false;
        if (!char.IsAsciiLetterLower(value[0]) && !char.IsAsciiDigit(value[0]))
            return false;
        foreach (var character in value)
        {
            if (!(char.IsAsciiLetterLower(character) || char.IsAsciiDigit(character)
                || character == '-'))
                return false;
        }
        return true;
    }

    public static bool IsSlug(string value)
    {
        if (value.Length is 0 or > 64)
            return false;
        foreach (var character in value)
        {
            if (!(char.IsAsciiLetterOrDigit(character) || character is '-' or '_'))
                return false;
        }
        return true;
    }

    public static bool IsFileStem(string value)
    {
        if (value.Length is 0 or > 128 || value is "." or ".."
            || !string.Equals(value, value.Trim(), StringComparison.Ordinal))
            return false;
        foreach (var character in value)
        {
            if (character is '/' or '\\' or ':' or '\0' || char.IsControl(character))
                return false;
        }
        return true;
    }

    public static bool IsVersion(string value)
    {
        if (string.IsNullOrEmpty(value))
            return false;
        var position = 0;
        for (var part = 0; part < 3; part++)
        {
            var start = position;
            while (position < value.Length && char.IsAsciiDigit(value[position]))
                position++;
            if (position == start)
                return false;
            if (part == 2)
                break;
            if (position >= value.Length || value[position] != '.')
                return false;
            position++;
        }
        if (position == value.Length)
            return true;
        if (value[position] != '-')
            return false;
        position++;
        if (position == value.Length)
            return false;
        for (; position < value.Length; position++)
        {
            var character = value[position];
            if (!(char.IsAsciiLetterOrDigit(character) || character is '-' or '.'))
                return false;
        }
        return true;
    }

    internal static bool IsPackId(string value)
    {
        if (value.Length is 0 or > 64
            || !(char.IsAsciiDigit(value[0]) || char.IsAsciiLetterLower(value[0])))
            return false;
        foreach (var character in value)
        {
            if (!(char.IsAsciiLetterLower(character) || char.IsAsciiDigit(character)
                || character == '-'))
                return false;
        }
        return true;
    }

    internal static bool IsStorageKey(string value) => IsPackId(value);

    internal static bool IsSha256(string value)
    {
        if (value.Length != 64)
            return false;
        foreach (var character in value)
        {
            if (!(char.IsAsciiHexDigit(character)))
                return false;
        }
        return true;
    }

    internal static bool IsLowerSha256(string value)
    {
        if (value.Length != 64)
            return false;
        foreach (var character in value)
        {
            if (!(char.IsAsciiDigit(character) || character is >= 'a' and <= 'f'))
                return false;
        }
        return true;
    }

    internal static bool HasControl(string value)
    {
        foreach (var character in value)
            if (char.IsControl(character))
                return true;
        return false;
    }

    internal static bool ContainsOrdinal(IReadOnlyList<string> values, string target)
    {
        for (var index = 0; index < values.Count; index++)
            if (string.Equals(values[index], target, StringComparison.Ordinal))
                return true;
        return false;
    }

    /// <summary>The closed pack primitive vocabulary: the loader facts of every descriptor plus
    /// the source facts of every registered package source.</summary>
    public static IReadOnlySet<string> KnownPrimitives(
        IEnumerable<LoaderFamily> families,
        IEnumerable<PackageSourceDescriptor> sources)
    {
        ArgumentNullException.ThrowIfNull(families);
        ArgumentNullException.ThrowIfNull(sources);
        var primitives = new HashSet<string>(SharedPrimitives, StringComparer.Ordinal);
        foreach (var family in families)
        {
            primitives.Add(family.Primitive);
            primitives.Add(family.ProfilePrimitive);
        }
        foreach (var source in sources)
            primitives.Add(source.Primitive);
        return primitives;
    }

    /// <summary>A pack family is supported exactly when a loader descriptor names it.</summary>
    public static bool IsSupportedFamily(
        string family,
        IEnumerable<LoaderFamily> families) =>
        families.Any(candidate =>
            string.Equals(candidate.Family, family, StringComparison.Ordinal));
}

public sealed record PackUpstream
{
    public string Source { get; init; } = string.Empty;
    public string Revision { get; init; } = string.Empty;
    public string Label { get; init; } = string.Empty;
}

public sealed record PackRequires
{
    public int MinRuntime { get; init; }
    public IReadOnlyList<string> Primitives { get; init; } = [];
}

public sealed record PackGame
{
    public IReadOnlyList<PackStore> Stores { get; init; } = [];
    public IReadOnlyList<string> ProcessNames { get; init; } = [];
    public IReadOnlyList<string> Executables { get; init; } = [];
    public string UserDataFolder { get; init; } = string.Empty;
    public string StorageKey { get; init; } = string.Empty;

    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (Stores is null || ProcessNames is null || Executables is null)
        {
            errors.Add("game lists are missing");
            return errors;
        }
        if (Stores.Count != 1)
            errors.Add("game.stores must contain exactly one store");
        foreach (var store in Stores)
        {
            if (store is null)
            {
                errors.Add("game.stores contains a null entry");
                continue;
            }
            if (!GamePack.IsStoreKind(store.Kind))
                errors.Add($"store kind '{store.Kind}' is not a store token");
            if (store.AppId.IsEmpty)
                errors.Add("store appId is empty");
            else if (store.AppId.Value.Length > 128
                || store.AppId.Value.Any(char.IsControl)
                || store.AppId.Value.Any(char.IsWhiteSpace)
                || store.AppId.Value.Contains('/', StringComparison.Ordinal)
                || store.AppId.Value.Contains('\\', StringComparison.Ordinal))
                errors.Add("store appId is not a single token");
        }
        if (ProcessNames.Count == 0)
            errors.Add("game.processNames is empty");
        foreach (var name in ProcessNames)
            if (name is null || !IsToken(name))
                errors.Add($"process name '{name}' is not a basename");
        if (Executables.Count == 0)
            errors.Add("game.executables is empty");
        foreach (var name in Executables)
            if (name is null || !IsToken(name))
                errors.Add($"executable '{name}' is not a basename");
        if (!GamePack.IsFileStem(UserDataFolder))
            errors.Add($"userDataFolder '{UserDataFolder}' is not a single path token");
        if (!GamePack.IsStorageKey(StorageKey))
            errors.Add($"storageKey '{StorageKey}' is not a lowercase token");
        return errors;
    }

    private static bool IsToken(string value) =>
        PathSafety.TryFileStem(value, 128, out _);
}

public sealed record PackStore
{
    public string Kind { get; init; } = string.Empty;
    public StoreAppId AppId { get; init; } = new(string.Empty);
}

/// <summary>A provider-owned store app id. Existing pack documents carry a numeric <c>appId</c>;
/// the converter accepts both numbers and strings and writes numeric ids as numbers so generated
/// documents keep their compatible shape while stores with non-numeric ids use strings.</summary>
[JsonConverter(typeof(StoreAppIdJsonConverter))]
public readonly record struct StoreAppId(string Value)
{
    /// <summary>True when the id is absent or blank.</summary>
    public bool IsEmpty => string.IsNullOrWhiteSpace(Value);

    /// <summary>Accepts string ids from packs and code.</summary>
    public static implicit operator StoreAppId(string? value) => new(value ?? string.Empty);

    /// <summary>Accepts legacy numeric ids in object initializers.</summary>
    public static implicit operator StoreAppId(int value) =>
        new(value.ToString(System.Globalization.CultureInfo.InvariantCulture));

    /// <summary>Accepts legacy unsigned ids in object initializers.</summary>
    public static implicit operator StoreAppId(uint value) =>
        new(value.ToString(System.Globalization.CultureInfo.InvariantCulture));

    /// <summary>Reads the id as a plain string.</summary>
    public static implicit operator string(StoreAppId value) => value.Value ?? string.Empty;

    /// <inheritdoc />
    public override string ToString() => Value ?? string.Empty;
}

/// <summary>Strict JSON reader/writer for <see cref="StoreAppId"/> with legacy numeric support.</summary>
public sealed class StoreAppIdJsonConverter : JsonConverter<StoreAppId>
{
    /// <inheritdoc />
    public override StoreAppId Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
            return new StoreAppId(reader.GetString() ?? string.Empty);
        if (reader.TokenType == JsonTokenType.Number)
        {
            if (reader.TryGetUInt64(out var unsigned))
                return new StoreAppId(unsigned.ToString(
                    System.Globalization.CultureInfo.InvariantCulture));
            if (reader.TryGetInt64(out var signed))
                return new StoreAppId(signed.ToString(
                    System.Globalization.CultureInfo.InvariantCulture));
            throw new JsonException("store appId number is not an integer");
        }
        if (reader.TokenType == JsonTokenType.Null)
            return new StoreAppId(string.Empty);
        throw new JsonException("store appId must be a string or integer");
    }

    /// <inheritdoc />
    public override void Write(
        Utf8JsonWriter writer,
        StoreAppId value,
        JsonSerializerOptions options)
    {
        var text = value.Value ?? string.Empty;
        if (text.Length > 0
            && (text[0] != '0' || text.Length == 1)
            && text.All(char.IsAsciiDigit)
            && ulong.TryParse(
                text,
                System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture,
                out var numeric))
        {
            writer.WriteNumberValue(numeric);
            return;
        }
        writer.WriteStringValue(text);
    }
}

public sealed record PackSource
{
    public string Kind { get; init; } = string.Empty;
    public string Community { get; init; } = string.Empty;
}

public sealed record PackLoader
{
    public string Primitive { get; init; } = string.Empty;
    public PackLoaderPackage Package { get; init; } = new();

    /// <summary>The archive wrapper folder. Null means the package name; the empty string means
    /// the archive is unwrapped and its files sit at the root.</summary>
    [System.Text.Json.Serialization.JsonIgnore(
        Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? RootFolder { get; init; }

    /// <summary>Reviewed loader-owned directories beyond the primitive's base roots, such as a
    /// stripped-corlib folder. Only a closed set and a Unity version pattern are accepted.</summary>
    [System.Text.Json.Serialization.JsonIgnore(
        Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public IReadOnlyList<string> ExtraRoots { get; init; } = [];
    public IReadOnlyList<string> TopLevelFiles { get; init; } = [];
    public IReadOnlyList<string> AllowedPaths { get; init; } = [];

    /// <summary>The loader's own executable, relative to the game directory. A loader can own
    /// exactly one launcher executable; it is the only executable allowed among top-level
    /// loader files.</summary>
    [System.Text.Json.Serialization.JsonIgnore(
        Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Launcher { get; init; }

    public IReadOnlyList<string> Validate(LoaderFamilyRegistry families)
    {
        ArgumentNullException.ThrowIfNull(families);
        return Validate(families.Find(Primitive));
    }

    internal IReadOnlyList<string> Validate(LoaderFamily? descriptor)
    {
        var errors = new List<string>();
        if (Package is null || AllowedPaths is null || TopLevelFiles is null)
        {
            errors.Add("loader package, allowedPaths or topLevelFiles is missing");
            return errors;
        }
        var baseRoots = descriptor?.BaseRoots;
        if (baseRoots is null)
            errors.Add($"loader.primitive '{Primitive}' is not supported");
        var preloader = descriptor?.Preloader;
        if (!GamePack.IsSlug(Package.Owner) || !GamePack.IsSlug(Package.Name))
            errors.Add("loader package owner/name are not tokens");
        if (!GamePack.IsVersion(Package.Version))
            errors.Add("loader package version is not semantic version text");
        if (!GamePack.IsSha256(Package.Sha256))
            errors.Add("loader package sha256 is not 64 hex characters");
        if (RootFolder is { Length: > 0 } && !GamePack.IsFileStem(RootFolder))
            errors.Add($"loader.rootFolder '{RootFolder}' is not a single path token");
        var extraRoots = new HashSet<string>(StringComparer.Ordinal);
        string? previousExtra = null;
        foreach (var root in ExtraRoots)
        {
            if (root is null || !IsExtraRoot(root))
            {
                errors.Add($"loader.extraRoots entry '{root}' is not a reviewed loader root");
                continue;
            }
            if (!extraRoots.Add(root))
                errors.Add($"loader.extraRoots entry '{root}' is duplicated");
            if (previousExtra is not null && string.CompareOrdinal(previousExtra, root) > 0)
                errors.Add($"loader.extraRoots is not sorted at '{root}'");
            previousExtra = root;
            if (baseRoots is not null
                && GamePack.ContainsOrdinal(baseRoots, root))
                errors.Add($"loader.extraRoots entry '{root}' is already a base root");
        }
        if (AllowedPaths.Count == 0)
            errors.Add("loader.allowedPaths is empty");
        if (preloader is not null && AllowedPaths.Count > 0
            && !GamePack.ContainsOrdinal(AllowedPaths, preloader))
        {
            errors.Add($"loader.allowedPaths lacks the {Primitive} preloader '{preloader}'");
        }

        var seen = new HashSet<string>(AllowedPaths.Count, StringComparer.Ordinal);
        foreach (var path in AllowedPaths)
        {
            if (path is null)
            {
                errors.Add("loader.allowedPaths contains a null entry");
                continue;
            }
            if (!PathSafety.TryRelative(path, out var normalized)
                || !string.Equals(normalized, path, StringComparison.Ordinal)
                || normalized.Contains('\\', StringComparison.Ordinal))
            {
                errors.Add($"loader path '{path}' is not a normalized relative path");
                continue;
            }
            if (!seen.Add(normalized))
                errors.Add($"loader path '{normalized}' is duplicated");
            if (!GamePack.ContainsOrdinal(TopLevelFiles, normalized)
                && !IsUnderRoot(normalized, baseRoots)
                && !IsUnderRoot(normalized, extraRoots))
            {
                errors.Add(
                    $"loader path '{normalized}' is outside the declared loader roots");
            }
        }
        var launcher = Launcher?.Trim() ?? string.Empty;
        if (launcher.Length > 0)
        {
            if (!PathSafety.TryRelative(launcher, out var launcherPath)
                || !string.Equals(launcherPath, launcher, StringComparison.Ordinal)
                || launcher.Contains('\\', StringComparison.Ordinal))
            {
                errors.Add($"loader.launcher '{launcher}' is not a normalized relative path");
            }
            else if (!launcherPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                errors.Add($"loader.launcher '{launcherPath}' is not an executable");
            }
            if (!seen.Contains(launcherPath))
            {
                errors.Add($"loader.launcher '{launcherPath}' is not in allowedPaths");
            }
            else if (!launcherPath.Contains('/', StringComparison.Ordinal)
                && !GamePack.ContainsOrdinal(TopLevelFiles, launcherPath))
            {
                errors.Add(
                    $"loader.launcher '{launcherPath}' is a root file that is not a top-level file");
            }
        }
        var topSeen = new HashSet<string>(TopLevelFiles.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var top in TopLevelFiles)
        {
            if (top is null)
            {
                errors.Add("loader.topLevelFiles contains a null entry");
                continue;
            }
            if (!topSeen.Add(top))
                errors.Add($"loader top-level file '{top}' is duplicated");
            if (!PathSafety.TryRelative(top, out var normalized)
                || !string.Equals(normalized, top, StringComparison.Ordinal)
                || top.Contains('/', StringComparison.Ordinal))
                errors.Add($"loader top-level file '{top}' is not a basename");
            if (top.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(top, launcher, StringComparison.Ordinal))
                errors.Add($"loader top-level file '{top}' is an executable");
            if (!seen.Contains(top))
                errors.Add($"loader top-level file '{top}' is not in allowedPaths");
        }
        return errors;
    }

    private static readonly string[] ReviewedExtraRoots =
    [
        "corlibs",
        "mono",
        "mono_fix",
        "UnstrippedCorlib",
        "unstripped-libs",
        "unstripped_corlib",
    ];

    public static bool IsExtraRoot(string value)
    {
        if (ReviewedExtraRoots.Contains(value, StringComparer.Ordinal))
            return true;
        var first = value.IndexOf('.');
        if (first != 4)
            return false;
        var second = value.IndexOf('.', first + 1);
        if (second < 0 || second == first + 1 || second == value.Length - 1
            || value.IndexOf('.', second + 1) >= 0)
            return false;
        for (var index = 0; index < value.Length; index++)
        {
            if (index == first || index == second)
                continue;
            if (!char.IsAsciiDigit(value[index]))
                return false;
        }
        return true;
    }

    private static bool IsUnderRoot(string path, IReadOnlyList<string>? roots)
    {
        if (roots is null)
            return false;
        for (var index = 0; index < roots.Count; index++)
        {
            var root = roots[index];
            if (path.Length > root.Length
                && path[root.Length] == '/'
                && path.StartsWith(root, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static bool IsUnderRoot(string path, HashSet<string> roots)
    {
        foreach (var root in roots)
        {
            if (path.Length > root.Length
                && path[root.Length] == '/'
                && path.StartsWith(root, StringComparison.Ordinal))
                return true;
        }
        return false;
    }
}

public sealed record PackLoaderPackage
{
    public string Owner { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string Version { get; init; } = string.Empty;
    public string Sha256 { get; init; } = string.Empty;
}

public sealed record PackProfile
{
    public string Primitive { get; init; } = string.Empty;

    /// <summary>The profile layout variant: recursive (0.7+) or classic.</summary>
    [System.Text.Json.Serialization.JsonIgnore(
        Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public string Variant { get; init; } = string.Empty;
}

public sealed record PackStorage
{
    public string Primitive { get; init; } = string.Empty;
    public string Company { get; init; } = string.Empty;
    public string Product { get; init; } = string.Empty;
}

public sealed record PackLaunch
{
    public string Default { get; init; } = string.Empty;
    public IReadOnlyList<string> Modes { get; init; } = [];
    public string? Script { get; init; }
}

/// <summary>The one signed pack-art primitive: a 32x32 RGBA PNG carried as data inside the signed
/// pack. A surface that can draw renders the cached file; a surface that cannot skips it. There is
/// no remote image URL and no pack-supplied path.</summary>
public sealed record PackArt
{
    public const string KindName = "png32/v1";
    public const int ExpectedSize = 32;
    public const int MaximumEncodedBytes = 64 * 1024;

    public string Kind { get; init; } = string.Empty;
    public int Width { get; init; }
    public int Height { get; init; }
    public string Sha256 { get; init; } = string.Empty;
    public string Data { get; init; } = string.Empty;

    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (Kind != KindName)
            errors.Add($"art.kind '{Kind}' is not '{KindName}'");
        if (Width != ExpectedSize || Height != ExpectedSize)
            errors.Add($"art size {Width}x{Height} is not {ExpectedSize}x{ExpectedSize}");
        if (!GamePack.IsLowerSha256(Sha256))
            errors.Add("art.sha256 is not lowercase SHA-256");
        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(Data);
        }
        catch (FormatException)
        {
            errors.Add("art.data is not base64");
            return errors;
        }
        if (bytes.Length > MaximumEncodedBytes)
            errors.Add($"art.data is larger than {MaximumEncodedBytes} bytes");
        if (!LooksLikePng(bytes, out var width, out var height))
        {
            errors.Add("art.data is not a PNG image");
        }
        else if (width != ExpectedSize || height != ExpectedSize)
        {
            errors.Add($"art.data is {width}x{height}, not {ExpectedSize}x{ExpectedSize}");
        }
        if (!string.Equals(
                Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)),
                Sha256,
                StringComparison.Ordinal))
        {
            errors.Add("art.data does not match art.sha256");
        }
        return errors;
    }

    private static bool LooksLikePng(ReadOnlySpan<byte> bytes, out int width, out int height)
    {
        width = 0;
        height = 0;
        ReadOnlySpan<byte> signature = [137, 80, 78, 71, 13, 10, 26, 10];
        if (bytes.Length < 24 || !bytes[..8].SequenceEqual(signature))
            return false;
        if (System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bytes[8..]) != 13
            || !bytes.Slice(12, 4).SequenceEqual("IHDR"u8))
        {
            return false;
        }
        width = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bytes[16..]);
        height = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bytes[20..]);
        return width > 0 && height > 0;
    }
}

/// <summary>The shared strict reader for pack documents. Unknown members are refused, so a
/// misspelled field cannot silently select a default primitive.</summary>
public static class GamePackJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        ReadCommentHandling = JsonCommentHandling.Disallow,
        AllowTrailingCommas = false,
    };
}
