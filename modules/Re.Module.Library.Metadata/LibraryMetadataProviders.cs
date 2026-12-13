using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Re.Module.Sdk;

namespace Re.Module.Library.Metadata;

/// <summary>Optional credentials for the non-Steam metadata providers. A missing credential
/// disables that provider for <c>auto</c> and is a named refusal when it is requested explicitly.</summary>
internal sealed record LibraryMetadataSettings(
    string? IgdbClientId,
    string? IgdbClientSecret,
    string? SteamGridDbApiKey,
    IReadOnlyDictionary<string, string>? Values = null)
{
    internal static LibraryMetadataSettings From(ModuleOptions options) => new(
        Optional(options, "RL_IGDB_CLIENT_ID"),
        Optional(options, "RL_IGDB_CLIENT_SECRET"),
        Optional(options, "RL_STEAMGRIDDB_API_KEY"),
        options.Configuration);

    internal static LibraryMetadataSettings From(IReadOnlyDictionary<string, string> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        return new(
            Optional(values, "RL_IGDB_CLIENT_ID"),
            Optional(values, "RL_IGDB_CLIENT_SECRET"),
            Optional(values, "RL_STEAMGRIDDB_API_KEY"),
            values);
    }

    /// <summary>The settings a provider sees. A chain built from a live module passes every
    /// declared setting; a unit-only chain passes the credential keys it was given.</summary>
    internal IReadOnlyDictionary<string, string> AsSettings()
    {
        if (Values is not null)
            return Values;
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        Add(values, "RL_IGDB_CLIENT_ID", IgdbClientId);
        Add(values, "RL_IGDB_CLIENT_SECRET", IgdbClientSecret);
        Add(values, "RL_STEAMGRIDDB_API_KEY", SteamGridDbApiKey);
        return values;
    }

    private static string? Optional(ModuleOptions options, string name) =>
        options.DeclaredSettings.Contains(name) ? options.Setting(name) : null;

    private static string? Optional(IReadOnlyDictionary<string, string> values, string name) =>
        values.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value
            : null;

    private static void Add(IDictionary<string, string> values, string name, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
            values[name] = value;
    }
}

/// <summary>The merged result of one or more providers plus the provider order that produced it.</summary>
internal sealed record LibraryMetadataChainResult(
    OnlineMetadataPatch Patch,
    IReadOnlyList<string> Providers);

/// <summary>Resolves and merges metadata providers per field. Manual fields already stored on the
/// game are the caller's highest precedence: the operation only fills empty fields from this patch,
/// so an explicit <c>rl library set --developer</c> is never overwritten by a refresh.</summary>
internal static class LibraryMetadataChain
{
    internal const string Auto = "auto";

    private static readonly IReadOnlyDictionary<string, string> EmptyArtwork =
        new Dictionary<string, string>(StringComparer.Ordinal);

    internal static IReadOnlyList<string> ResolveProviders(
        LocalGame game,
        string requested,
        LibraryMetadataSettings settings) =>
        ResolveProviders(game, requested, settings, LibraryMetadataBuiltIns.Create());

