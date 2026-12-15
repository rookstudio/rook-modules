using System.Globalization;
using System.Text;
using Re.GameKit;

namespace Re.Steam;

/// <summary>One planned or applied change to Steam's compatibility-tool mapping. The record names
/// the exact config file and mapping target; it never contains the full config text.</summary>
public sealed record SteamCompatibilityChange(
    string Path,
    uint AppId,
    bool Global,
    string? Tool,
    bool Changed,
    string? BackupPath);

/// <summary>Reads and updates Steam's <c>config/config.vdf</c> compatibility mapping. The writer is
/// deliberately explicit: it parses the document, changes only the requested mapping entry, renders
/// a canonical VDF and publishes it atomically after a backup. Steam must be closed before a write;
/// the caller owns that check and the user consent.</summary>
public static class SteamCompatibilityMapping
{
    private const string MappingKey = "CompatToolMapping";

    /// <summary>Returns the change that would be made without writing anything.</summary>
    public static SteamCompatibilityChange Preview(
        string steamRoot,
        uint appId,
        string? tool,
        bool global = false)
    {
        var path = ConfigPath(steamRoot);
        var before = Read(path);
        var after = Mutate(before, appId, tool, global);
        return new SteamCompatibilityChange(
            path,
            global ? 0 : appId,
            global,
            tool,
            !string.Equals(before, after, StringComparison.Ordinal),
            null);
    }

    /// <summary>Writes the mapping atomically after copying the previous file to
    /// <c>config.vdf.rook-backup</c>. The caller must have established that Steam is not running and
    /// that the tool is installed. An unchanged document is not written.</summary>
    public static SteamCompatibilityChange Apply(
        string steamRoot,
        uint appId,
        string? tool,
        bool global = false)
    {
        var preview = Preview(steamRoot, appId, tool, global);
        if (!preview.Changed)
            return preview;

        var backup = preview.Path + ".rook-backup";
        File.Copy(preview.Path, backup, overwrite: true);
        var after = Mutate(Read(preview.Path), appId, tool, global);
        AtomicFile.Write(preview.Path, Encoding.UTF8.GetBytes(after));
        return preview with { BackupPath = backup };
    }

    private static string ConfigPath(string steamRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(steamRoot);
        var path = System.IO.Path.Combine(steamRoot, "config", "config.vdf");
        if (!File.Exists(path))
            throw new FileNotFoundException("Steam's config/config.vdf was not found.", path);
        return path;
    }

    private static string Read(string path)
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException(
                $"Steam's config.vdf could not be read: {exception.Message}", exception);
        }
    }

    private static string Mutate(string text, uint appId, string? tool, bool global)
    {
        Dictionary<string, object> root;
        try
        {
            root = ValveKeyValuesTree.Mutable(ValveKeyValues.Parse(text));
        }
        catch (FormatException exception)
        {
            throw new InvalidOperationException(
                "Steam's config.vdf could not be parsed: " + exception.Message, exception);
        }

        var install = ValveKeyValuesTree.Ensure(root, "InstallConfigStore");
        var software = ValveKeyValuesTree.Ensure(install, "Software");
        var valve = ValveKeyValuesTree.Ensure(software, "Valve");
        var steam = ValveKeyValuesTree.Ensure(valve, "Steam");
        var mapping = ValveKeyValuesTree.Ensure(steam, MappingKey);
        var key = (global ? 0 : appId).ToString(CultureInfo.InvariantCulture);

        if (string.IsNullOrWhiteSpace(tool))
        {
            mapping.Remove(key);
        }
        else
        {
            var entry = ValveKeyValuesTree.Ensure(mapping, key);
            entry["name"] = tool;
            if (!entry.ContainsKey("config"))
                entry["config"] = string.Empty;
            entry["priority"] = "250";
        }

        var output = ValveKeyValuesWriter.Write(root, text.Length + 256);
        return output;
    }

}
