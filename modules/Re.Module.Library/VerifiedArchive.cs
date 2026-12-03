using System.Security.Cryptography;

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

/// <summary>Downloads an archive once into a content-addressed cache and verifies it before use.
/// Both managed runners and prefix components share this path; neither trusts the transport.</summary>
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
        Uri uri;
        try
        {
            uri = new Uri(url, UriKind.Absolute);
        }
        catch (UriFormatException)
        {
            throw new ArchiveFailure(
                ArchiveFailureCodes.Invalid, $"'{url}' is not an absolute URL.");
        }

        if (uri.Scheme is not ("https" or "http" or "file"))
        {
            throw new ArchiveFailure(
                ArchiveFailureCodes.Invalid, "Archive URLs must use https, http or file.");
        }

        Directory.CreateDirectory(cacheRoot);
        var cached = Path.Combine(cacheRoot, algorithm + "-" + expected + ".archive");
        if (File.Exists(cached))
        {
            var actual = await HashAsync(cached, algorithm, ct).ConfigureAwait(false);
            if (actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
                return cached;
            File.Delete(cached);
        }

        var temporary = cached + ".part-" + Guid.NewGuid().ToString("n");
        try
        {
            if (uri.IsFile)
            {
                await using var source = File.OpenRead(uri.LocalPath);
                await using var target = File.Create(temporary);
                await source.CopyToAsync(target, ct).ConfigureAwait(false);
            }
            else
            {
                using var response = await Http.GetAsync(
                    uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                await using var source = await response.Content.ReadAsStreamAsync(ct)
                    .ConfigureAwait(false);
                await using var target = File.Create(temporary);
                await source.CopyToAsync(target, ct).ConfigureAwait(false);
            }

            var actual = await HashAsync(temporary, algorithm, ct).ConfigureAwait(false);
            if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
            {
                throw new ArchiveFailure(
                    ArchiveFailureCodes.ChecksumMismatch,
                    $"Archive {algorithm.ToUpperInvariant()} is {actual}, expected {expected}.");
            }

            File.Move(temporary, cached, overwrite: true);
            return cached;
        }
        catch (ArchiveFailure)
        {
            TryDelete(temporary);
            throw;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            TryDelete(temporary);
            throw;
        }
        catch (Exception exception) when (exception is
            IOException or UnauthorizedAccessException or HttpRequestException
            or TaskCanceledException)
        {
            TryDelete(temporary);
            throw new ArchiveFailure(
                ArchiveFailureCodes.DownloadFailed,
                $"Could not download '{url}': {exception.Message}");
        }
    }

    internal static async Task<string> HashAsync(
        string path,
        string algorithm,
        CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        var hash = algorithm == "sha512"
            ? await SHA512.HashDataAsync(stream, ct).ConfigureAwait(false)
            : await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
        return Convert.ToHexStringLower(hash);
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception exception) when (exception is
            IOException or UnauthorizedAccessException)
        {
            // Cleanup is best effort; the original failure is the useful diagnostic.
        }
    }
}
