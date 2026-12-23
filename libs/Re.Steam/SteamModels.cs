namespace Re.Steam;

/// <summary>Where Steam and its libraries live. A library is a <c>steamapps</c> directory; the root
/// is the Steam client directory that owns the primary library.</summary>
public sealed record SteamLibrary(string Root, string SteamApps);

/// <summary>One locally cached image Steam associates with an app. Steam downloads these beside the
/// client; the launcher only reads the cache and never fetches artwork.</summary>
/// <param name="Path">The absolute image path.</param>
/// <param name="Kind">The cache role, one of <see cref="SteamArtworkKind"/>.</param>
public sealed record SteamArtwork(string Path, string Kind);

/// <summary>The stable cache roles a <see cref="SteamArtwork"/> names.</summary>
public static class SteamArtworkKind
{
    /// <summary>The transparent library logo, the best emblem source.</summary>
    public const string Logo = "logo";

    /// <summary>The portrait library capsule.</summary>
    public const string Capsule = "capsule";

    /// <summary>The store header image.</summary>
    public const string Header = "header";

    /// <summary>The wide hero image.</summary>
    public const string Hero = "hero";

    /// <summary>A real square app icon from the cache (a hash-named icon or legacy icon file),
    /// the last fallback before generated block letters.</summary>
    public const string Icon = "icon";
}

/// <summary>The byte counters Steam writes into an app manifest while it downloads or stages an
/// install. The values are evidence, not a live progress feed: Steam updates the manifest at its
/// own cadence, and a completed or idle install can still carry the previous transfer's totals.
/// Callers must combine this with <see cref="SteamApp.InstallState"/> before calling it progress.</summary>
public sealed record SteamTransferProgress(
    long BytesDownloaded,
    long BytesToDownload,
    long BytesStaged,
    long BytesToStage)
{
    /// <summary>Bytes already downloaded and staged.</summary>
    public long CompletedBytes => BytesDownloaded + BytesStaged;

    /// <summary>Bytes Steam counted for this transfer.</summary>
    public long TotalBytes => BytesToDownload + BytesToStage;

    /// <summary>Bytes still to download or stage, never negative.</summary>
    public long RemainingBytes => Math.Max(0, TotalBytes - CompletedBytes);

    /// <summary>Whether Steam still has bytes to move for the recorded transfer.</summary>
    public bool IsActive => TotalBytes > 0 && RemainingBytes > 0;

    /// <summary>Whole-percent completion, or null when Steam recorded no bytes.</summary>
    public int? Percent => TotalBytes <= 0
        ? null
        : (int)Math.Round(CompletedBytes * 100.0 / TotalBytes, MidpointRounding.AwayFromZero);
}

/// <summary>One depot Steam records as installed for an app. Steam writes <c>dlcappid</c> only for
/// a depot that belongs to a downloadable content app; its absence is not proof that a depot is
/// base content.</summary>
public sealed record SteamDepot(
    uint DepotId,
    string? ManifestId,
    long? SizeOnDisk,
    uint? DlcAppId);

/// <summary>One depot an app consumes from another app, usually a redistributable runtime. Steam
/// records the owning app id as the value.</summary>
public sealed record SteamSharedDepot(uint DepotId, uint AppId);

