using System.Reflection;
using System.Text.Json;
using Re.Module.Sdk;

namespace Re.Module.Proton.Compatibility;

/// <summary>One pinned runner offer. The URL and checksum are release data; installing still
/// requires explicit consent.</summary>
public sealed record RunnerCatalogEntry(
    string Id,
    string Kind,
    string Version,
    string Url,
    string Hash,
    string HashAlgorithm,
    long Bytes);

/// <summary>The catalog shipped with this module build.</summary>
public sealed record RunnerCatalog(int SchemaVersion, IReadOnlyList<RunnerCatalogEntry> Entries);

/// <summary>One row in an update check or update run.</summary>
public sealed record RunnerUpdateEntry(
    string Id,
    string? InstalledVersion,
    string? AvailableVersion,
    string Status,
    string? Detail);

/// <summary>The result of checking or applying catalog updates.</summary>
public sealed record RunnerUpdateResult(
    bool CheckOnly,
    IReadOnlyList<RunnerUpdateEntry> Entries);

/// <summary>Loads the embedded catalog or a caller-supplied local JSON file. A local file is a
/// test/enterprise seam; it is not fetched from the network.</summary>
internal static class RunnerCatalogLoader
{
    private const string ResourceName = "Re.Module.Proton.Compatibility.runner-catalog.json";

    internal static RunnerCatalog Load(ModuleOptions options)
    {
        var path = options.Setting("RL_RUNNERS_CATALOG");
        try
        {
            var json = string.IsNullOrWhiteSpace(path)
                ? ReadEmbedded()
                : File.ReadAllText(Path.GetFullPath(LibraryText.ExpandPath(path)));
            var catalog = JsonSerializer.Deserialize<RunnerCatalog>(
                json, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            if (catalog is null || catalog.SchemaVersion != 1 || catalog.Entries is null)
            {
                throw new ManagedRunnerException(
                    ManagedRunnerErrors.Invalid, "The runner catalog has an unsupported schema.");
            }

            foreach (var entry in catalog.Entries)
                Validate(entry);
            return catalog;
        }
        catch (ManagedRunnerException)
        {
            throw;
        }
        catch (Exception exception) when (exception is
            IOException or UnauthorizedAccessException or JsonException
            or ArgumentException or NotSupportedException)
        {
            throw new ManagedRunnerException(
                ManagedRunnerErrors.Invalid, $"Could not read the runner catalog: {exception.Message}");
        }
    }

    internal static RunnerCatalogEntry? Find(ModuleOptions options, string id) =>
        Load(options).Entries.FirstOrDefault(entry =>
            entry.Id.Equals(id, StringComparison.Ordinal));

    private static string ReadEmbedded()
    {
        using var stream = typeof(RunnerCatalogLoader).Assembly
            .GetManifestResourceStream(ResourceName)
            ?? throw new ManagedRunnerException(
                ManagedRunnerErrors.Invalid, "The embedded runner catalog is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static void Validate(RunnerCatalogEntry entry)
    {
        if (!IsValidId(entry.Id)
            || entry.Kind is not (LibraryRunnerKinds.Wine or LibraryRunnerKinds.Proton)
            || string.IsNullOrWhiteSpace(entry.Version)
            || string.IsNullOrWhiteSpace(entry.Url)
            || entry.HashAlgorithm is not ("sha256" or "sha512"))
        {
            throw new ManagedRunnerException(
                ManagedRunnerErrors.Invalid,
                $"Runner catalog entry '{entry.Id}' is incomplete or invalid.");
        }

        var expected = entry.HashAlgorithm == "sha512" ? 128 : 64;
        if (entry.Hash.Length != expected || !entry.Hash.All(char.IsAsciiHexDigit))
        {
            throw new ManagedRunnerException(
                ManagedRunnerErrors.Invalid,
                $"Runner catalog entry '{entry.Id}' has an invalid checksum.");
        }
    }

    private static bool IsValidId(string value)
    {
        if (value.Length is 0 or > 64 || !char.IsAsciiLetterOrDigit(value[0]))
            return false;
        return value.All(character =>
            char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-');
    }
}
