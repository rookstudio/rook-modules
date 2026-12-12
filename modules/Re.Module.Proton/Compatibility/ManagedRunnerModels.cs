using System.Text.Json.Serialization;

namespace Re.Module.Proton.Compatibility;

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

