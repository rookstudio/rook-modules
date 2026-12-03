using System.Text.Json.Serialization;

namespace Re.Module.Library;

/// <summary>The DXVK/VKD3D family a prefix component belongs to.</summary>
public static class ComponentKinds
{
    public const string Dxvk = "dxvk";
    public const string Vkd3d = "vkd3d";

    internal static bool IsKnown(string? kind) => kind is Dxvk or Vkd3d;

    internal static string Normalize(string? kind) =>
        string.IsNullOrWhiteSpace(kind)
            ? ""
            : kind.Trim().ToLowerInvariant() switch
            {
                "vkd3d-proton" => Vkd3d,
                var value => value,
            };
}

/// <summary>One pinned DXVK or VKD3D-Proton archive offer.</summary>
public sealed record ComponentCatalogEntry(
    string Id,
    string Kind,
    string Version,
    string Url,
    string Hash,
    string HashAlgorithm,
    long Bytes);

/// <summary>The component catalog shipped with this module build.</summary>
public sealed record ComponentCatalog(int SchemaVersion, IReadOnlyList<ComponentCatalogEntry> Entries);

/// <summary>One DLL inside a managed component archive. The path is relative to the component
/// root and the SHA-256 is checked before a prefix copy is written.</summary>
public sealed record ManagedComponentFile(
    string Arch,
    string Name,
    string RelativePath,
    string Sha256,
    long Bytes);

/// <summary>A verified component archive extracted under the managed component root.</summary>
public sealed record ManagedComponent(
    string Id,
    string Kind,
    string Version,
    string Root,
    string SourceUrl,
    string Hash,
    string HashAlgorithm,
    long Bytes,
    IReadOnlyList<ManagedComponentFile> Files,
    DateTimeOffset InstalledAt)
{
    [JsonIgnore]
    public string DisplayName => $"{Kind} {Version}";
}

/// <summary>The installed managed component set.</summary>
public sealed record ManagedComponentList(IReadOnlyList<ManagedComponent> Components);

/// <summary>One row shown by <c>library component list</c>.</summary>
public sealed record ComponentView(
    string Id,
    string Kind,
    string Version,
    bool Installed,
    int Files,
    long Bytes,
    string? Root,
    string SourceUrl);

/// <summary>The catalog plus the managed components already on disk.</summary>
public sealed record ComponentListResult(
    IReadOnlyList<ComponentView> Components,
    int InstalledCount);

/// <summary>The result of installing, applying or reverting one component.</summary>
public sealed record ManagedComponentActionResult(
    bool Accepted,
    bool Preview,
    string Action,
    string Kind,
    string? ComponentId,
    string? GameId,
    string? ProfileId,
    string? Prefix,
    int Files,
    long Bytes,
    string? ErrorCode,
    string? Error,
    string? Warning,
    string? Next);

/// <summary>One component recorded in a prefix manifest.</summary>
public sealed record PrefixComponentView(
    string Kind,
    string ComponentId,
    string Version,
    int Files,
    DateTimeOffset AppliedAt);

/// <summary>The prefix facts <c>library component status</c> reports.</summary>
public sealed record PrefixComponentStatus(
    string GameId,
    string ProfileId,
    string? Prefix,
    bool PrefixExists,
    bool Initialized,
    string? Arch,
    IReadOnlyList<PrefixComponentView> Components,
    IReadOnlyList<string> DllOverrides,
    string Summary);

/// <summary>One component operation refused with a stable code.</summary>
internal sealed class ComponentException(string code, string message) : Exception(message)
{
    internal string Code { get; } = code;
}

/// <summary>The stable component error codes.</summary>
public static class ComponentErrors
{
    public const string Invalid = "component.invalid";
    public const string NotFound = "component.not-found";
    public const string Duplicate = "component.duplicate";
    public const string DownloadFailed = "component.download-failed";
    public const string ChecksumMismatch = "component.checksum-mismatch";
    public const string ArchiveInvalid = "component.archive-invalid";
    public const string FilesMissing = "component.files-missing";
    public const string InstallFailed = "component.install-failed";
    public const string CatalogEntryNotFound = "component.catalog-missing";
    public const string RemoveFailed = "component.remove-failed";
    public const string PrefixMissing = "component.prefix-missing";
    public const string PrefixUnsupported = "component.prefix-unsupported";
    public const string ApplyConfirmation = "component.apply-confirmation";
    public const string RevertConfirmation = "component.revert-confirmation";
    public const string AlreadyApplied = "component.already-applied";
    public const string NotApplied = "component.not-applied";
    public const string ApplyFailed = "component.apply-failed";
    public const string RevertFailed = "component.revert-failed";
    public const string ManifestInvalid = "component.manifest-invalid";
    public const string FileConflict = "component.file-conflict";
}
