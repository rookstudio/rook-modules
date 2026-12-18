namespace Re.Module.Library.Install;

/// <summary>A local installer recipe. It is data, not a shell script: every effect is one typed
/// step with an explicit destination and, for downloads, a checksum.</summary>
internal sealed class InstallRecipe
{
    public int SchemaVersion { get; set; }
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public InstallGameSpec? Game { get; set; }
    public List<InstallStage> Stages { get; set; } = [];
}

internal sealed class InstallGameSpec
{
    public string? Id { get; set; }
    public string? Name { get; set; }
    public string? Executable { get; set; }
    public string? Runner { get; set; }
    public string? RunnerKind { get; set; }
    public string? Prefix { get; set; }
    public string? Arguments { get; set; }
    public Dictionary<string, string>? Environment { get; set; }
    public string? WineArch { get; set; }
}

internal sealed class InstallStage
{
    public string Name { get; set; } = "";
    public string? Consent { get; set; }
    public bool Irreversible { get; set; }
    public List<InstallStep> Steps { get; set; } = [];
}

internal sealed class InstallStep
{
    public string Type { get; set; } = "";
    public string? Url { get; set; }
    public string? Hash { get; set; }
    public string? HashAlgorithm { get; set; }
    public long? Bytes { get; set; }
    public string? To { get; set; }
    public string? From { get; set; }
    public string? Archive { get; set; }
    public string? Path { get; set; }
    public string? Content { get; set; }
    public string? Program { get; set; }
    public string? WorkDir { get; set; }
    public string? Command { get; set; }
    public string? Prefix { get; set; }
    public List<string>? Args { get; set; }
    public Dictionary<string, string>? Environment { get; set; }
}

/// <summary>One outside source or local tool a plan would use.</summary>
public sealed record InstallSource(string Kind, string Prefix, string Purpose);

/// <summary>One consented stage in a plan.</summary>
public sealed record InstallPlanStage(
    int Index,
    string Name,
    int Steps,
    long Bytes,
    bool Irreversible,
    string Consent,
    IReadOnlyList<string> RefusalCodes);

/// <summary>A dry-run installer plan. Planning never creates the root, downloads or writes.</summary>
public sealed record LibraryInstallPlan(
    string RecipeId,
    string Name,
    string InstallRoot,
    int StageCount,
    long PayloadBytes,
    long NetworkBytes,
    IReadOnlyList<InstallSource> Sources,
    IReadOnlyList<InstallPlanStage> Stages,
    bool Existing,
    string? ExistingStatus,
    string? RecipePath = null);

/// <summary>The result of a preview, run or repair.</summary>
public sealed record LibraryInstallResult(
    bool Accepted,
    bool Preview,
    string Action,
    string RecipeId,
    string InstallRoot,
    string Status,
    int StepsCompleted,
    int StepsTotal,
    string? GameId,
    string? ErrorCode,
    string? Error,
    string? Warning,
    string? Next);

/// <summary>The durable install record. StageIndex/StepIndex point at the next or failed step;
/// repair resumes there after a human confirms the irreversible stage.</summary>
public sealed record LibraryInstallState(
    string RecipeId,
    string Name,
    string RecipePath,
    string RecipeHash,
    string InstallRoot,
    string Status,
    int StageIndex,
    int StepIndex,
    int StepsCompleted,
    int StepsTotal,
    DateTimeOffset StartedAt,
    DateTimeOffset UpdatedAt,
    string? GameId,
    string? Error);

/// <summary>A status view for a recipe that may never have run.</summary>
public sealed record LibraryInstallStatus(
    string RecipeId,
    string? Name,
    string? InstallRoot,
    string Status,
    int StageIndex,
    int StepIndex,
    int StepsCompleted,
    int StepsTotal,
    DateTimeOffset? StartedAt,
    DateTimeOffset? UpdatedAt,
    string? Error,
    string? RecipePath);

/// <summary>One recorded anomaly found by <c>library install verify</c>.</summary>
public sealed record LibraryInstallVerificationIssue(
    string Path,
    string Kind,
    string? Expected = null,
    string? Actual = null);

/// <summary>The read-only result of verifying an installed recipe against its ownership manifest.</summary>
public sealed record LibraryInstallVerification(
    string RecipeId,
    string? Name,
    string InstallRoot,
    string Status,
    bool Clean,
    int OwnedFiles,
    int OwnedDirectories,
    int Missing,
    int Modified,
    int Unowned,
    IReadOnlyList<LibraryInstallVerificationIssue> Issues,
    IReadOnlyList<string> Unverifiable);

/// <summary>The result of previewing or applying an uninstall. Only paths recorded as owned by the
/// installer are removed; every unowned sibling stays and is reported as kept.</summary>
public sealed record LibraryInstallUninstallResult(
    bool Accepted,
    bool Preview,
    string RecipeId,
    string InstallRoot,
    string Status,
    IReadOnlyList<string> Removed,
    IReadOnlyList<string> Kept,
    string? Warning,
    string? Next);

/// <summary>One installer failure with a stable code.</summary>
internal sealed class InstallerException(string code, string message) : Exception(message)
{
    internal string Code { get; } = code;
}

/// <summary>The stable installer error codes.</summary>
public static class InstallerErrors
{
    public const string RecipeMissing = "installer.recipe-missing";
    public const string RecipeInvalid = "installer.recipe-invalid";
    public const string RecipeChanged = "installer.recipe-changed";
    public const string RootNotOwned = "installer.root-not-owned";
    public const string Confirmation = "installer.confirmation";
    public const string AlreadyInstalled = "installer.already-installed";
    public const string StateExists = "installer.state-exists";
    public const string NotInstalled = "installer.not-installed";
    public const string DownloadFailed = "installer.download-failed";
    public const string ChecksumMismatch = "installer.checksum-mismatch";
    public const string ArchiveInvalid = "installer.archive-invalid";
    public const string PathEscape = "installer.path-escape";
    public const string StepFailed = "installer.step-failed";
    public const string ExecuteFailed = "installer.execute-failed";
    public const string WineFailed = "installer.wine-failed";
    public const string GameConflict = "installer.game-conflict";
    public const string OwnershipMissing = "installer.ownership-missing";
    public const string OwnershipInvalid = "installer.ownership-invalid";
    public const string OwnershipConflict = "installer.ownership-conflict";
    public const string NotSucceeded = "installer.not-succeeded";
    public const string VerificationFailed = "installer.verification-failed";
    public const string UninstallFailed = "installer.uninstall-failed";
    public const string RemoveFailed = "installer.remove-failed";
    public const string Busy = "installer.busy";
}
