namespace Re.GameFamilies.Thunderstore;

/// <summary>A Thunderstore package identity as returned by search and package endpoints. The
/// human-facing names are derived, never stored twice.</summary>
public sealed record ThunderstorePackageSummary(
    string Namespace,
    string Name,
    string? Description,
    long DownloadCount,
    DateTimeOffset? LastUpdated,
    bool Deprecated,
    string? IconUrl)
{
    /// <summary>The canonical <c>Namespace-Name</c> full name.</summary>
    public string FullName => $"{Namespace}-{Name}";

    /// <summary>The canonical <c>Namespace/Name</c> lookup key.</summary>
    public string Key => $"{Namespace}/{Name}";
}

/// <summary>One page of Thunderstore search results.</summary>
public sealed record ThunderstoreSearchPage(
    IReadOnlyList<ThunderstorePackageSummary> Packages,
    int TotalCount);

/// <summary>One exact Thunderstore package version, including the archive URL and dependencies.</summary>
public sealed record ThunderstorePackageVersion(
    string Namespace,
    string Name,
    string Version,
    string? Description,
    string DownloadUrl,
    IReadOnlyList<string> Dependencies,
    string? IconUrl)
{
    /// <summary>The canonical <c>Namespace-Name</c> full name.</summary>
    public string FullName => $"{Namespace}-{Name}";

    /// <summary>The canonical <c>Namespace-Name-Version</c> identity.</summary>
    public string FullVersion => $"{FullName}-{Version}";

    /// <summary>The canonical <c>Namespace/Name</c> lookup key.</summary>
    public string Key => $"{Namespace}/{Name}";
}

/// <summary>A resolved package reference: identity plus the exact version chosen.</summary>
public sealed record ThunderstorePackageRef(
    string Namespace,
    string Name,
    string Version)
{
    /// <summary>The canonical <c>Namespace-Name</c> full name.</summary>
    public string FullName => $"{Namespace}-{Name}";

    /// <summary>The canonical <c>Namespace-Name-Version</c> identity.</summary>
    public string FullVersion => $"{FullName}-{Version}";

    /// <summary>The canonical <c>Namespace/Name</c> lookup key.</summary>
    public string Key => $"{Namespace}/{Name}";
}

/// <summary>Verified package bytes, the lower-case SHA-256 of those bytes, their size, and the URL
/// they ultimately came from after redirects.</summary>
public sealed record ThunderstoreDownload(
    byte[] Bytes,
    string Sha256,
    long Size,
    string SourceUrl);