    internal static IReadOnlyList<string> ResolveProviders(
        LocalGame game,
        string requested,
        LibraryMetadataSettings settings,
        IReadOnlyList<ILibraryMetadataProvider> providers)
    {
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(providers);
        var values = settings.AsSettings();
        var text = requested.Trim();
        if (text.Equals(Auto, StringComparison.OrdinalIgnoreCase))
        {
            var automatic = new List<string>();
            foreach (var provider in providers)
            {
                if (!provider.AppliesTo(game) || !provider.IsConfigured(values))
                    continue;
                if (automatic.Contains(provider.Id, StringComparer.Ordinal))
                    continue;
                automatic.Add(provider.Id);
            }
            if (automatic.Count == 0)
            {
                throw new LibraryMetadataException(
                    LocalGameErrors.MetadataUnavailable,
                    "No metadata provider is configured or applicable. Import a Steam app, or set "
                    + "RL_IGDB_CLIENT_ID/RL_IGDB_CLIENT_SECRET or RL_STEAMGRIDDB_API_KEY.");
            }
            return automatic;
        }

        var selected = new List<string>();
        foreach (var part in text.Split(',', StringSplitOptions.RemoveEmptyEntries
                                           | StringSplitOptions.TrimEntries))
        {
            var provider = providers.FirstOrDefault(candidate =>
                string.Equals(candidate.Id, part, StringComparison.OrdinalIgnoreCase));
            if (provider is null)
            {
                var known = providers.Count == 0
                    ? "none"
                    : string.Join(", ", providers.Select(candidate => candidate.Id));
                throw new LibraryMetadataException(
                    LocalGameErrors.MetadataProviderInvalid,
                    $"Unknown metadata provider '{part}'. Use auto or one of: {known}.");
            }
            if (selected.Contains(provider.Id, StringComparer.Ordinal))
                continue;
            if (!provider.IsConfigured(values))
            {
                throw new LibraryMetadataException(
                    LocalGameErrors.MetadataUnavailable, MissingConfiguration(provider));
            }
            selected.Add(provider.Id);
        }

        if (selected.Count == 0)
        {
            throw new LibraryMetadataException(
                LocalGameErrors.MetadataProviderInvalid, "At least one metadata provider is required.");
        }
        return selected;
    }

    internal static Task<LibraryMetadataChainResult> FetchAsync(
        LocalGame game,
        string requested,
        LibraryMetadataSettings settings,
        HttpClient? client,
        CancellationToken ct) =>
        FetchAsync(game, requested, settings, LibraryMetadataBuiltIns.Create(), client, ct);

    internal static async Task<LibraryMetadataChainResult> FetchAsync(
        LocalGame game,
        string requested,
        LibraryMetadataSettings settings,
        IReadOnlyList<ILibraryMetadataProvider> providers,
        HttpClient? client,
        CancellationToken ct)
    {
        var providerIds = ResolveProviders(game, requested, settings, providers);
        var values = settings.AsSettings();
        var patches = new List<OnlineMetadataPatch>(providerIds.Count);
        foreach (var providerId in providerIds)
        {
            ct.ThrowIfCancellationRequested();
            var provider = providers.First(candidate =>
                string.Equals(candidate.Id, providerId, StringComparison.Ordinal));
            var result = await provider.FetchAsync(
                new LibraryMetadataRequest(game, values, client), ct).ConfigureAwait(false);
            patches.Add(ToPatch(game, result));
        }

        return new LibraryMetadataChainResult(Merge(game, patches), providerIds);
    }

    private static string MissingConfiguration(ILibraryMetadataProvider provider) => provider switch
    {
        IgdbMetadataProvider => "IGDB metadata needs RL_IGDB_CLIENT_ID and RL_IGDB_CLIENT_SECRET.",
        SteamGridDbMetadataProvider => "SteamGridDB artwork needs RL_STEAMGRIDDB_API_KEY.",
        _ => $"Metadata provider '{provider.Id}' is not configured.",
    };

    private static OnlineMetadataPatch ToPatch(
        LocalGame game, LibraryMetadataProviderResult result)
    {
        var source = game.MetadataOrEmpty;
        return new OnlineMetadataPatch(
            new LocalGameMetadata(
                result.Metadata.Year,
                result.Metadata.Developer,
                result.Metadata.Publisher,
                result.Metadata.Platform,
                result.Metadata.Description,
                result.Metadata.Genres,
                source.Source,
                source.SourceId),
            result.ArtworkUrls ?? EmptyArtwork,
            result.Fields ?? []);
    }

