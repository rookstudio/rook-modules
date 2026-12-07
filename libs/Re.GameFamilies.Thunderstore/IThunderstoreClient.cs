namespace Re.GameFamilies.Thunderstore;

/// <summary>The Thunderstore surface a game install needs: search, latest and exact package
/// metadata, and verified package bytes. Isolated behind an interface so dependency resolution and
/// the HTTP policy are tested independently.</summary>
public interface IThunderstoreClient
{
    /// <summary>Searches the community, newest first; <paramref name="limit"/> is clamped to 1-100.</summary>
    Task<ThunderstoreSearchPage> SearchAsync(
        string query,
        int limit,
        CancellationToken ct);

    /// <summary>Reads the latest version of one package.</summary>
    Task<ThunderstorePackageVersion> GetLatestAsync(
        string @namespace,
        string name,
        CancellationToken ct);

    /// <summary>Reads one exact package version.</summary>
    Task<ThunderstorePackageVersion> GetVersionAsync(
        string @namespace,
        string name,
        string version,
        CancellationToken ct);

    /// <summary>Downloads and verifies one exact package version's archive.</summary>
    Task<ThunderstoreDownload> DownloadAsync(
        ThunderstorePackageVersion version,
        CancellationToken ct);
}
