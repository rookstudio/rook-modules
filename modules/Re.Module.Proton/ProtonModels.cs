using System.Runtime.InteropServices;

namespace Re.Module.Proton;

/// <summary>Canonical compatibility-tool architectures. The archive architecture is explicit so
/// a catalog can carry x86-64, x86-64-v3 and aarch64 offers without guessing from a file name.</summary>
public static class ProtonArchitectures
{
    public const string X86_64 = "x86_64";
    public const string X86_64V3 = "x86_64_v3";
    public const string Aarch64 = "aarch64";

    /// <summary>The architecture this process can execute.</summary>
    public static string Host => RuntimeInformation.OSArchitecture == Architecture.Arm64
        ? Aarch64
        : X86_64;

    internal static bool IsKnown(string value) => value is X86_64 or X86_64V3 or Aarch64;

    internal static string Normalize(string? value) =>
        value?.Trim().ToLowerInvariant() switch
        {
            "amd64" or "x64" or "x86-64" or "x86_64" => X86_64,
            "x86-64-v3" or "x86_64-v3" or "x86_64_v3" => X86_64V3,
            "arm64" or "aarch64" => Aarch64,
            _ => "",
        };

    /// <summary>An x86-64-v3 offer requires an x86-64-v3 host; a plain x86-64 offer runs on
    /// both. Arm and x86 never cross.</summary>
    internal static bool IsCompatible(string host, string entry) =>
        entry == host
        || (entry == X86_64 && host == X86_64V3);
}

/// <summary>One pinned Proton build offered by this module. The archive is never installed without
/// an explicit --yes and its pinned SHA-512.</summary>
public sealed record ProtonCatalogEntry(
    string Id,
    string DisplayName,
    string Folder,
    string Channel,
    string Version,
    string Url,
    string Sha512,
    long Bytes,
    string Provider = "proton-ge",
    string Architecture = ProtonArchitectures.X86_64,
    string? ReleaseTag = null);

/// <summary>The pinned catalog plus optional online metadata the caller supplied.</summary>
public sealed record ProtonCatalogView(
    IReadOnlyList<ProtonCatalogEntry> Entries,
    string Source);

/// <summary>One Proton/Compatibility tool visible to Steam or this module.</summary>
public sealed record ProtonToolView(
    string Name,
    string Folder,
    string MappingName,
    string Source,
    string? Version,
    string? Path,
    bool Managed,
    string? CatalogId,
    bool UpdateAvailable,
    string Architecture = ProtonArchitectures.X86_64,
    string? DisplayName = null,
    string Provider = "custom",
    string Channel = "custom",
    string? ManagedId = null);

/// <summary>The local tool inventory.</summary>
public sealed record ProtonToolsView(
    IReadOnlyList<ProtonToolView> Tools,
    bool SteamFound,
    string? SteamRoot,
    string ToolsRoot);

/// <summary>A managed install this module may update or remove.</summary>
public sealed record ProtonManagedTool(
    string Id,
    string Folder,
    string Version,
    string Url,
    string Sha512,
    long Bytes,
    DateTimeOffset InstalledAt,
    string Path,
    string Provider = "proton-ge",
    string Channel = "stable",
    string Architecture = ProtonArchitectures.X86_64);

/// <summary>The durable record of tools this module installed. A user-installed compatibility
/// tool is never written here and is therefore never removed by this module.</summary>
public sealed record ProtonManagedState(
    int SchemaVersion,
    IReadOnlyList<ProtonManagedTool> Tools)
{
    /// <summary>The current record schema.</summary>
    public const int CurrentSchemaVersion = 1;

    /// <summary>An empty record at the current schema.</summary>
    public static ProtonManagedState Empty { get; } = new(CurrentSchemaVersion, []);
}

/// <summary>One Steam app and the compatibility tool Steam currently maps it to.</summary>
public sealed record ProtonGameView(
    uint AppId,
    string Name,
    string InstallState,
    string? CompatTool,
    bool Global,
    bool? ToolInstalled,
    string? LaunchOptions = null);

