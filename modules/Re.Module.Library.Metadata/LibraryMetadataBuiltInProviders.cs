namespace Re.Module.Library.Metadata;

/// <summary>The built-in metadata providers and their contribution priorities. The order is the
/// order the previous hardcoded chain used: Steam store data first, then IGDB, then SteamGridDB
/// artwork. A contributed provider with a higher priority runs earlier in <c>auto</c>.</summary>
internal static class LibraryMetadataBuiltIns
{
    /// <summary>Matches <c>SteamAppImport.Source</c> without a reference to the import module.</summary>
    internal const string SteamSource = "steam-apps";

    internal const int SteamPriority = 300;
    internal const int IgdbPriority = 200;
    internal const int SteamGridDbPriority = 100;

    /// <summary>The built-ins in their default chain order, for callers without a live point.</summary>
    internal static IReadOnlyList<ILibraryMetadataProvider> Create() =>
    [
        new SteamMetadataProvider(),
        new IgdbMetadataProvider(),
        new SteamGridDbMetadataProvider(),
    ];

    /// <summary>The built-ins paired with the priority the owner contributes them at.</summary>
    internal static IReadOnlyList<(ILibraryMetadataProvider Provider, int Priority)> Contributions() =>
    [
        (new SteamMetadataProvider(), SteamPriority),
        (new IgdbMetadataProvider(), IgdbPriority),
        (new SteamGridDbMetadataProvider(), SteamGridDbPriority),
    ];

    internal static LibraryMetadataProviderResult ToResult(OnlineMetadataPatch patch) => new(
        new LibraryMetadataPatch(
            Year: patch.Metadata.Year,
            Developer: patch.Metadata.Developer,
            Publisher: patch.Metadata.Publisher,
            Platform: patch.Metadata.Platform,
            Description: patch.Metadata.Description,
            Genres: patch.Metadata.Genres),
        patch.ArtworkUrls,
        patch.Fields);
}

/// <summary>Steam store metadata. It applies only to a game imported from Steam with a numeric app
/// id; this provider never guesses by name.</summary>
internal sealed class SteamMetadataProvider : ILibraryMetadataProvider
{
    internal const string IdValue = "steam";

    public string Id => IdValue;

    public bool IsConfigured(IReadOnlyDictionary<string, string> settings) => true;

    public bool AppliesTo(LocalGame game)
    {
        var metadata = game.MetadataOrEmpty;
        return string.Equals(
                metadata.Source, LibraryMetadataBuiltIns.SteamSource, StringComparison.Ordinal)
            && uint.TryParse(metadata.SourceId, out _);
    }

    public async Task<LibraryMetadataProviderResult> FetchAsync(
        LibraryMetadataRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var patch = await LibraryOnlineMetadata.FetchAsync(
            request.Game,
            IdValue,
            request.HttpClient ?? LibraryOnlineMetadata.Client,
            ct).ConfigureAwait(false);
        return LibraryMetadataBuiltIns.ToResult(patch);
    }
}

/// <summary>IGDB metadata through the Twitch client-credentials API. Missing credentials keep the
/// provider out of <c>auto</c> and make an explicit request a named refusal.</summary>
internal sealed class IgdbMetadataProvider : ILibraryMetadataProvider
{
    internal const string IdValue = "igdb";

    public string Id => IdValue;

    public bool IsConfigured(IReadOnlyDictionary<string, string> settings)
    {
        var values = LibraryMetadataSettings.From(settings);
        return !string.IsNullOrWhiteSpace(values.IgdbClientId)
            && !string.IsNullOrWhiteSpace(values.IgdbClientSecret);
    }

    public bool AppliesTo(LocalGame game) => true;

    public async Task<LibraryMetadataProviderResult> FetchAsync(
        LibraryMetadataRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var patch = await LibraryIgdbMetadata.FetchAsync(
            request.Game,
            LibraryMetadataSettings.From(request.Settings),
            request.HttpClient ?? LibraryOnlineMetadata.Client,
            ct).ConfigureAwait(false);
        return LibraryMetadataBuiltIns.ToResult(patch);
    }
}

/// <summary>SteamGridDB artwork. Missing credentials keep the provider out of <c>auto</c> and make
/// an explicit request a named refusal.</summary>
internal sealed class SteamGridDbMetadataProvider : ILibraryMetadataProvider
{
    internal const string IdValue = "steamgriddb";

    public string Id => IdValue;

    public bool IsConfigured(IReadOnlyDictionary<string, string> settings) =>
        !string.IsNullOrWhiteSpace(
            LibraryMetadataSettings.From(settings).SteamGridDbApiKey);

    public bool AppliesTo(LocalGame game) => true;

    public async Task<LibraryMetadataProviderResult> FetchAsync(
        LibraryMetadataRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var patch = await LibrarySteamGridDb.FetchAsync(
            request.Game,
            LibraryMetadataSettings.From(request.Settings),
            request.HttpClient ?? LibraryOnlineMetadata.Client,
            ct).ConfigureAwait(false);
        return LibraryMetadataBuiltIns.ToResult(patch);
    }
}