/// <summary>One app manifest under a library. <see cref="InstallDirectory"/> is the absolute
/// <c>steamapps/common/...</c> path the manifest names. <see cref="StateFlags"/> is Steam's raw
/// <c>AppState.StateFlags</c> value, so callers can report the manifest state without guessing.</summary>
public sealed record SteamApp(
    uint AppId,
    string Name,
    string InstallDirectory,
    string LibraryRoot,
    string? BuildId,
    DateTimeOffset? LastUpdated,
    bool FullyInstalled,
    int StateFlags)
{
    /// <summary>The stable install-state token for <see cref="StateFlags"/>.</summary>
    public string InstallState => SteamInstallState.FromStateFlags(StateFlags, FullyInstalled);

    /// <summary>Steam installs tools beside games. Match the directory, not the localized
    /// display name: games can also have titles starting with “Proton”.</summary>
    public bool IsSteamTool()
    {
        var directory = Path.GetFileName(Path.TrimEndingDirectorySeparator(InstallDirectory));
        return directory.Equals("Proton - Experimental", StringComparison.OrdinalIgnoreCase)
            || directory.Equals("Proton Hotfix", StringComparison.OrdinalIgnoreCase)
            || (directory.StartsWith("Proton ", StringComparison.OrdinalIgnoreCase)
                && directory.Length > "Proton ".Length
                && char.IsAsciiDigit(directory["Proton ".Length]))
            || directory.StartsWith("SteamLinuxRuntime", StringComparison.OrdinalIgnoreCase)
            || directory.StartsWith("Steamworks", StringComparison.OrdinalIgnoreCase)
            || directory.Equals("SteamVR", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The transfer counters Steam last wrote for this app, or null when it wrote none.</summary>
    public SteamTransferProgress? Transfer { get; init; }

    /// <summary>Steam's own on-disk size for the installed app, or null when the manifest omits it.</summary>
    public long? SizeOnDisk { get; init; }

    /// <summary>The build Steam is moving toward, when it differs from the installed
    /// <see cref="BuildId"/>. Steam writes <c>0</c> when no target is pending.</summary>
    public string? TargetBuildId { get; init; }

    /// <summary>The depots this manifest records as installed, sorted by depot id.</summary>
    public IReadOnlyList<SteamDepot> InstalledDepots { get; init; } = [];

    /// <summary>The depots this app consumes from another app, sorted by depot id.</summary>
    public IReadOnlyList<SteamSharedDepot> SharedDepots { get; init; } = [];

    /// <summary>The Steam beta branch key from the manifest's <c>UserConfig.BetaKey</c>, or null
    /// when no beta branch is selected (missing or empty). Steam uses an empty value for the
    /// default/stable branch.</summary>
    public string? BetaKey { get; init; }

    /// <summary>The distinct DLC app ids recorded by <see cref="InstalledDepots"/>, sorted. An
    /// empty list means Steam recorded no <c>dlcappid</c>; it does not prove the app has no DLC.</summary>
    public IReadOnlyList<uint> DlcAppIds => InstalledDepots
        .Where(depot => depot.DlcAppId is not null)
        .Select(depot => depot.DlcAppId!.Value)
        .Distinct()
        .Order()
        .ToArray();
}

/// <summary>Stable install-state tokens shared with the product commands and the GUI. The names are
/// the only contract: <see cref="FromStateFlags"/> is a pure mapping from Steam's manifest flags and
/// never touches the filesystem.</summary>
public static class SteamInstallState
{
    /// <summary>Steam's flags carry no state this launcher recognizes.</summary>
    public const string Unknown = "unknown";

    /// <summary>Steam itself is not present, so no manifest state can be read.</summary>
    public const string Unavailable = "unavailable";

    /// <summary>No manifest exists, or Steam marks the app uninstalled.</summary>
    public const string NotInstalled = "not-installed";

    /// <summary>Steam has an update queued.</summary>
    public const string Queued = "queued";

    /// <summary>Steam is installing, updating or validating app files.</summary>
    public const string Installing = "installing";

    /// <summary>The app is installed and Steam requires an update before it is current.</summary>
    public const string UpdatePending = "update-pending";

    /// <summary>Steam reports the app fully installed and its directory exists.</summary>
    public const string Installed = "installed";

    /// <summary>Steam reports installed files but they are missing, corrupt, or the install
    /// directory is gone.</summary>
    public const string FilesCorrupt = "files-corrupt";

    private const int UninstalledFlag = 1;
    private const int UpdateRequiredFlag = 2;
    private const int FullyInstalledFlag = 4;
    private const int UpdateQueuedFlag = 8;
    private const int FilesMissingFlag = 32;
    private const int FilesCorruptFlag = 128;

    private const int InstallingFlags =
        256 | 512 | 1024 | 8192 | 16384 | 32768 | 65536 | 131072 | 262144 | 524288 | 1048576;

    /// <summary>The app is installed and Steam allows launching it. A pending update is still
    /// launchable; a queued or active download is not.</summary>
    public static bool IsLaunchable(string state) =>
        state is Installed or UpdatePending;

    /// <summary>Steam has content on disk or a manifest that is not an uninstalled app.</summary>
    public static bool IsPresent(string state) =>
        state is not (NotInstalled or Unavailable);

    /// <summary>Maps Steam <c>AppState.StateFlags</c> to a stable install-state token.
    /// <paramref name="fullyInstalled"/> is the caller's <c>StateFlags &amp; 4</c> plus directory
    /// existence check, so the mapping agrees with <see cref="SteamApp.FullyInstalled"/>.</summary>
    public static string FromStateFlags(int flags, bool fullyInstalled)
    {
        if (flags == 0)
            return NotInstalled;
        if ((flags & (FilesMissingFlag | FilesCorruptFlag)) != 0)
            return FilesCorrupt;
        if ((flags & InstallingFlags) != 0)
            return Installing;
        if ((flags & UpdateQueuedFlag) != 0)
            return Queued;
        if ((flags & UpdateRequiredFlag) != 0)
            return fullyInstalled ? UpdatePending : NotInstalled;
        if ((flags & FullyInstalledFlag) != 0)
            return fullyInstalled ? Installed : FilesCorrupt;
        if ((flags & UninstalledFlag) != 0)
            return NotInstalled;
        return Unknown;
    }
}

/// <summary>The result of asking the Steam client to do something. Steam hands a launch to its own
/// process tree and an install to its own UI, so an exit code describes the request, not the game
/// process.</summary>
public sealed record SteamCommandResult(
    bool Started,
    int? ExitCode,
    string Output,
    string Error)
{
    /// <summary>The request was accepted when the client process started successfully. A handoff
    /// may have no exit code because the launcher deliberately does not wait for Steam's client.</summary>
    public bool AwaitingSteam => Started && ExitCode is null or 0;
}

/// <summary>An exact command line the Steam client should receive. Kept as data so tests can
/// assert arguments without spawning Steam.</summary>
public sealed record SteamCommandSpec(string Program, IReadOnlyList<string> Arguments)
{
    /// <summary>Whether the runner should wait for this short-lived front process. Launch and
    /// install are external handoffs: when Steam is closed the wrapper can stay in the foreground
    /// for the whole client lifetime, so those requests must not block the launcher.</summary>
    public bool WaitForExit { get; init; } = true;
}
