using Re.Steam;

namespace Re.Module.Steam;

/// <summary>One installed Steam app as a machine surface reads it. The record is deliberately
/// independent of Steam's own manifest object so its JSON shape stays stable.</summary>
public sealed record SteamAppView(
    uint AppId,
    string Name,
    bool Installed,
    string InstallState,
    string? BuildId,
    string? InstallDirectory,
    string? LibraryRoot,
    DateTimeOffset? UpdatedAt,
    long? SizeOnDisk,
    string? TargetBuildId,
    int? TransferPercent)
{
    /// <summary>The depots Steam records as installed for this app.</summary>
    public IReadOnlyList<SteamDepot> InstalledDepots { get; init; } = [];

    /// <summary>The depots this app consumes from another app.</summary>
    public IReadOnlyList<SteamSharedDepot> SharedDepots { get; init; } = [];

    /// <summary>The distinct DLC app ids recorded by <see cref="InstalledDepots"/>, sorted.</summary>
    public IReadOnlyList<uint> DlcAppIds => InstalledDepots
        .Where(depot => depot.DlcAppId is not null)
        .Select(depot => depot.DlcAppId!.Value)
        .Distinct()
        .Order()
        .ToArray();

    internal static SteamAppView From(SteamApp app) => new(
        app.AppId,
        app.Name,
        app.FullyInstalled,
        app.InstallState,
        app.BuildId,
        app.InstallDirectory,
        app.LibraryRoot,
        app.LastUpdated,
        app.SizeOnDisk,
        app.TargetBuildId,
        app.Transfer is { IsActive: true } transfer ? transfer.Percent : null)
    {
        InstalledDepots = app.InstalledDepots,
        SharedDepots = app.SharedDepots,
    };
}

/// <summary>A generic Steam app's local state plus the launch configuration Steam would apply.
/// Nothing here proves ownership or that Steam accepts a launch.</summary>
public sealed record SteamAppStatus(
    bool SteamFound,
    string? SteamRoot,
    SteamClientState Client,
    SteamSessionState Session,
    SteamOwnershipState Ownership,
    uint AppId,
    string? AppName,
    bool Installed,
    string InstallState,
    string? InstallDirectory,
    string? LibraryRoot,
    string? BuildId,
    DateTimeOffset? UpdatedAt,
    SteamLaunchConfiguration Launch,
    bool PrefixExists,
    string? PrefixVersion,
    string Next,
    IReadOnlyList<SteamManifestIssue> ManifestIssues)
{
    /// <summary>The best locally cached image Steam has for this app, or null when the cache is
    /// empty. This is local evidence for a drawing surface; it is never fetched.</summary>
    public SteamArtwork? Artwork { get; init; }

    /// <summary>The transfer counters Steam last wrote for this app, or null when it wrote none.</summary>
    public SteamTransferProgress? Transfer { get; init; }

    /// <summary>Steam's reported on-disk size, or null when the manifest omits it.</summary>
    public long? SizeOnDisk { get; init; }

    /// <summary>The build Steam is moving toward, or null when none is pending.</summary>
    public string? TargetBuildId { get; init; }

    /// <summary>The depots Steam records as installed for this app.</summary>
    public IReadOnlyList<SteamDepot> InstalledDepots { get; init; } = [];

    /// <summary>The depots this app consumes from another app.</summary>
    public IReadOnlyList<SteamSharedDepot> SharedDepots { get; init; } = [];

    /// <summary>The distinct DLC app ids recorded by <see cref="InstalledDepots"/>, sorted.</summary>
    public IReadOnlyList<uint> DlcAppIds => InstalledDepots
        .Where(depot => depot.DlcAppId is not null)
        .Select(depot => depot.DlcAppId!.Value)
        .Distinct()
        .Order()
        .ToArray();
}

/// <summary>One Workshop item as the generic Steam surface reports it. <see cref="Integrity"/> is
/// populated only by an explicit verify request; a normal listing reads the manifest, not the disk.</summary>
public sealed record SteamWorkshopItemView(
    ulong ItemId,
    long Size,
    DateTimeOffset? UpdatedAt,
    string? Path,
    string? Integrity,
    long? ActualBytes,
    string? Detail);

/// <summary>The Workshop state Steam records for one app, with optional measured integrity.</summary>
public sealed record SteamWorkshopView(
    uint AppId,
    bool Verified,
    IReadOnlyList<SteamWorkshopItemView> Items);

/// <summary>One Workshop item an explicit download request targeted. <see cref="Settled"/> means
/// two consecutive directory fingerprints agreed; it is not a promise that Steam finished every
/// platform-specific step. <see cref="Integrity"/> is measured only by <c>--verify</c> or for an
/// item this command downloaded.</summary>
public sealed record SteamWorkshopDownloadItemView(
    ulong ItemId,
    string? Path,
    bool Settled,
    bool AlreadyPresent,
    long? RecordedBytes,
    long? ActualBytes,
    string? Integrity,
    string? Detail);

/// <summary>The typed result of asking Steam to download Workshop items. This is the undocumented
/// Steam client command, not a subscription and not an auto-updating install.</summary>
public sealed record SteamWorkshopDownloadView(
    uint AppId,
    bool Requested,
    bool Verified,
    IReadOnlyList<SteamWorkshopDownloadItemView> Items);

/// <summary>One read-only Steam discovery report for troubleshooting a machine.</summary>
public sealed record SteamDoctorView(
    SteamDiscoveryReport Discovery,
    SteamClientState Client,
    SteamSessionState Session,
    int Apps,
    int Games,
    IReadOnlyList<SteamManifestIssue> Issues);

/// <summary>The stable launch-outcome vocabulary shared with JSON and GUI surfaces.</summary>
public static class SteamActionOutcome
{
    /// <summary>Steam accepted the request and owns the game process.</summary>
    public const string ExternalHandoff = "external-handoff";

    /// <summary>The request was refused before any game process was handed to Steam.</summary>
    public const string Refused = "refused";
}

/// <summary>The result of an install or launch request. Steam owns the long-running game process,
/// so <see cref="Accepted"/> means the client accepted the request, not that a game loaded.</summary>
public sealed record SteamActionResult(
    bool Accepted,
    bool Preview,
    bool AlreadyInstalled,
    string Action,
    uint AppId,
    string? NextCommand,
    string? Error,
    string? Warning,
    SteamCommandResult? Steam)
{
    /// <summary>For play, <see cref="SteamActionOutcome.ExternalHandoff"/> once Steam accepted the
    /// request, otherwise <see cref="SteamActionOutcome.Refused"/>. Null for previews and install
    /// requests.</summary>
    public string? LaunchOutcome { get; init; }

    /// <summary>A stable machine code for a refusal, or null when the request was not a refusal.</summary>
    public string? ErrorCode { get; init; }

    /// <summary>The install state observed before an install/validate request, when known.</summary>
    public string? InstallState { get; init; }
}
