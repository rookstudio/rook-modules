using System.Net;
using Re.GameKit;
using Re.Module.Sdk;

namespace Re.Module.Library.Metadata;

/// <summary>Copies local artwork into a Rook-owned cache so a library record does not depend on
/// another launcher's files. Downloads are explicit and always land in the same cache.</summary>
internal sealed class LibraryArtworkCache(ModuleOptions options)
{
    private const string Setting = "RL_LIBRARY_ARTWORK";
    private static readonly HttpClient Client = new()
    {
        Timeout = TimeSpan.FromSeconds(30),
    };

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
                ? Path.Combine(
                    LibraryMetadataSupport.Xdg("XDG_DATA_HOME", ".local/share"),
                    "rook", "library", "artwork")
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
            using var response = await Client.GetAsync(
                uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                throw new LibraryArtworkException(
                    LocalGameErrors.ArtworkFailed,
                    $"Artwork download failed with HTTP {(int)response.StatusCode}: {url}");
            }

            var extension = ExtensionOf(uri, response.Content.Headers.ContentType?.MediaType);
            var destination = Destination(gameId, role, extension);
            EnsureDirectory(Path.GetDirectoryName(destination)!);
            await using var body = await response.Content.ReadAsStreamAsync(ct)
                .ConfigureAwait(false);
            using var set = new ConfinedFileSet(Root);
            await set.WriteAsync(Relative(destination), body, ct).ConfigureAwait(false);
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
            or ".ico" or ".svg" or ".bmp"))
        {
            clean = ".img";
        }

        return Path.Combine(Root, safeGame, role + clean);
    }

    private static string ExtensionOf(Uri uri, string? mediaType) =>
        mediaType switch
        {
            "image/png" => ".png",
            "image/jpeg" => ".jpg",
            "image/webp" => ".webp",
            "image/gif" => ".gif",
            "image/svg+xml" => ".svg",
            "image/x-icon" or "image/vnd.microsoft.icon" => ".ico",
            _ => Path.GetExtension(uri.AbsolutePath),
        };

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
