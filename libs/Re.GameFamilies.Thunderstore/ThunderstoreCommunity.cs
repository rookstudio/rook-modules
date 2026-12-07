namespace Re.GameFamilies.Thunderstore;

/// <summary>A Thunderstore community endpoint and the fixed origins, identity and size caps its
/// client obeys. Community data is constructor input; no game identity is compiled in.</summary>
public sealed class ThunderstoreCommunity
{
    /// <summary>The default maximum size of one downloaded package archive (256 MiB).</summary>
    public const long DefaultMaxDownloadBytes = 268_435_456;

    /// <summary>The default maximum size of one metadata document (2 MiB).</summary>
    public const long DefaultMaxMetadataBytes = 2_097_152;

    /// <summary>The user agent used by <see cref="Default"/> when none is supplied.</summary>
    public const string DefaultUserAgent = "Rook-GameFamilies/1.0";

    private static readonly string[] DefaultAllowedHosts =
    [
        "thunderstore.io",
        "ccdn.thunderstore.io",
        "gcdn.thunderstore.io",
    ];

    /// <summary>Creates a validated community description.</summary>
    /// <param name="slug">Thunderstore community slug, a short token such as a game key.</param>
    /// <param name="baseAddress">Absolute HTTPS API root with no credentials.</param>
    /// <param name="userAgent">User-Agent every request identifies itself with.</param>
    /// <param name="allowedHosts">Origins the client may contact, including the base host.</param>
    /// <param name="maxDownloadBytes">Maximum accepted package archive size.</param>
    /// <param name="maxMetadataBytes">Maximum accepted metadata document size.</param>
    public ThunderstoreCommunity(
        string slug,
        Uri baseAddress,
        string userAgent,
        IReadOnlySet<string> allowedHosts,
        long maxDownloadBytes = DefaultMaxDownloadBytes,
        long maxMetadataBytes = DefaultMaxMetadataBytes)
    {
        Slug = ValidateSlug(slug);
        BaseAddress = ValidateBaseAddress(baseAddress);
        if (string.IsNullOrWhiteSpace(userAgent))
        {
            throw new ArgumentException(
                "A Thunderstore client needs a non-empty user agent.", nameof(userAgent));
        }
        UserAgent = userAgent.Trim();
        ArgumentNullException.ThrowIfNull(allowedHosts);
        if (allowedHosts.Count == 0)
        {
            throw new ArgumentException(
                "A Thunderstore community needs at least one allowed host.", nameof(allowedHosts));
        }
        var hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var host in allowedHosts)
        {
            if (!IsValidHost(host))
            {
                throw new ArgumentException(
                    $"'{host}' is not a Thunderstore host name.", nameof(allowedHosts));
            }
            hosts.Add(host.Trim());
        }
        if (!hosts.Contains(BaseAddress.Host))
        {
            throw new ArgumentException(
                $"The allowed hosts do not include the base host '{BaseAddress.Host}'.",
                nameof(allowedHosts));
        }
        if (maxDownloadBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxDownloadBytes), "The download cap must be positive.");
        }
        if (maxMetadataBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxMetadataBytes), "The metadata cap must be positive.");
        }
        AllowedHosts = hosts;
        MaxDownloadBytes = maxDownloadBytes;
        MaxMetadataBytes = maxMetadataBytes;
    }

    /// <summary>The Thunderstore community slug.</summary>
    public string Slug { get; }

    /// <summary>The absolute HTTPS API root.</summary>
    public Uri BaseAddress { get; }

    /// <summary>The User-Agent sent with every request.</summary>
    public string UserAgent { get; }

    /// <summary>The exact host names the client may contact.</summary>
    public IReadOnlySet<string> AllowedHosts { get; }

    /// <summary>Maximum accepted package archive size.</summary>
    public long MaxDownloadBytes { get; }

    /// <summary>Maximum accepted metadata document size.</summary>
    public long MaxMetadataBytes { get; }

    /// <summary>Builds the public Thunderstore community with the standard origins.</summary>
    public static ThunderstoreCommunity Default(string slug, string? userAgent = null) =>
        new(
            slug,
            new Uri("https://thunderstore.io/", UriKind.Absolute),
            userAgent ?? DefaultUserAgent,
            new HashSet<string>(DefaultAllowedHosts, StringComparer.OrdinalIgnoreCase));

    private static string ValidateSlug(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException("A Thunderstore community needs a slug.", nameof(value));
        var slug = value.Trim();
        if (slug.Length > 64)
            throw new ArgumentException("A Thunderstore community slug is at most 64 characters.", nameof(value));
        foreach (var character in slug)
        {
            if (!char.IsAsciiLetterOrDigit(character) && character is not ('-' or '_'))
            {
                throw new ArgumentException(
                    $"'{value}' is not a Thunderstore community slug.", nameof(value));
            }
        }
        return slug;
    }

    private static Uri ValidateBaseAddress(Uri? baseAddress)
    {
        ArgumentNullException.ThrowIfNull(baseAddress);
        if (!baseAddress.IsAbsoluteUri || baseAddress.Scheme != Uri.UriSchemeHttps)
        {
            throw new ArgumentException(
                "The Thunderstore base address must be an absolute HTTPS URI.",
                nameof(baseAddress));
        }
        if (!string.IsNullOrEmpty(baseAddress.UserInfo))
        {
            throw new ArgumentException(
                "The Thunderstore base address must not carry credentials.",
                nameof(baseAddress));
        }
        if (string.IsNullOrWhiteSpace(baseAddress.Host))
        {
            throw new ArgumentException(
                "The Thunderstore base address has no host.", nameof(baseAddress));
        }
        if (baseAddress.AbsolutePath.EndsWith('/'))
            return baseAddress;
        return new UriBuilder(baseAddress) { Path = baseAddress.AbsolutePath + "/" }.Uri;
    }

    private static bool IsValidHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host))
            return false;
        var trimmed = host.Trim();
        if (trimmed.Length != host.Length)
            return false;
        return Uri.CheckHostName(trimmed) is not UriHostNameType.Unknown;
    }
}
