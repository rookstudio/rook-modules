using System.Globalization;
using System.Text;
using Re.GameKit;

namespace Re.Steam;

/// <summary>One planned or applied change to a per-user Steam launch-option string.</summary>
public sealed record SteamLaunchOptionsChange(
    string Path,
    string UserId,
    uint AppId,
    string? Before,
    string? After,
    bool Changed,
    string? BackupPath);

/// <summary>Reads and updates Steam's per-user <c>localconfig.vdf</c> launch options. The writer
/// changes only <c>UserLocalConfigStore/Software/Valve/Steam/apps/&lt;appid&gt;/LaunchOptions</c>,
/// backs up the whole file and publishes it atomically. Steam must be closed before a write; the
/// caller owns that check and the user consent.</summary>
public static class SteamLaunchOptions
{
    /// <summary>Reads the current option string without planning a write.</summary>
    public static SteamLaunchOptionsChange Read(
        string steamRoot,
        uint appId,
        string? userId = null)
    {
        var (user, path) = FindConfig(steamRoot, userId);
        var before = Read(path);
        var current = ReadOption(before, appId);
        return new SteamLaunchOptionsChange(
            path, user, appId, current, current, false, null);
    }

    /// <summary>Returns the change that would be made without writing anything.</summary>
    public static SteamLaunchOptionsChange Preview(
        string steamRoot,
        uint appId,
        string? options,
        string? userId = null)
    {
        var (user, path) = FindConfig(steamRoot, userId);
        var before = Read(path);
        var (previous, after, _) = Mutate(before, appId, options);
        return new SteamLaunchOptionsChange(
            path,
            user,
            appId,
            previous,
            after,
            !string.Equals(previous, after, StringComparison.Ordinal),
            null);
    }

    /// <summary>Writes the option string after copying the previous file to
    /// <c>localconfig.vdf.rook-backup</c>. A blank string removes the key. An unchanged document
    /// is not written.</summary>
    public static SteamLaunchOptionsChange Apply(
        string steamRoot,
        uint appId,
        string? options,
        string? userId = null)
    {
        var preview = Preview(steamRoot, appId, options, userId);
        if (!preview.Changed)
            return preview;

        var backup = preview.Path + ".rook-backup";
        File.Copy(preview.Path, backup, overwrite: true);
        var (_, _, text) = Mutate(Read(preview.Path), appId, options);
        AtomicFile.Write(preview.Path, Encoding.UTF8.GetBytes(text));
        return preview with { BackupPath = backup };
    }

    private static (string UserId, string Path) FindConfig(string steamRoot, string? userId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(steamRoot);
        var directory = Path.Combine(steamRoot, "userdata");
        if (!string.IsNullOrWhiteSpace(userId))
        {
            if (userId.Any(character => !char.IsAsciiDigit(character)))
                throw new InvalidOperationException("A Steam user id must contain only digits.");
            var selected = Path.Combine(directory, userId, "config", "localconfig.vdf");
            if (!File.Exists(selected))
                throw new FileNotFoundException(
                    $"Steam's userdata/{userId}/config/localconfig.vdf was not found.", selected);
            return (userId, selected);
        }

        if (!Directory.Exists(directory))
            throw new DirectoryNotFoundException(
                "Steam's userdata directory was not found; no launch options can be changed.");

        var candidate = Directory.EnumerateDirectories(directory)
            .Select(path => (
                UserId: Path.GetFileName(path),
                Path: Path.Combine(path, "config", "localconfig.vdf")))
            .Where(item => File.Exists(item.Path))
            .OrderByDescending(item => File.GetLastWriteTimeUtc(item.Path))
            .FirstOrDefault();
        if (candidate.Path is null)
            throw new FileNotFoundException(
                "Steam has no userdata/*/config/localconfig.vdf; start Steam once to create it.");
        return candidate;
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
                $"Steam's localconfig.vdf could not be read: {exception.Message}", exception);
        }
    }

    private static string? ReadOption(string text, uint appId)
    {
        try
        {
            var root = ValveKeyValues.Parse(text);
            var section = ValveKeyValues.Object(root, "UserLocalConfigStore")
                ?? ValveKeyValues.Object(root, "InstallConfigStore");
            var steam = SteamFrom(section) ?? SteamFrom(root);
            var entry = ValveKeyValues.Object(
                ValveKeyValues.Object(steam, "apps"),
                appId.ToString(CultureInfo.InvariantCulture));
            return ValveKeyValues.String(entry, "LaunchOptions");
        }
        catch (FormatException exception)
        {
            throw new InvalidOperationException(
                "Steam's localconfig.vdf could not be parsed: " + exception.Message, exception);
        }
    }

    private static (string? Previous, string? After, string Text) Mutate(
        string text,
        uint appId,
        string? options)
    {
        Dictionary<string, object> root;
        try
        {
            root = ValveKeyValuesTree.Mutable(ValveKeyValues.Parse(text));
        }
        catch (FormatException exception)
        {
            throw new InvalidOperationException(
                "Steam's localconfig.vdf could not be parsed: " + exception.Message, exception);
        }

        var user = ValveKeyValuesTree.Ensure(root, "UserLocalConfigStore");
        var steam = ValveKeyValuesTree.Ensure(
            ValveKeyValuesTree.Ensure(ValveKeyValuesTree.Ensure(user, "Software"), "Valve"),
            "Steam");
        var apps = ValveKeyValuesTree.Ensure(steam, "apps");
        var key = appId.ToString(CultureInfo.InvariantCulture);
        var entry = ValveKeyValuesTree.Ensure(apps, key);
        var previous = entry.TryGetValue("LaunchOptions", out var value)
            ? value as string
            : null;

        var after = string.IsNullOrWhiteSpace(options) ? null : options.Trim();
        if (after is null)
            entry.Remove("LaunchOptions");
        else
            entry["LaunchOptions"] = after;

        return (previous, after, ValveKeyValuesWriter.Write(root, text.Length + 256));
    }

    private static IReadOnlyDictionary<string, object>? SteamFrom(
        IReadOnlyDictionary<string, object>? section)
    {
        if (section is null)
            return null;
        return ValveKeyValues.Object(
            ValveKeyValues.Object(ValveKeyValues.Object(section, "Software"), "Valve"),
            "Steam");
    }
}
