using System.Text.Json;
using Re.Module.Sdk;

namespace Re.Module.Proton.Compatibility;

/// <summary>Reads the embedded DXVK/VKD3D catalog or a local override. The override exists for
/// tests and mirrors; production offers are always the pinned release data in the module.</summary>
internal static class ComponentCatalogLoader
{
    private const string ResourceName = "Re.Module.Proton.Compatibility.component-catalog.json";

    internal static ComponentCatalog Load(ModuleOptions options)
    {
        var path = options.Setting("RL_COMPONENTS_CATALOG");
        try
        {
            var json = string.IsNullOrWhiteSpace(path)
                ? ReadEmbedded()
                : File.ReadAllText(Path.GetFullPath(LibraryText.ExpandPath(path)));
            var catalog = JsonSerializer.Deserialize<ComponentCatalog>(
                json, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            if (catalog is null || catalog.SchemaVersion != 1 || catalog.Entries is null)
            {
                throw new ComponentException(
                    ComponentErrors.Invalid, "The component catalog has an unsupported schema.");
            }

            foreach (var entry in catalog.Entries)
                Validate(entry);
            return catalog;
        }
        catch (ComponentException)
        {
            throw;
        }
        catch (Exception exception) when (exception is
            IOException or UnauthorizedAccessException or JsonException
            or ArgumentException or NotSupportedException)
        {
            throw new ComponentException(
                ComponentErrors.Invalid,
                $"Could not read the component catalog: {exception.Message}");
        }
    }

    /// <summary>Finds an exact catalog id, or the newest entry of a kind when given a kind.
    /// An optional channel keeps stable and preview offers independent.</summary>
    internal static ComponentCatalogEntry? Resolve(
        ModuleOptions options,
        string idOrKind,
        string? channel = null)
    {
        var catalog = Load(options);
        var value = idOrKind.Trim();
        var selected = string.IsNullOrWhiteSpace(channel)
            ? null
            : channel.Trim().ToLowerInvariant();
        if (selected is not null && selected is not ("stable" or "preview" or "legacy"))
            throw new ComponentException(
                ComponentErrors.Invalid, "Component channel must be stable, preview or legacy.");
        var exact = catalog.Entries.FirstOrDefault(entry =>
            entry.Id.Equals(value, StringComparison.OrdinalIgnoreCase)
            && (selected is null || entry.Channel.Equals(selected, StringComparison.Ordinal)));
        if (exact is not null)
            return exact;
        if (catalog.Entries.Any(entry => entry.Id.Equals(value, StringComparison.OrdinalIgnoreCase)))
        {
            throw new ComponentException(
                ComponentErrors.CatalogEntryNotFound,
                $"Component '{value}' exists but not on the {selected} channel.");
        }
        var kind = ComponentKinds.Normalize(value);
        if (!ComponentKinds.IsKnown(kind))
            return null;
        return catalog.Entries
            .Where(entry => entry.Kind == kind
                && (selected is null || entry.Channel.Equals(selected, StringComparison.Ordinal)))
            .OrderByDescending(entry => VersionKey(entry.Version))
            .ThenByDescending(entry => entry.Version, StringComparer.Ordinal)
            .FirstOrDefault();
    }

    private static string ReadEmbedded()
    {
        using var stream = typeof(ComponentCatalogLoader).Assembly
            .GetManifestResourceStream(ResourceName)
            ?? throw new ComponentException(
                ComponentErrors.Invalid, "The embedded component catalog is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static void Validate(ComponentCatalogEntry entry)
    {
        if (!IsValidId(entry.Id)
            || !ComponentKinds.IsKnown(entry.Kind)
            || string.IsNullOrWhiteSpace(entry.Version)
            || string.IsNullOrWhiteSpace(entry.Url)
            || entry.HashAlgorithm is not ("sha256" or "sha512")
            || entry.Bytes <= 0
            || entry.Channel is not ("stable" or "preview" or "legacy"))
        {
            throw new ComponentException(
                ComponentErrors.Invalid,
                $"Component catalog entry '{entry.Id}' is incomplete or invalid.");
        }

        var expected = entry.HashAlgorithm == "sha512" ? 128 : 64;
        if (entry.Hash.Length != expected || !entry.Hash.All(char.IsAsciiHexDigit))
        {
            throw new ComponentException(
                ComponentErrors.Invalid,
                $"Component catalog entry '{entry.Id}' has an invalid checksum.");
        }
    }

    private static long VersionKey(string version) =>
        Version.TryParse(version, out var parsed)
            ? parsed.Major * 100_000_000L + parsed.Minor * 1_000_000L + parsed.Build
            : 0;

    private static bool IsValidId(string value)
    {
        if (value.Length is 0 or > 64 || !char.IsAsciiLetterOrDigit(value[0]))
            return false;
        return value.All(character =>
            char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-');
    }
}
