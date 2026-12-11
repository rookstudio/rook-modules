using System.Text.Json.Serialization;

namespace Re.Module.Library.Local;

/// <summary>One runner archive this module downloaded, verified and unpacked. The record is the
/// ownership proof for removal: only a path under the managed runner root can be deleted.</summary>
public sealed record ManagedRunner(
    string Id,
    string Kind,
    string Version,
    string Root,
    string Executable,
    string SourceUrl,
    string Hash,
    string HashAlgorithm,
    long Bytes,
    DateTimeOffset InstalledAt)
{
    [JsonIgnore]
    public string DisplayName => $"{Id} ({Version})";
}

/// <summary>The installed managed runner set.</summary>
public sealed record ManagedRunnerList(IReadOnlyList<ManagedRunner> Runners);

/// <summary>The result of installing or removing a managed runner.</summary>
public sealed record ManagedRunnerActionResult(
    bool Accepted,
    bool Preview,
    string Action,
    string Id,
    string? Root,
    string? Executable,
    string? ErrorCode,
    string? Error,
    string? Next);

/// <summary>The stable managed-runner error codes.</summary>
public static class ManagedRunnerErrors
{
    public const string Invalid = "runner.invalid";
    public const string NotFound = "runner.not-found";
    public const string Duplicate = "runner.duplicate";
    public const string DownloadFailed = "runner.download-failed";
    public const string ChecksumMismatch = "runner.checksum-mismatch";
    public const string ArchiveInvalid = "runner.archive-invalid";
    public const string ExecutableMissing = "runner.executable-missing";
    public const string InstallFailed = "runner.install-failed";
    public const string CatalogEntryNotFound = "runner.catalog-missing";
    public const string RemoveConfirmation = "runner.remove-confirmation";
    public const string InUse = "runner.in-use";
    public const string RemoveFailed = "runner.remove-failed";
}