/// <summary>The Steam library with its compatibility mappings and launch options.</summary>
public sealed record ProtonGamesView(
    bool SteamFound,
    string? SteamRoot,
    IReadOnlyList<ProtonGameView> Games);

/// <summary>The result of planning or applying a Steam compatibility mapping.</summary>
public sealed record ProtonMappingResult(
    uint AppId,
    bool Global,
    string? Tool,
    string? PreviousTool,
    bool Changed,
    string ConfigPath,
    string? BackupPath,
    bool Preview,
    string Detail);

/// <summary>A batch mapping operation over one or more Steam apps.</summary>
public sealed record ProtonMappingBatchView(
    bool Preview,
    IReadOnlyList<ProtonMappingResult> Items);

/// <summary>The result of planning or applying one Steam app's launch-option string.</summary>
public sealed record ProtonLaunchOptionsResult(
    uint AppId,
    string UserId,
    string? Before,
    string? After,
    bool Changed,
    string ConfigPath,
    string? BackupPath,
    bool Preview,
    string Detail,
    IReadOnlyList<ProtonLaunchOptionToken>? Tokens = null,
    IReadOnlyList<string>? Warnings = null,
    string? CommandPreview = null);

/// <summary>One shell-like token in a Steam launch-option string.</summary>
public sealed record ProtonLaunchOptionToken(
    string Text,
    string Kind,
    string? Key,
    string? Value,
    bool Known,
    string? Description);

/// <summary>A batch launch-options operation over one or more Steam apps.</summary>
public sealed record ProtonLaunchOptionsBatchView(
    bool Preview,
    IReadOnlyList<ProtonLaunchOptionsResult> Items);

/// <summary>The result of refreshing the runtime catalog from one pinned document.</summary>
public sealed record ProtonCatalogRefreshResult(
    bool Preview,
    string Source,
    string? Path,
    int Entries,
    string Detail);

/// <summary>The result of removing the cached runtime catalog.</summary>
public sealed record ProtonCatalogResetResult(
    bool Removed,
    string Path,
    string Detail);

/// <summary>The result of pruning downloaded Proton archives.</summary>
public sealed record ProtonCacheCleanResult(
    bool Preview,
    int Files,
    long Bytes,
    string Path,
    string Detail);

/// <summary>The result of installing, updating or removing a managed Proton build.</summary>
public sealed record ProtonActionResult(
    bool Succeeded,
    string Action,
    string Id,
    string? Path,
    bool Changed,
    string Detail);

/// <summary>The result of one or more managed update checks or applications.</summary>
public sealed record ProtonUpdateView(
    bool Preview,
    IReadOnlyList<ProtonActionResult> Items);

/// <summary>Exact upstream release tags derived from a pinned catalog entry. A tag is display
/// data for release notes and is never a URL; unsafe values are rejected or ignored.</summary>
internal static class ProtonReleaseTag
{
    private const int MaxLength = 128;

    internal static string? Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var tag = value.Trim();
        if (tag.Length is 0 or > MaxLength || !char.IsAsciiLetterOrDigit(tag[0]))
            return null;
        foreach (var character in tag)
        {
            if (!char.IsAsciiLetterOrDigit(character)
                && character is not ('.' or '_' or '-' or '+' or '@'))
            {
                return null;
            }
        }
        return tag;
    }

    internal static string? FromUrl(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return null;
        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var index = 0; index + 2 < segments.Length; index++)
        {
            if (!segments[index].Equals("releases", StringComparison.OrdinalIgnoreCase)
                || segments[index + 1] is not ("download" or "tag"))
            {
                continue;
            }
            var raw = segments[index + 2];
            string tag;
            try
            {
                tag = Uri.UnescapeDataString(raw);
            }
            catch (UriFormatException)
            {
                continue;
            }
            return Normalize(tag);
        }
        return null;
    }
}
