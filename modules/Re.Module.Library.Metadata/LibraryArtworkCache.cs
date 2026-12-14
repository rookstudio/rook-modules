using System.Net;
using System.Text;
using Re.GameKit;
using Re.Module.Sdk;

namespace Re.Module.Library.Metadata;

/// <summary>Copies local artwork into a Rook-owned cache so a library record does not depend on
/// another launcher's files. Downloads are explicit, bounded and always land in the same cache.</summary>
internal sealed class LibraryArtworkCache(ModuleOptions options, HttpClient? client = null)
{
    private const string Setting = "RL_LIBRARY_ARTWORK";
    internal const long MaxArtworkBytes = 8L * 1024 * 1024;
    private const int PrefixBytes = 1024;
    private static readonly HttpClient Client = new()
    {
        Timeout = TimeSpan.FromSeconds(30),
    };
    private readonly HttpClient _client = client ?? Client;

    static LibraryArtworkCache()
    {
        Client.DefaultRequestHeaders.UserAgent.ParseAdd("Rook/1.0 library-artwork");
    }

    private string? _root;

    /// <summary>Resolved lazily so read-only commands that never touch artwork do not require the
    /// optional setting to be declared by a minimal test or embedding host.</summary>
    internal string Root
    {
        get
        {
            var configured = LibraryMetadataSupport.Setting(options, Setting);
            return _root ??= Path.GetFullPath(configured is null
                ? LibraryPaths.RookData("library", "artwork")
                : LibraryText.ExpandPath(configured));
        }
    }

    internal IReadOnlyList<LibraryArtworkEntry> Preview(LocalGame game)
    {
        ArgumentNullException.ThrowIfNull(game);
        var entries = new List<LibraryArtworkEntry>();
        foreach (var (role, source) in Roles(game))
        {
            if (string.IsNullOrWhiteSpace(source))
                continue;
            var full = LibraryMetadataSupport.ExistingFile(source);
            var destination = Destination(game.Id, role, full is null
                ? Path.GetExtension(source)
                : Path.GetExtension(full));
            entries.Add(new LibraryArtworkEntry(
                game.Id,
                role,
                source,
                full is null ? null : destination,
                full is null ? "missing" : "ready",
                full is null ? $"Artwork file not found: {source}" : null));
        }

        return entries;
    }

    internal (LocalGame Game, IReadOnlyList<LibraryArtworkEntry> Entries) Cache(LocalGame game)
    {
        ArgumentNullException.ThrowIfNull(game);
        var entries = new List<LibraryArtworkEntry>();
        var artwork = game.ArtworkOrEmpty;
        foreach (var (role, source) in Roles(game))
        {
            if (string.IsNullOrWhiteSpace(source))
                continue;
            var full = LibraryMetadataSupport.ExistingFile(source);
            if (full is null)
            {
                entries.Add(new LibraryArtworkEntry(
                    game.Id, role, source, null, "missing",
                    $"Artwork file not found: {source}"));
                continue;
            }

            var destination = Destination(game.Id, role, Path.GetExtension(full));
            var reused = Path.GetFullPath(full).Equals(destination, StringComparison.Ordinal);
            if (!reused)
                Copy(full, destination);
            artwork = WithRole(artwork, role, destination);
            entries.Add(new LibraryArtworkEntry(
                game.Id, role, full, destination, reused ? "reused" : "cached", null));
        }

        return (game with { Artwork = artwork }, entries);
    }

