using System.Globalization;
using System.Net;
using System.Text.Json;

namespace Re.Module.Library.Metadata;

/// <summary>The metadata an optional provider can supply without touching the local launch
/// recipe. Artwork URLs are downloaded separately into the managed artwork cache.</summary>
internal sealed record OnlineMetadataPatch(
    LocalGameMetadata Metadata,
    IReadOnlyDictionary<string, string> ArtworkUrls,
    IReadOnlyList<string> Fields);

/// <summary>A provider or network failure with a stable command code. It shares the extension
/// contract's exception type so the operation maps built-in and contributed provider refusals the
/// same way.</summary>
internal sealed class LibraryMetadataException(string code, string message)
    : LibraryExtensionException(code, message);

/// <summary>Opt-in Steam store metadata. It is used only for games with a verified Steam app id;
/// this provider never guesses by name. The wider provider chain lives in
/// <see cref="LibraryMetadataChain"/>.</summary>
internal static class LibraryOnlineMetadata
{
    internal static readonly HttpClient Client = new()
    {
        Timeout = TimeSpan.FromSeconds(30),
    };

    static LibraryOnlineMetadata()
    {
        Client.DefaultRequestHeaders.UserAgent.ParseAdd("Rook/1.0 library-metadata");
    }

    internal static Task<OnlineMetadataPatch> FetchAsync(
        LocalGame game,
        string provider,
        CancellationToken ct) => FetchAsync(game, provider, Client, ct);

    internal static async Task<OnlineMetadataPatch> FetchAsync(
        LocalGame game,
        string provider,
        HttpClient client,
        CancellationToken ct)
    {
        if (!provider.Equals("steam", StringComparison.OrdinalIgnoreCase))
        {
            throw new LibraryMetadataException(
                LocalGameErrors.MetadataProviderInvalid,
                $"Unknown online metadata provider '{provider}'.");
        }

        var metadata = game.MetadataOrEmpty;
        if (metadata.Source != "steam-apps"
            || !uint.TryParse(metadata.SourceId, out var appId))
        {
            throw new LibraryMetadataException(
                LocalGameErrors.MetadataUnavailable,
                "Online metadata needs a game imported from --from steam-apps.");
        }

        var url = "https://store.steampowered.com/api/appdetails?appids="
            + appId.ToString(CultureInfo.InvariantCulture) + "&l=english&cc=US";
        string body;
        try
        {
            using var response = await client.GetAsync(url, ct).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                throw new LibraryMetadataException(
                    LocalGameErrors.MetadataFailed,
                    $"Steam metadata request failed with HTTP {(int)response.StatusCode}.");
            }

            body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
        catch (LibraryMetadataException)
        {
            throw;
        }
        catch (TaskCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is
            HttpRequestException or IOException or TaskCanceledException)
        {
            throw new LibraryMetadataException(
                LocalGameErrors.MetadataFailed,
                $"Could not read Steam metadata: {exception.Message}");
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            var key = appId.ToString(CultureInfo.InvariantCulture);
            if (!root.TryGetProperty(key, out var record)
                || !record.TryGetProperty("success", out var success)
                || success.ValueKind != JsonValueKind.True
                || !record.TryGetProperty("data", out var data)
                || data.ValueKind != JsonValueKind.Object)
            {
                throw new LibraryMetadataException(
                    LocalGameErrors.MetadataUnavailable,
                    $"Steam returned no store record for app {key}.");
            }

            var fields = new List<string>();
            var year = YearOf(data);
            var developer = JoinArray(data, "developers");
            var publisher = JoinArray(data, "publishers");
            var description = Text(data, "short_description");
            var genres = GenresOf(data);
            var platform = PlatformsOf(data);
            if (year is not null) fields.Add("year");
            if (developer is not null) fields.Add("developer");
            if (publisher is not null) fields.Add("publisher");
            if (description is not null) fields.Add("description");
            if (genres is not null) fields.Add("genres");
            if (platform is not null) fields.Add("platform");

            var artwork = new Dictionary<string, string>(StringComparer.Ordinal);
            AddArtwork(artwork, "banner", Text(data, "header_image"));
            AddArtwork(artwork, "cover", Text(data, "capsule_imagev5", "capsule_image"));
            AddArtwork(artwork, "hero", Text(data, "background_raw", "background"));
            return new OnlineMetadataPatch(
                new LocalGameMetadata(
                    year,
                    developer,
                    publisher,
                    platform,
                    description,
                    genres,
                    metadata.Source,
                    metadata.SourceId),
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
                $"Steam metadata was not valid JSON: {exception.Message}");
        }
    }

    private static int? YearOf(JsonElement data)
    {
        var date = Object(data, "release_date");
        var text = Text(date, "date");
        if (string.IsNullOrWhiteSpace(text))
            return null;
        var tokens = text.Split(
            [' ', ',', '.'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return tokens.Length > 0
            && int.TryParse(tokens[^1], NumberStyles.Integer, CultureInfo.InvariantCulture,
                out var year)
            ? year
            : null;
    }

    private static IReadOnlyList<string>? GenresOf(JsonElement data)
    {
        if (!data.TryGetProperty("genres", out var genres)
            || genres.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var values = genres.EnumerateArray()
            .Select(genre => Text(genre, "description"))
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Cast<string>()
            .ToArray();
        return values.Length == 0 ? null : values;
    }

    private static string? PlatformsOf(JsonElement data)
    {
        var platforms = Object(data, "platforms");
        if (platforms is null)
            return null;
        var values = new List<string>();
        if (Bool(platforms.Value, "windows")) values.Add("Windows");
        if (Bool(platforms.Value, "linux")) values.Add("Linux");
        if (Bool(platforms.Value, "mac")) values.Add("macOS");
        return values.Count == 0 ? null : string.Join(", ", values);
    }

    private static string? JoinArray(JsonElement data, string name)
    {
        if (!data.TryGetProperty(name, out var values)
            || values.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var text = values.EnumerateArray()
            .Where(value => value.ValueKind == JsonValueKind.String)
            .Select(value => value.GetString())
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Cast<string>()
            .ToArray();
        return text.Length == 0 ? null : string.Join(", ", text);
    }

    private static void AddArtwork(
        IDictionary<string, string> artwork,
        string role,
        string? url)
    {
        if (!string.IsNullOrWhiteSpace(url))
            artwork[role] = url;
    }

    private static JsonElement? Object(JsonElement parent, string name) =>
        parent.ValueKind == JsonValueKind.Object
        && parent.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.Object
            ? value
            : null;

    private static string? Text(JsonElement? parent, params string[] names)
    {
        if (parent is not { ValueKind: JsonValueKind.Object } value)
            return null;
        foreach (var name in names)
        {
            if (value.TryGetProperty(name, out var child)
                && child.ValueKind == JsonValueKind.String)
            {
                return child.GetString();
            }
        }

        return null;
    }

    private static bool Bool(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.True;
}
