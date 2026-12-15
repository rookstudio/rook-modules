using System.Globalization;
using Re.GameKit;

namespace Re.Steam;

/// <summary>One app's Steam-side launch configuration: the remembered user's launch options and
/// Steam's compatibility-tool mapping. It is local evidence for a status page; it does not prove
/// that the client will accept a launch or that the mapped tool starts the game.</summary>
/// <param name="AppId">The app the configuration belongs to.</param>
/// <param name="UserId">The userdata account whose local config was read, or null when none.</param>
/// <param name="LaunchOptions">The user's launch-option string, or null when unset.</param>
/// <param name="CompatTool">The compatibility tool Steam maps the app to, including the global
/// default when the app has no per-app entry, or null.</param>
/// <param name="CompatConfig">The optional compatibility tool config token.</param>
/// <param name="CompatPriority">Steam's mapping priority, when it wrote one.</param>
/// <param name="CompatToolInstalled">Whether the mapped tool is present, null when unknown.</param>
/// <param name="CompatToolVersion">The custom tool's version token, when it publishes one.</param>
public sealed record SteamLaunchConfiguration(
    uint AppId,
    string? UserId,
    string? LaunchOptions,
    string? CompatTool,
    string? CompatConfig,
    int? CompatPriority,
    bool? CompatToolInstalled,
    string? CompatToolVersion)
{
    /// <summary>The user set a non-blank launch-option string.</summary>
    public bool HasLaunchOptions => !string.IsNullOrWhiteSpace(LaunchOptions);

    /// <summary>Steam has a compatibility tool mapping, per-app or global.</summary>
    public bool HasCompatTool => !string.IsNullOrWhiteSpace(CompatTool);

    /// <summary>The tool came from Steam's global default (<c>CompatToolMapping."0"</c>) instead of
    /// a per-app entry.</summary>
    public bool CompatToolIsGlobal { get; init; }

    /// <summary>A one-line explanation of what was read and what is missing.</summary>
    public string Detail { get; init; } = string.Empty;
}

/// <summary>Reads Steam's own launch configuration without writing it. The probe tolerates a
/// missing or malformed optional file: a game status must still work when Steam has never run.</summary>
public static class SteamLaunchConfigurationProbe
{
    private const int MaximumCachedDocuments = 8;
    private static readonly Lock DocumentGate = new();
    private static readonly Dictionary<string, CachedDocument> Documents = new(StringComparer.Ordinal);

    private sealed record CachedDocument(
        long Length,
        long LastWriteTicks,
        IReadOnlyDictionary<string, object> Root);

    /// <summary>Parses one optional Steam VDF document once per process and reuses it while its
    /// size and mtime identify the same bytes. The result is display evidence, never admission;
    /// a status page still tolerates a malformed or disappearing file through the caller's catch.</summary>
    private static IReadOnlyDictionary<string, object> ReadDocument(string path)
    {
        var info = new FileInfo(path);
        var length = info.Length;
        var ticks = info.LastWriteTimeUtc.Ticks;
        lock (DocumentGate)
        {
            if (Documents.TryGetValue(path, out var cached)
                && cached.Length == length
                && cached.LastWriteTicks == ticks)
            {
                return cached.Root;
            }
        }

        var root = ValveKeyValues.Parse(RegularFile.ReadAllText(path));
        lock (DocumentGate)
        {
            if (Documents.Count >= MaximumCachedDocuments)
                Documents.Clear();
            Documents[path] = new CachedDocument(length, ticks, root);
        }
        return root;
    }

    /// <summary>Inspects one Steam root for an app's launch options and compatibility mapping.</summary>
    public static SteamLaunchConfiguration Inspect(
        string root,
        uint appId,
        IReadOnlyList<SteamLibrary>? libraries = null)
    {
        if (string.IsNullOrWhiteSpace(root))
        {
            return new SteamLaunchConfiguration(
                appId, null, null, null, null, null, null, null)
            {
                Detail = "Steam root is unknown.",
            };
        }

        var compat = ReadCompatTool(root, appId);
        var launch = ReadLaunchOptions(root, appId);
        var (installed, version) = compat.Tool is null
            ? (null, null)
            : FindTool(root, compat.Tool, libraries);
        return new SteamLaunchConfiguration(
            appId,
            launch.UserId,
            launch.Options,
            compat.Tool,
            compat.Config,
            compat.Priority,
            installed,
            version)
        {
            CompatToolIsGlobal = compat.IsGlobal,
            Detail = Describe(
                compat.Tool, version, installed, launch.Options, compat.Issue, compat.IsGlobal),
        };
    }

