using System.Globalization;
using System.Text;
using Re.Module.Sdk;
using Re.Steam;

namespace Re.Module.Library.Import;

/// <summary>Reads non-Steam shortcuts Steam keeps in each account's local VDF file. Real Steam
/// apps are already represented by the Steam module and are deliberately not copied here; a
/// shortcut is a local command Steam only fronts, so it belongs in the local library.</summary>
internal static class SteamShortcutImport
{
    internal const string Source = "steam";

    internal static IReadOnlyList<LibraryImportCandidate> Discover(ModuleOptions options)
    {
        var configuredRoot = options.Setting("RL_STEAM_ROOT")
            ?? options.Setting("RELIB_STEAM_ROOT");
        var home = options.Setting("RL_STEAM_HOME");
        var root = SteamEnvironment.FindRoot(
            new SteamDiscoveryOptions(Root: configuredRoot, Home: home));
        if (string.IsNullOrWhiteSpace(root))
        {
            throw new LibraryImportException(
                LocalGameErrors.ImportSourceMissing,
                "Steam was not found. Install Steam or set RL_STEAM_ROOT.");
        }

        var userdata = Path.Combine(root, "userdata");
        if (!Directory.Exists(userdata))
            return [];

        var candidates = new List<LibraryImportCandidate>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        string[] shortcutsFiles;
        try
        {
            shortcutsFiles = Directory
                .EnumerateDirectories(userdata)
                .Select(directory => Path.Combine(directory, "config", "shortcuts.vdf"))
                .Where(File.Exists)
                .OrderBy(path => path, StringComparer.Ordinal)
                .ToArray();
        }
        catch (Exception exception) when (exception is
            IOException or UnauthorizedAccessException)
        {
            candidates.Add(new LibraryImportCandidate(
                new LocalGame("steam-shortcuts-unreadable", "Steam shortcuts", Profiles: []),
                $"Steam userdata is unreadable: {exception.Message}"));
            return candidates;
        }

        foreach (var shortcuts in shortcutsFiles)
        {
            IReadOnlyList<SteamShortcut> shortcutsRead;
            try
            {
                shortcutsRead = SteamShortcutReader.Read(shortcuts);
            }
            catch (Exception exception) when (exception is
                IOException or UnauthorizedAccessException or InvalidDataException)
            {
                candidates.Add(UnreadableShortcut(shortcuts, exception));
                continue;
            }

            foreach (var shortcut in shortcutsRead)
            {
                if (shortcut.Hidden || string.IsNullOrWhiteSpace(shortcut.Name)
                    || string.IsNullOrWhiteSpace(shortcut.Executable))
                    continue;
                var key = shortcut.Name + "\0" + shortcut.Executable;
                if (!seen.Add(key))
                    continue;
                var baseId = ShortcutId(shortcut);
                var id = baseId;
                var suffix = 2;
                while (!ids.Add(id))
                    id = $"{baseId}-{suffix++}";
                var executable = NormalizeExecutable(shortcut.Executable);
                var profile = new LocalLaunchProfile(
                    "default",
                    "Default",
                    executable,
                    LibraryRunner.Native,
                    null,
                    NormalizeDirectory(shortcut.StartDirectory)
                        ?? Path.GetDirectoryName(executable),
                    null,
                    string.IsNullOrWhiteSpace(shortcut.Arguments)
                        ? null
                        : shortcut.Arguments.Trim(),
                    null,
                    IsDefault: true);
                var game = new LocalGame(
                    id,
                    shortcut.Name.Trim(),
                    Metadata: new LocalGameMetadata(
                        Platform: PlatformFor(shortcut.Executable),
                        Source: Source,
                        SourceId: shortcut.AppId == 0
                            ? null
                            : shortcut.AppId.ToString(CultureInfo.InvariantCulture)),
                    Artwork: new LocalGameArtwork(Logo: NormalizeLogo(shortcut.Icon)),
                    Profiles: [profile],
                    AddedAt: DateTimeOffset.UtcNow);
                candidates.Add(new LibraryImportCandidate(
                    game,
                    "Steam shortcut; Steam normally applies its own compatibility settings. "
                    + "Edit --runner or --prefix if the command needs Wine."));
            }
        }

        return candidates;
    }

    private static string NormalizeExecutable(string value)
    {
        var executable = LibraryText.NormalizeProgram(value);
        if (!executable.EndsWith(".app", StringComparison.OrdinalIgnoreCase)
            || !Directory.Exists(executable))
        {
            return executable;
        }

        var macos = Path.Combine(executable, "Contents", "MacOS");
        try
        {
            return Directory.EnumerateFiles(macos)
                .OrderBy(path => path, StringComparer.Ordinal)
                .FirstOrDefault() ?? executable;
        }
        catch (Exception exception) when (exception is
            IOException or UnauthorizedAccessException or DirectoryNotFoundException)
        {
            return executable;
        }
    }

    private static string PlatformFor(string executable) =>
        executable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? "Windows"
            : executable.EndsWith(".app", StringComparison.OrdinalIgnoreCase)
                ? "macOS"
                : OperatingSystem.IsWindows()
                    ? "Windows"
                    : OperatingSystem.IsMacOS()
                        ? "macOS"
                        : "Linux";

    private static LibraryImportCandidate UnreadableShortcut(
        string path,
        Exception exception)
    {
        var account = Path.GetFileName(
            Path.GetDirectoryName(Path.GetDirectoryName(path)) ?? "user");
        var id = "steam-shortcuts-" + SafeSlug(account);
        if (id.Length > 64)
            id = id[..64].TrimEnd('-');
        return new LibraryImportCandidate(
            new LocalGame(id, "Steam shortcuts", Profiles: []),
            $"Could not read {path}: {exception.Message}");
    }