    internal async Task<string> DownloadAsync(
        string gameId,
        string role,
        string url,
        CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https"))
        {
            throw new LibraryArtworkException(
                LocalGameErrors.ArtworkInvalid, $"Artwork URL is not HTTP(S): {url}");
        }

        try
        {
            using var response = await _client.GetAsync(
                uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                throw new LibraryArtworkException(
                    LocalGameErrors.ArtworkFailed,
                    $"Artwork download failed with HTTP {(int)response.StatusCode}: {url}");
            }

            var declared = response.Content.Headers.ContentLength;
            if (declared > MaxArtworkBytes)
            {
                throw new LibraryArtworkException(
                    LocalGameErrors.ArtworkInvalid,
                    $"Artwork download from {url} declares {declared} bytes, over the "
                    + $"{MaxArtworkBytes} byte limit.");
            }

            var mediaType = response.Content.Headers.ContentType?.MediaType?.Trim().ToLowerInvariant();
            if (!string.IsNullOrEmpty(mediaType)
                && !mediaType.StartsWith("image/", StringComparison.Ordinal)
                && mediaType is not ("application/octet-stream" or "binary/octet-stream"))
            {
                throw new LibraryArtworkException(
                    LocalGameErrors.ArtworkInvalid,
                    $"Artwork response from {url} has unsupported media type '{mediaType}'.");
            }

            await using var body = await response.Content.ReadAsStreamAsync(ct)
                .ConfigureAwait(false);
            var prefix = await ReadPrefixAsync(body, ct).ConfigureAwait(false);
            var extension = DetectArtworkFormat(prefix, mediaType);
            if (extension is null)
            {
                throw new LibraryArtworkException(
                    LocalGameErrors.ArtworkInvalid,
                    $"Artwork response from {url} is not a supported image format.");
            }

            var destination = Destination(gameId, role, extension);
            EnsureDirectory(Path.GetDirectoryName(destination)!);
            using var set = new ConfinedFileSet(Root);
            await set.WriteAsync(
                Relative(destination),
                new PrefixedBoundedStream(prefix, body),
                ct).ConfigureAwait(false);
            await set.CommitAsync(ct).ConfigureAwait(false);

            return destination;
        }
        catch (LibraryArtworkException)
        {
            throw;
        }
        catch (TaskCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is
            HttpRequestException or IOException or UnauthorizedAccessException
            or TaskCanceledException or PathSafetyException)
        {
            throw new LibraryArtworkException(
                LocalGameErrors.ArtworkFailed,
                $"Could not download artwork from {url}: {exception.Message}");
        }
    }

    private void Copy(string source, string destination)
    {
        try
        {
            EnsureDirectory(Path.GetDirectoryName(destination)!);
            using var input = File.OpenRead(source);
            using var set = new ConfinedFileSet(Root);
            set.Write(Relative(destination), input, UnixModeOf(source));
            set.Commit();
        }
        catch (Exception exception) when (exception is
            IOException or UnauthorizedAccessException or PathSafetyException)
        {
            throw new LibraryArtworkException(
                LocalGameErrors.ArtworkFailed,
                $"Could not cache {source}: {exception.Message}");
        }
    }

    private static UnixFileMode? UnixModeOf(string path)
    {
        if (OperatingSystem.IsWindows())
            return null;
        try
        {
            return File.GetUnixFileMode(path) & (UnixFileMode)0x1FF;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private string Relative(string destination)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Root));
        var relative = Path.GetRelativePath(root, Path.GetFullPath(destination));
        if (relative == "." || Path.IsPathRooted(relative)
            || relative == ".."
            || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new PathSafetyException(
                $"Artwork path escapes the cache root: {destination}");
        }