    private static (string? Tool, string? Config, int? Priority, string? Issue, bool IsGlobal)
        ReadCompatTool(
            string root,
            uint appId)
    {
        var file = Path.Combine(root, "config", "config.vdf");
        if (!File.Exists(file))
            return (null, null, null, "Steam has no config.vdf.", false);

        try
        {
            var document = ReadDocument(file);
            var steam = Section(document, "InstallConfigStore")
                ?? SteamFrom(document);
            var mapping = ValveKeyValues.Object(steam, "CompatToolMapping");
            var entry = ValveKeyValues.Object(
                mapping, appId.ToString(CultureInfo.InvariantCulture));
            var isGlobal = false;
            if (entry is null)
            {
                // Steam writes the global default under the reserved key "0"; a per-app entry wins.
                entry = ValveKeyValues.Object(mapping, "0");
                isGlobal = entry is not null;
            }
            if (entry is null)
                return (null, null, null, null, false);

            int? priority = int.TryParse(
                ValveKeyValues.String(entry, "priority"),
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out var parsed)
                ? parsed
                : null;
            return (
                ValveKeyValues.String(entry, "name"),
                ValveKeyValues.String(entry, "config"),
                priority,
                null,
                isGlobal);
        }
        catch (Exception exception) when (exception is
            IOException or UnauthorizedAccessException or FormatException)
        {
            return (null, null, null, "Steam's config.vdf is unreadable.", false);
        }
    }

    private static (string? UserId, string? Options, string? Issue) ReadLaunchOptions(
        string root,
        uint appId)
    {
        var directory = Path.Combine(root, "userdata");
        if (!Directory.Exists(directory))
            return (null, null, "Steam has no userdata directory.");

        (string UserId, string File)[] candidates;
        try
        {
            candidates = Directory.EnumerateDirectories(directory)
                .Select(path => (
                    UserId: Path.GetFileName(path),
                    File: Path.Combine(path, "config", "localconfig.vdf")))
                .Where(candidate => File.Exists(candidate.File))
                .OrderByDescending(candidate => File.GetLastWriteTimeUtc(candidate.File))
                .ToArray();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return (null, null, "Steam's userdata directory is unreadable.");
        }
        if (candidates.Length == 0)
            return (null, null, "Steam has no per-user localconfig.vdf.");

        foreach (var candidate in candidates)
        {
            try
            {
                var document = ReadDocument(candidate.File);
                var steam = Section(document, "UserLocalConfigStore")
                    ?? Section(document, "InstallConfigStore")
                    ?? SteamFrom(document);
                var apps = ValveKeyValues.Object(steam, "apps");
                var entry = ValveKeyValues.Object(
                    apps, appId.ToString(CultureInfo.InvariantCulture));
                var options = ValveKeyValues.String(entry, "LaunchOptions");
                if (options is not null)
                    return (candidate.UserId, options, null);
            }
            catch (Exception exception) when (exception is
                IOException or UnauthorizedAccessException or FormatException)
            {
                // One user's unreadable file must not hide another user's configuration.
            }
        }

        return (candidates[0].UserId, null, null);
    }