    private static string ShortcutId(SteamShortcut shortcut)
    {
        var baseId = shortcut.AppId == 0
            ? "steam-shortcut-" + SafeSlug(shortcut.Name)
            : "steam-shortcut-" + shortcut.AppId.ToString(CultureInfo.InvariantCulture);
        // Leave room for a collision suffix without exceeding the library's 64-char id limit.
        if (baseId.Length > 60)
            baseId = baseId[..60].TrimEnd('-');
        return baseId;
    }

    private static string SafeSlug(string value)
    {
        var slug = new string(value.ToLowerInvariant()
            .Select(character => char.IsAsciiLetterOrDigit(character)
                || character is '.' or '_' or '-'
                ? character
                : '-')
            .ToArray()).Trim('-');
        return slug.Length == 0 ? "game" : slug;
    }

    private static string? NormalizeDirectory(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? null
            : Path.GetFullPath(LibraryText.ExpandPath(value));

    private static string? NormalizeLogo(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var path = Path.GetFullPath(LibraryText.ExpandPath(value));
        return File.Exists(path) ? path : null;
    }
}

/// <summary>One non-Steam shortcut parsed from Steam's binary VDF file.</summary>
internal sealed record SteamShortcut(
    string Name,
    string? Executable,
    string? StartDirectory,
    string? Arguments,
    string? Icon,
    long AppId,
    bool Hidden);

/// <summary>The minimal binary VDF reader Steam uses for shortcuts.vdf. It accepts the standard
/// scalar types and nested objects, ignores keys the library does not need, and rejects malformed
/// input instead of guessing.</summary>
internal static class SteamShortcutReader
{
    private const int MaxDepth = 16;
    private const int MaxStringBytes = 1024 * 1024;

    internal static IReadOnlyList<SteamShortcut> Read(string path)
    {
        using var stream = File.OpenRead(path);
        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: false);
        if (stream.Length == 0)
            return [];

        var type = reader.ReadByte();
        if (type != 0x00)
            throw new InvalidDataException("shortcuts.vdf does not start with an object.");
        _ = ReadCString(reader);
        var objects = new List<IReadOnlyDictionary<string, object?>>();
        ReadObject(reader, 0, objects);
        return objects
            .Select(ToShortcut)
            .Where(shortcut => shortcut is not null)
            .Cast<SteamShortcut>()
            .ToArray();
    }

    private static void ReadObject(
        BinaryReader reader,
        int depth,
        List<IReadOnlyDictionary<string, object?>> objects)
    {
        if (depth > MaxDepth)
            throw new InvalidDataException("shortcuts.vdf is nested too deeply.");

        var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        while (true)
        {
            var type = reader.ReadByte();
            if (type == 0x08)
            {
                if (values.ContainsKey("appname") || values.ContainsKey("AppName"))
                    objects.Add(values);
                return;
            }

            var key = ReadCString(reader);
            if (type == 0x00)
            {
                ReadObject(reader, depth + 1, objects);
                continue;
            }

            values[key] = ReadValue(reader, type);
        }
    }

    private static object? ReadValue(BinaryReader reader, byte type) => type switch
    {
        0x01 => ReadCString(reader),
        0x02 => reader.ReadInt32(),
        0x03 => reader.ReadSingle(),
        0x04 => reader.ReadUInt32(),
        0x05 => ReadWString(reader),
        0x06 => reader.ReadUInt32(),
        0x07 => reader.ReadUInt64(),
        _ => throw new InvalidDataException($"Unknown binary VDF type 0x{type:x2}."),
    };

    private static string ReadCString(BinaryReader reader)
    {
        using var bytes = new MemoryStream();
        while (true)
        {
            var value = reader.ReadByte();
            if (value == 0)
                return Encoding.UTF8.GetString(bytes.ToArray());
            if (bytes.Length >= MaxStringBytes)
                throw new InvalidDataException("shortcuts.vdf contains an oversized string.");
            bytes.WriteByte(value);
        }
    }

    private static string ReadWString(BinaryReader reader)
    {
        var builder = new StringBuilder();
        for (var index = 0; index < MaxStringBytes; index++)
        {
            var value = reader.ReadUInt16();
            if (value == 0)
                return builder.ToString();
            builder.Append((char)value);
        }

        throw new InvalidDataException("shortcuts.vdf contains an oversized wide string.");
    }

    private static SteamShortcut? ToShortcut(IReadOnlyDictionary<string, object?> values)
    {
        var name = Text(values, "appname");
        if (string.IsNullOrWhiteSpace(name))
            return null;
        var appId = Number(values, "appid");
        return new SteamShortcut(
            name,
            Text(values, "exe"),
            Text(values, "StartDir"),
            Text(values, "LaunchOptions"),
            Text(values, "icon"),
            appId,
            Number(values, "IsHidden") != 0);
    }

    private static string? Text(IReadOnlyDictionary<string, object?> values, string key) =>
        values.TryGetValue(key, out var value) ? value?.ToString()?.Trim().Trim('"') : null;

    private static long Number(IReadOnlyDictionary<string, object?> values, string key)
    {
        if (!values.TryGetValue(key, out var value) || value is null)
            return 0;
        return value switch
        {
            int number => number,
            long number => number,
            uint number => number,
            ulong number => (long)number,
            _ when long.TryParse(
                value.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture,
                out var parsed) => parsed,
            _ => 0,
        };
    }
}