        return relative.Replace('\\', '/');
    }

    private void EnsureDirectory(string directory)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Root));
        var full = Path.GetFullPath(directory);
        if (!PathSafety.IsWithin(root, full))
            throw new PathSafetyException(
                $"Artwork path escapes the cache root: {directory}");
        if (!Directory.Exists(root))
            Directory.CreateDirectory(root);
        var relative = Path.GetRelativePath(root, full);
        if (relative == ".")
            return;
        var current = root;
        foreach (var segment in relative.Split(
            Path.DirectorySeparatorChar,
            StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            if (Directory.Exists(current))
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0
                    || new DirectoryInfo(current).LinkTarget is not null)
                    throw new PathSafetyException(
                        $"Refusing to cache through symbolic link: {current}");
                continue;
            }

            if (File.Exists(current))
                throw new PathSafetyException($"Artwork path is not a directory: {current}");
            Directory.CreateDirectory(current);
        }
    }

    private string Destination(string gameId, string role, string? extension)
    {
        var safeGame = LibraryMetadataSupport.Slug(gameId).Trim('.');
        if (safeGame.Length == 0)
            safeGame = "game";
        var clean = extension?.ToLowerInvariant();
        if (clean is not (".png" or ".jpg" or ".jpeg" or ".webp" or ".gif"
            or ".ico" or ".icns" or ".svg" or ".bmp"))
        {
            clean = ".img";
        }

        return Path.Combine(Root, safeGame, role + clean);
    }

    private static async Task<byte[]> ReadPrefixAsync(Stream body, CancellationToken ct)
    {
        var prefix = new byte[PrefixBytes];
        var total = 0;
        while (total < prefix.Length)
        {
            var read = await body.ReadAsync(prefix.AsMemory(total), ct).ConfigureAwait(false);
            if (read == 0)
                break;
            total += read;
        }
        return total == prefix.Length ? prefix : prefix[..total];
    }

    private static string? DetectArtworkFormat(ReadOnlySpan<byte> prefix, string? mediaType)
    {
        if (prefix.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]))
            return ".png";
        if (prefix.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]))
            return ".jpg";
        if (prefix.StartsWith("GIF87a"u8) || prefix.StartsWith("GIF89a"u8))
            return ".gif";
        if (prefix.Length >= 12 && prefix[..4].SequenceEqual("RIFF"u8)
            && prefix.Slice(8, 4).SequenceEqual("WEBP"u8))
            return ".webp";
        if (prefix.StartsWith("BM"u8) && prefix.Length >= 14)
            return ".bmp";
        if (prefix.StartsWith((ReadOnlySpan<byte>)[0x00, 0x00, 0x01, 0x00]))
            return ".ico";
        if (prefix.StartsWith("icns"u8))
            return ".icns";
        if (mediaType == "image/svg+xml" && LooksLikeSvg(prefix))
            return ".svg";
        return null;
    }

    private static bool LooksLikeSvg(ReadOnlySpan<byte> prefix)
    {
        var text = Encoding.UTF8.GetString(prefix).TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
        if (text.Length == 0 || text[0] != '<')
            return false;
        if (text.StartsWith("<!doctype html", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("<html", StringComparison.OrdinalIgnoreCase))
            return false;
        return text.Contains("<svg", StringComparison.OrdinalIgnoreCase);
    }

    private sealed class PrefixedBoundedStream(
        ReadOnlyMemory<byte> prefix,
        Stream inner) : Stream
    {
        private int _prefixOffset;
        private long _total;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (_prefixOffset < prefix.Length)
            {
                var take = Math.Min(buffer.Length, prefix.Length - _prefixOffset);
                prefix.Span.Slice(_prefixOffset, take).CopyTo(buffer);
                _prefixOffset += take;
                return Account(take);
            }
            return Account(inner.Read(buffer));
        }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            if (_prefixOffset < prefix.Length)
            {
                var take = Math.Min(buffer.Length, prefix.Length - _prefixOffset);
                prefix.Span.Slice(_prefixOffset, take).CopyTo(buffer.Span);
                _prefixOffset += take;
                return Account(take);
            }
            return Account(await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false));
        }

        public override Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        private int Account(int read)
        {
            if (read > 0)
            {
                _total += read;
                if (_total > MaxArtworkBytes)
                {
                    throw new LibraryArtworkException(
                        LocalGameErrors.ArtworkInvalid,
                        $"Artwork download exceeded the {MaxArtworkBytes} byte limit.");
                }
            }
            return read;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
    }

    internal static LocalGameArtwork WithRole(
        LocalGameArtwork artwork,
        string role,
        string path) => role switch
    {
        "logo" => artwork with { Logo = path },
        "cover" => artwork with { Cover = path },
        "banner" => artwork with { Banner = path },
        "hero" => artwork with { Hero = path },
        "icon" => artwork with { Icon = path },
        _ => artwork,
    };

    private static IEnumerable<(string Role, string? Source)> Roles(LocalGame game)
    {
        var artwork = game.ArtworkOrEmpty;
        yield return ("logo", artwork.Logo);
        yield return ("cover", artwork.Cover);
        yield return ("banner", artwork.Banner);
        yield return ("hero", artwork.Hero);
        yield return ("icon", artwork.Icon);
    }
}
