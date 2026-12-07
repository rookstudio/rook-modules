using Re.GameKit;

namespace Re.Module.Library;

/// <summary>A download or checksum failure with a stable code. Callers map the code into their
/// own surface so runner and component errors stay distinct.</summary>
internal sealed class ArchiveFailure(string code, string message) : Exception(message)
{
    internal string Code { get; } = code;
}

internal static class ArchiveFailureCodes
{
    internal const string Invalid = "archive.invalid";
    internal const string DownloadFailed = "archive.download-failed";
    internal const string ChecksumMismatch = "archive.checksum-mismatch";
}

/// <summary>Compatibility facade over the shared verified-content fetcher. Library callers keep
/// their stable error codes; the transport, cache verification and checksum policy live in
/// <see cref="ContentFetcher"/>.</summary>
internal static class VerifiedArchive
{
    private static readonly HttpClient Http = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromMinutes(30),
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Rook-Library/1.8");
        return client;
    }

    internal static string NormalizeAlgorithm(string value) =>
        value.Trim().ToLowerInvariant() switch
        {
            "sha256" => "sha256",
            "sha512" => "sha512",
            _ => throw new ArchiveFailure(
                ArchiveFailureCodes.Invalid, "Checksum algorithm must be sha256 or sha512."),
        };

    internal static string NormalizeHash(string value, string algorithm)
    {
        var hash = value.Trim().ToLowerInvariant();
        var length = algorithm == "sha512" ? 128 : 64;
        if (hash.Length != length || !hash.All(char.IsAsciiHexDigit))
        {
            throw new ArchiveFailure(
                ArchiveFailureCodes.Invalid,
                $"{algorithm.ToUpperInvariant()} must be {length} hexadecimal characters.");
        }

        return hash;
    }

    internal static async Task<string> DownloadAsync(
        string url,
        string cacheRoot,
        string expected,
        string algorithm,
        CancellationToken ct)
    {
        try
        {
            var content = await new ContentFetcher(Http).FetchAsync(
                new Re.GameKit.ContentRequest(
                    new Uri(url, UriKind.Absolute),
                    cacheRoot,
                    NormalizeHash(expected, NormalizeAlgorithm(algorithm)),
                    NormalizeAlgorithm(algorithm),
                    CacheExtension: ".archive",
                    AllowFileUri: true),
                ct: ct).ConfigureAwait(false);
            return content.Path;
        }
        catch (Re.GameKit.ContentException exception)
        {
            throw new ArchiveFailure(
                exception.Code switch
                {
                    "content.checksum-mismatch" => ArchiveFailureCodes.ChecksumMismatch,
                    _ => ArchiveFailureCodes.DownloadFailed,
                },
                exception.Message);
        }
        catch (Exception exception) when (exception is UriFormatException
            or HttpRequestException or IOException or UnauthorizedAccessException)
        {
            throw new ArchiveFailure(
                ArchiveFailureCodes.DownloadFailed,
                $"Could not download '{url}': {exception.Message}");
        }
    }

    internal static Task<string> HashAsync(
        string path,
        string algorithm,
        CancellationToken ct) =>
        ContentFetcher.HashAsync(path, NormalizeAlgorithm(algorithm), ct);
}
