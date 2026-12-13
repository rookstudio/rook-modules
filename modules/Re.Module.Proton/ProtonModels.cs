namespace Re.Module.Proton;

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
    string Provider = "proton-ge");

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
    bool UpdateAvailable);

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
    string Channel = "stable");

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
    string Detail);

/// <summary>A batch launch-options operation over one or more Steam apps.</summary>
public sealed record ProtonLaunchOptionsBatchView(
    bool Preview,
    IReadOnlyList<ProtonLaunchOptionsResult> Items);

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