    private static OnlineMetadataPatch Merge(
        LocalGame game, IReadOnlyList<OnlineMetadataPatch> patches)
    {
        var fields = new List<string>();
        int? year = null;
        string? developer = null;
        string? publisher = null;
        string? platform = null;
        string? description = null;
        IReadOnlyList<string>? genres = null;
        var artwork = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var patch in patches)
        {
            if (year is null && patch.Metadata.Year is { } patchYear)
            {
                year = patchYear;
                fields.Add("year");
            }
            if (developer is null && patch.Metadata.Developer is { } patchDeveloper)
            {
                developer = patchDeveloper;
                fields.Add("developer");
            }
            if (publisher is null && patch.Metadata.Publisher is { } patchPublisher)
            {
                publisher = patchPublisher;
                fields.Add("publisher");
            }
            if (platform is null && patch.Metadata.Platform is { } patchPlatform)
            {
                platform = patchPlatform;
                fields.Add("platform");
            }
            if (description is null && patch.Metadata.Description is { } patchDescription)
            {
                description = patchDescription;
                fields.Add("description");
            }
            if (genres is null && patch.Metadata.Genres is { Count: > 0 } patchGenres)
            {
                genres = patchGenres;
                fields.Add("genres");
            }
            foreach (var (role, url) in patch.ArtworkUrls)
            {
                if (!artwork.ContainsKey(role))
                    artwork[role] = url;
            }
        }

        var source = game.MetadataOrEmpty;
        return new OnlineMetadataPatch(
            new LocalGameMetadata(
                year, developer, publisher, platform, description, genres,
                source.Source, source.SourceId),
            artwork,
            fields);
    }
}

/// <summary>IGDB metadata through the Twitch client-credentials API. Only an exact name match is
/// preferred; a fuzzy first result is used when no exact name is present. No name is invented and
/// no field overwrites a manual value because the chain merges only empty fields.</summary>
internal static class LibraryIgdbMetadata
{
    private const string TokenUrl = "https://id.twitch.tv/oauth2/token";
    private const string GamesUrl = "https://api.igdb.com/v4/games";

    internal static async Task<OnlineMetadataPatch> FetchAsync(
        LocalGame game,
        LibraryMetadataSettings settings,
        HttpClient client,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(settings.IgdbClientId)
            || string.IsNullOrWhiteSpace(settings.IgdbClientSecret))
        {
            throw new LibraryMetadataException(
                LocalGameErrors.MetadataUnavailable,
                "IGDB metadata needs RL_IGDB_CLIENT_ID and RL_IGDB_CLIENT_SECRET.");
        }

        var token = await TokenAsync(settings, client, ct).ConfigureAwait(false);
        var query = $"search \"{Escape(game.Name)}\"; "
            + "fields name,first_release_date,genres.name,platforms.name,"
            + "involved_companies.company.name,involved_companies.publisher,summary,cover.url; "
            + "limit 5;";
        using var request = new HttpRequestMessage(HttpMethod.Post, GamesUrl)
        {
            Content = new StringContent(query, Encoding.UTF8, "text/plain"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Add("Client-ID", settings.IgdbClientId);
        using var response = await client.SendAsync(request, ct).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.OK)
        {
            throw new LibraryMetadataException(
                LocalGameErrors.MetadataFailed,
                $"IGDB metadata request failed with HTTP {(int)response.StatusCode}.");
        }

        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Array
                || document.RootElement.GetArrayLength() == 0)
            {
                throw new LibraryMetadataException(
                    LocalGameErrors.MetadataUnavailable,
                    $"IGDB returned no game record for '{game.Name}'.");
            }

            var records = document.RootElement.EnumerateArray().ToArray();
            var record = records.FirstOrDefault(item =>
                    string.Equals(Text(item, "name"), game.Name, StringComparison.OrdinalIgnoreCase))
                is { ValueKind: JsonValueKind.Object } exact
                ? exact
                : records[0];
            var fields = new List<string>();
            int? year = UnixYear(record);
            var developer = Companies(record, publisher: false);
            var publisher = Companies(record, publisher: true);
            var platform = JoinedNames(record, "platforms");
            var description = Text(record, "summary");
            var genres = Names(record, "genres");
            if (year is not null) fields.Add("year");
            if (developer is not null) fields.Add("developer");
            if (publisher is not null) fields.Add("publisher");
            if (platform is not null) fields.Add("platform");
            if (description is not null) fields.Add("description");
            if (genres is not null) fields.Add("genres");