    private static (bool? Installed, string? Version) FindTool(
        string root,
        string name,
        IReadOnlyList<SteamLibrary>? libraries)
    {
        if (string.IsNullOrWhiteSpace(name)
            || name.Contains(Path.DirectorySeparatorChar)
            || name.Contains(Path.AltDirectorySeparatorChar)
            || name is "." or "..")
            return (false, null);

        var toolName = NormalizeToolName(name);
        var builtIn = name.StartsWith("proton", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("steamlinuxruntime", StringComparison.OrdinalIgnoreCase);
        foreach (var toolRoot in ToolRoots(root, libraries))
        {
            var direct = Path.Combine(toolRoot, "compatibilitytools.d", name);
            if (Directory.Exists(direct))
                return (true, ReadToolVersion(direct));

            var custom = Path.Combine(toolRoot, "compatibilitytools.d");
            if (Directory.Exists(custom))
            {
                var matched = MatchDirectory(custom, toolName);
                if (matched is not null)
                    return (true, ReadToolVersion(matched));
            }

            var common = Path.Combine(toolRoot, "steamapps", "common");
            if (Directory.Exists(common))
            {
                var matched = MatchDirectory(common, toolName);
                if (matched is not null)
                    return (true, null);
            }
        }

        // An unrecognised built-in name is not proof that Steam will refuse the launch: Steam can
        // resolve runtime aliases this probe does not know. Return null so the caller does not
        // block a launch on a false negative. A custom tool that is genuinely absent is false.
        return builtIn ? (null, null) : (false, null);
    }

    private static string? MatchDirectory(string parent, string normalized)
    {
        try
        {
            return Directory.EnumerateDirectories(parent)
                .FirstOrDefault(directory =>
                    NormalizeToolName(Path.GetFileName(directory)) == normalized);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string NormalizeToolName(string value)
    {
        var text = value.ToLowerInvariant().Replace(".0", string.Empty, StringComparison.Ordinal);
        var builder = new System.Text.StringBuilder(text.Length);
        foreach (var character in text)
        {
            if (char.IsAsciiLetterOrDigit(character))
                builder.Append(character);
        }
        return builder.ToString();
    }

    private static IEnumerable<string> ToolRoots(
        string root,
        IReadOnlyList<SteamLibrary>? libraries)
    {
        var roots = new List<string> { root };
        if (libraries is not null)
        {
            foreach (var library in libraries)
            {
                if (!roots.Contains(library.Root, StringComparer.Ordinal))
                    roots.Add(library.Root);
            }
        }

        // Flatpak keeps the writable custom-tool tree under data/Steam while the client root is
        // under .local/share/Steam. ProtonUp-Qt writes the common Flatpak location.
        var marker = Path.Combine(".var", "app", "com.valvesoftware.Steam");
        var index = root.IndexOf(marker, StringComparison.Ordinal);
        if (index >= 0)
        {
            var appRoot = Path.Combine(root[..index], marker);
            var dataRoot = Path.Combine(appRoot, "data", "Steam");
            if (!roots.Contains(dataRoot, StringComparer.Ordinal))
                roots.Add(dataRoot);
        }

        foreach (var value in roots.ToArray())
        {
            var parent = Path.GetDirectoryName(value);
            if (parent is not null && !roots.Contains(parent, StringComparer.Ordinal))
                roots.Add(parent);
        }

        return roots;
    }

    private static string? ReadToolVersion(string directory)
    {
        var file = Path.Combine(directory, "version");
        if (!File.Exists(file))
            return null;
        try
        {
            var tokens = RegularFile.ReadAllText(file)
                .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            return tokens.Length > 0 ? tokens[^1] : null;
        }
        catch (Exception exception) when (exception is
            IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string Describe(
        string? tool,
        string? version,
        bool? installed,
        string? options,
        string? issue,
        bool isGlobal)
    {
        var parts = new List<string>();
        if (issue is not null)
            parts.Add(issue);
        if (string.IsNullOrWhiteSpace(tool))
        {
            parts.Add("No compatibility tool is mapped; Steam uses its built-in default.");
        }
        else if (installed == false)
        {
            parts.Add(isGlobal
                ? $"Steam's global compatibility tool {tool} is mapped but not installed."
                : $"{tool} is mapped but not installed.");
        }
        else
        {
            var scope = isGlobal ? " (global default)" : string.Empty;
            parts.Add(string.IsNullOrWhiteSpace(version)
                ? $"{tool}{scope} is mapped."
                : $"{tool}{scope} ({version}) is mapped.");
        }

        parts.Add(string.IsNullOrWhiteSpace(options)
            ? "No launch options are set."
            : $"Launch options: {options}");
        return string.Join(" ", parts);
    }

    private static IReadOnlyDictionary<string, object>? Section(
        IReadOnlyDictionary<string, object> document,
        string rootKey)
    {
        var root = ValveKeyValues.Object(document, rootKey);
        return root is null ? null : SteamFrom(root);
    }

    private static IReadOnlyDictionary<string, object>? SteamFrom(
        IReadOnlyDictionary<string, object> node) =>
        ValveKeyValues.Object(
            ValveKeyValues.Object(ValveKeyValues.Object(node, "Software"), "Valve"),
            "Steam");
}