            var artwork = new Dictionary<string, string>(StringComparer.Ordinal);
            var cover = NestedText(record, "cover", "url");
            if (!string.IsNullOrWhiteSpace(cover))
            {
                artwork["cover"] = cover.StartsWith("//", StringComparison.Ordinal)
                    ? "https:" + cover
                    : cover;
            }

            return new OnlineMetadataPatch(
                new LocalGameMetadata(
                    year,
                    developer,
                    publisher,
                    platform,
                    description,
                    genres,
                    game.MetadataOrEmpty.Source,
                    game.MetadataOrEmpty.SourceId),
                artwork,
                fields);
        }
        catch (LibraryMetadataException)
        {
            throw;
        }
        catch (JsonException exception)
        {
            throw new LibraryMetadataException(
                LocalGameErrors.MetadataFailed,
                $"IGDB metadata was not valid JSON: {exception.Message}");
        }
    }

    private static async Task<string> TokenAsync(
        LibraryMetadataSettings settings,
        HttpClient client,
        CancellationToken ct)
    {
        var url = TokenUrl
            + "?client_id=" + Uri.EscapeDataString(settings.IgdbClientId!)
            + "&client_secret=" + Uri.EscapeDataString(settings.IgdbClientSecret!)
            + "&grant_type=client_credentials";
        using var response = await client.PostAsync(url, content: null, ct).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.OK)
        {
            throw new LibraryMetadataException(
                LocalGameErrors.MetadataFailed,
                $"IGDB token request failed with HTTP {(int)response.StatusCode}.");
        }
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.GetProperty("access_token").GetString()
                ?? throw new LibraryMetadataException(
                    LocalGameErrors.MetadataFailed, "IGDB returned no access token.");
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException)
        {
            throw new LibraryMetadataException(
                LocalGameErrors.MetadataFailed,
                $"IGDB token response was not valid JSON: {exception.Message}");
        }
    }

    private static int? UnixYear(JsonElement record)
    {
        if (!record.TryGetProperty("first_release_date", out var value)
            || value.ValueKind != JsonValueKind.Number
            || !value.TryGetInt64(out var seconds))
        {
            return null;
        }
        return DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime.Year;
    }

    private static string? Companies(JsonElement record, bool publisher)
    {
        if (!record.TryGetProperty("involved_companies", out var companies)
            || companies.ValueKind != JsonValueKind.Array)
        {
            return null;
        }
        var names = companies.EnumerateArray()
            .Where(item => item.TryGetProperty("publisher", out var flag)
                && (flag.ValueKind == JsonValueKind.True) == publisher)
            .Select(item => NestedText(item, "company", "name"))
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Cast<string>()
            .ToArray();
        return names.Length == 0 ? null : string.Join(", ", names);
    }

    private static IReadOnlyList<string>? Names(JsonElement record, string name)
    {
        if (!record.TryGetProperty(name, out var values) || values.ValueKind != JsonValueKind.Array)
            return null;
        var names = values.EnumerateArray()
            .Select(item => Text(item, "name"))
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Cast<string>()
            .ToArray();
        return names.Length == 0 ? null : names;
    }

    private static string? JoinedNames(JsonElement record, string name)
    {
        var names = Names(record, name);
        return names is null ? null : string.Join(", ", names);
    }

    private static string Escape(string value) => value.Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("\"", "\\\"", StringComparison.Ordinal);

    private static string? Text(JsonElement parent, params string[] names)
    {
        foreach (var name in names)
        {
            if (parent.TryGetProperty(name, out var value)
                && value.ValueKind == JsonValueKind.String)
            {
                return value.GetString();
            }
        }
        return null;
    }

    private static string? NestedText(JsonElement parent, string container, string name) =>
        parent.TryGetProperty(container, out var nested)
        && nested.ValueKind == JsonValueKind.Object
            ? Text(nested, name)
            : null;
}

/// <summary>SteamGridDB artwork through the public API. Search is by name; only the first exact-ish
/// autocomplete result is used, and a missing role simply leaves that role to a later provider.</summary>
internal static class LibrarySteamGridDb
{
    private const string Api = "https://www.steamgriddb.com/api/v2";

    internal static async Task<OnlineMetadataPatch> FetchAsync(
        LocalGame game,
        LibraryMetadataSettings settings,
        HttpClient client,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(settings.SteamGridDbApiKey))
        {
            throw new LibraryMetadataException(
                LocalGameErrors.MetadataUnavailable,
                "SteamGridDB artwork needs RL_STEAMGRIDDB_API_KEY.");
        }

        using var search = await GetAsync(
            client,
            $"{Api}/search/autocomplete/{Uri.EscapeDataString(game.Name)}",
            settings.SteamGridDbApiKey,
            ct).ConfigureAwait(false)
            ?? throw new LibraryMetadataException(
                LocalGameErrors.MetadataUnavailable,
                $"SteamGridDB returned no game record for '{game.Name}'.");
        if (search.RootElement.ValueKind != JsonValueKind.Object
            || !search.RootElement.TryGetProperty("data", out var data)
            || data.ValueKind != JsonValueKind.Array
            || data.GetArrayLength() == 0)
        {
            throw new LibraryMetadataException(
                LocalGameErrors.MetadataUnavailable,
                $"SteamGridDB returned no game record for '{game.Name}'.");
        }

        var id = data[0].GetProperty("id").GetInt64().ToString(CultureInfo.InvariantCulture);
        var artwork = new Dictionary<string, string>(StringComparer.Ordinal);
        await AddRoleAsync(artwork, "cover",
            $"{Api}/grids/game/{id}?dimensions=600x900,900x600", settings.SteamGridDbApiKey,
            client, ct).ConfigureAwait(false);
        await AddRoleAsync(artwork, "hero", $"{Api}/heroes/game/{id}",
            settings.SteamGridDbApiKey, client, ct).ConfigureAwait(false);
        await AddRoleAsync(artwork, "logo", $"{Api}/logos/game/{id}",
            settings.SteamGridDbApiKey, client, ct).ConfigureAwait(false);
        await AddRoleAsync(artwork, "icon", $"{Api}/icons/game/{id}",
            settings.SteamGridDbApiKey, client, ct).ConfigureAwait(false);

        return new OnlineMetadataPatch(
            new LocalGameMetadata(
                Source: game.MetadataOrEmpty.Source,
                SourceId: game.MetadataOrEmpty.SourceId),
            artwork,
            []);
    }

    private static async Task AddRoleAsync(
        IDictionary<string, string> artwork,
        string role,
        string url,
        string key,
        HttpClient client,
        CancellationToken ct)
    {
        using var document = await GetAsync(client, url, key, ct, allowNotFound: true)
            .ConfigureAwait(false);
        if (document is null
            || !document.RootElement.TryGetProperty("data", out var data)
            || data.ValueKind != JsonValueKind.Array
            || data.GetArrayLength() == 0)
        {
            return;
        }
        var value = data[0].TryGetProperty("url", out var property)
            && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;
        if (!string.IsNullOrWhiteSpace(value))
            artwork[role] = value;
    }

    private static async Task<JsonDocument?> GetAsync(
        HttpClient client,
        string url,
        string key,
        CancellationToken ct,
        bool allowNotFound = false)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        using var response = await client.SendAsync(request, ct).ConfigureAwait(false);
        if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
            return null;
        if (response.StatusCode != HttpStatusCode.OK)
        {
            throw new LibraryMetadataException(
                LocalGameErrors.MetadataFailed,
                $"SteamGridDB request failed with HTTP {(int)response.StatusCode}.");
        }
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        try
        {
            return JsonDocument.Parse(body);
        }
        catch (JsonException exception)
        {
            throw new LibraryMetadataException(
                LocalGameErrors.MetadataFailed,
                $"SteamGridDB response was not valid JSON: {exception.Message}");
        }
    }
}
