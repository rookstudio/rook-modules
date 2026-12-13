using System.Globalization;
using System.Text;
using Re.Module.Library.Runtime;

namespace Re.Module.Library.Local;

/// <summary>One row of a library scan. <see cref="Status"/> is <c>ready</c> for a preview,
/// <c>imported</c> after a consented write, or <c>skipped</c> with a <see cref="Reason"/>.</summary>
public sealed record LibraryScanEntry(
    string Id,
    string Name,
    string? Executable,
    string SourceFile,
    string Status,
    string? Reason);

/// <summary>The typed payload of <c>rl library scan</c>. The scan is read-only until it is
/// re-run with <c>--yes</c>; <see cref="Imported"/> is zero in a preview.</summary>
public sealed record LibraryScanResult(
    string Source,
    bool Applied,
    int Directories,
    int Scanned,
    int Ignored,
    int Ready,
    int Imported,
    int Skipped,
    IReadOnlyList<LibraryScanEntry> Entries,
    string? Detail);

/// <summary>A source-neutral game candidate discovered by one scan source. The source token is
/// stored with the recipe so a later scan can identify its own entry; <see cref="File"/> is the
/// desktop file, bundle or executable that produced it.</summary>
internal sealed record ScannedGameCandidate(
    string SourceId,
    string Source,
    string File,
    string BaseId,
    string Name,
    string Executable,
    string? Arguments,
    string? WorkingDirectory,
    string? Icon,
    IReadOnlyDictionary<string, string>? Environment);

/// <summary>A desktop entry that passed the game/application filter and was parsed safely.</summary>
internal sealed record DesktopEntryCandidate(
    string DesktopId,
    string DesktopFile,
    string BaseId,
    string Name,
    string Executable,
    string? Arguments,
    string? WorkingDirectory,
    string? Icon,
    IReadOnlyDictionary<string, string>? Environment);

/// <summary>The outcome of reading one desktop file. <see cref="IsGameEntry"/> distinguishes an
/// entry this scanner ignores as a normal application from a game-shaped entry it could not
/// import safely.</summary>
internal sealed record DesktopEntryReadResult(
    bool IsGameEntry,
    DesktopEntryCandidate? Candidate,
    string DesktopId,
    string BaseId,
    string? Name,
    string? Reason);

/// <summary>Reads one freedesktop application entry without executing it. Only the main
/// <c>[Desktop Entry]</c> group is considered; field codes are removed instead of being passed to
/// a process, and an entry is refused rather than guessed at when its command cannot be parsed.</summary>
internal static class DesktopEntryReader
{
    internal const string NotApplication = "not-an-application";
    internal const string NotGame = "not-a-game";
    internal const string Hidden = "hidden";
    internal const string MissingName = "missing-name";
    internal const string MissingExec = "missing-exec";
    internal const string MalformedExec = "malformed-exec";
    internal const string ExecutableNotFound = "executable-not-found";
    internal const string InvalidWorkdir = "invalid-workdir";
    internal const string Unreadable = "unreadable";

    private static readonly HashSet<string> Shells = new(StringComparer.Ordinal)
    {
        "sh", "bash", "dash", "zsh", "ksh", "fish", "csh", "tcsh",
    };

    internal static DesktopEntryReadResult Read(string file, string desktopId)
    {
        var baseId = LibraryScanIds.Slug(desktopId);
        var values = ReadGroup(file, out var error);
        if (values is null)
            return Invalid(desktopId, baseId, null, Unreadable, error);

        var name = values.TryGetValue("Name", out var rawName) ? rawName.Trim() : null;
        var nameOrNull = string.IsNullOrEmpty(name) ? null : name;

        if (!values.TryGetValue("Type", out var type)
            || !string.Equals(type.Trim(), "Application", StringComparison.Ordinal))
        {
            return Invalid(desktopId, baseId, nameOrNull, NotApplication, null);
        }

        if (values.TryGetValue("Hidden", out var hidden)
            && string.Equals(hidden.Trim(), "true", StringComparison.OrdinalIgnoreCase))
        {
            return Invalid(desktopId, baseId, nameOrNull, Hidden, null);
        }

        if (values.TryGetValue("NoDisplay", out var noDisplay)
            && string.Equals(noDisplay.Trim(), "true", StringComparison.OrdinalIgnoreCase))
        {
            return Invalid(desktopId, baseId, nameOrNull, Hidden, null);
        }

        if (!values.TryGetValue("Categories", out var categories)
            || !categories.Split(
                    ';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Contains("Game", StringComparer.Ordinal))
        {
            return Invalid(desktopId, baseId, nameOrNull, NotGame, null);
        }

        if (string.IsNullOrEmpty(name))
            return Invalid(desktopId, baseId, nameOrNull, MissingName, null);

        if (!values.TryGetValue("Exec", out var exec) || string.IsNullOrWhiteSpace(exec))
            return Invalid(desktopId, baseId, name, MissingExec, null);

        if (!TryParseExec(exec, out var parsed, out var execReason))
            return Invalid(desktopId, baseId, name, MalformedExec, execReason);

        var workingDirectory = (string?)null;
        if (values.TryGetValue("Path", out var path) && !string.IsNullOrWhiteSpace(path))
        {
            if (!TryDirectory(path, out workingDirectory))
                return Invalid(
                    desktopId, baseId, name, InvalidWorkdir,
                    $"Working directory '{path.Trim()}' is not an existing absolute directory.");
        }

        var icon = values.TryGetValue("Icon", out var iconValue) ? IconPath(iconValue) : null;
        var candidate = new DesktopEntryCandidate(
            desktopId,
            file,
            baseId,
            name,
            parsed.Executable,
            parsed.Arguments,
            workingDirectory,
            icon,
            parsed.Environment.Count == 0 ? null : parsed.Environment);
        return new DesktopEntryReadResult(true, candidate, desktopId, baseId, name, null);
    }

    private static DesktopEntryReadResult Invalid(
        string desktopId,
        string baseId,
        string? name,
        string reason,
        string? detail)
    {
        var isGameEntry = reason is not (NotApplication or NotGame or Hidden);
        return new DesktopEntryReadResult(
            isGameEntry,
            null,
            desktopId,
            baseId,
            name,
            detail is null ? reason : $"{reason}: {detail}");
    }

    private static Dictionary<string, string>? ReadGroup(string file, out string? error)
    {
        error = null;
        string[] lines;
        try
        {
            lines = File.ReadAllLines(file);
        }
        catch (Exception exception) when (exception is
            IOException or UnauthorizedAccessException or NotSupportedException)
        {
            error = exception.Message;
            return null;
        }

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var inGroup = false;
        var groupSeen = false;
        foreach (var raw in lines)
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0 || line[0] == '#')
                continue;
            if (line[0] == '[')
            {
                inGroup = line.Trim().Equals("[Desktop Entry]", StringComparison.Ordinal);
                groupSeen |= inGroup;
                continue;
            }

            if (!inGroup)
                continue;
            var equals = line.IndexOf('=');
            if (equals <= 0)
                continue;
            var key = line[..equals].Trim();
            if (key.Length == 0 || key.Contains('['))
                continue;
            values.TryAdd(key, line[(equals + 1)..]);
        }

        if (!groupSeen)
        {
            error = "The file has no [Desktop Entry] group.";
            return null;
        }

        return values;
    }

    private static bool TryParseExec(
        string text,
        out DesktopExec parsed,
        out string? reason)
    {
        parsed = default;
        reason = null;
        if (!TryTokenize(text, out var rawTokens))
        {
            reason = "The Exec value has an unterminated quote.";
            return false;
        }

        var tokens = new List<string>(rawTokens.Count);
        foreach (var token in rawTokens)
        {
            if (!TryStripFieldCodes(token, out var cleaned))
            {
                reason = $"The Exec value contains an unsupported field code in '{token}'.";
                return false;
            }

            if (cleaned.Length > 0)
                tokens.Add(cleaned);
        }

        if (tokens.Count == 0)
        {
            reason = "The Exec value has no command.";
            return false;
        }

        var environment = new Dictionary<string, string>(StringComparer.Ordinal);
        var index = 0;
        if (string.Equals(Path.GetFileName(tokens[0]), "env", StringComparison.Ordinal))
        {
            index = 1;
            while (index < tokens.Count)
            {
                var token = tokens[index];
                if (token.StartsWith('-'))
                {
                    reason = "The env prefix uses unsupported options.";
                    return false;
                }

                var equals = token.IndexOf('=');
                if (equals <= 0)
                    break;
                var key = token[..equals];
                if (!IsEnvironmentName(key))
                {
                    reason = $"The env assignment '{key}' is not a valid name.";
                    return false;
                }

                environment[key] = token[(equals + 1)..];
                index++;
            }

            if (index >= tokens.Count)
            {
                reason = "The env prefix has no command.";
                return false;
            }
        }

        var program = tokens[index];
        if (program.Length == 0
            || program[0] == '-'
            || program.Contains('\0')
            || Shells.Contains(Path.GetFileName(program)))
        {
            reason = "The Exec command is a shell or an option, not a direct program.";
            return false;
        }

        string executable;
        try
        {
            executable = LibraryText.NormalizeProgram(program);
        }
        catch (Exception exception) when (exception is
            ArgumentException or NotSupportedException or PathTooLongException)
        {
            reason = exception.Message;
            return false;
        }

        if (!ProgramExists(executable))
        {
            reason = $"The executable '{executable}' was not found.";
            return false;
        }

        var arguments = tokens.Skip(index + 1).ToArray();
        parsed = new DesktopExec(
            executable,
            arguments.Length == 0
                ? null
                : string.Join(" ", arguments.Select(LibraryText.Quote)),
            environment);
        return true;
    }

    private static bool TryTokenize(string text, out List<string> tokens)
    {
        tokens = [];
        var current = new StringBuilder();
        var hasToken = false;
        var quoted = false;
        for (var index = 0; index < text.Length; index++)
        {
            var character = text[index];
            if (quoted)
            {
                if (character == '"')
                {
                    quoted = false;
                    continue;
                }

                if (character == '\\' && index + 1 < text.Length
                    && (text[index + 1] is '"' or '\\' or '`' or '$'))
                {
                    current.Append(text[++index]);
                    hasToken = true;
                    continue;
                }

                current.Append(character);
                hasToken = true;
                continue;
            }

            if (character == '"')
            {
                quoted = true;
                hasToken = true;
                continue;
            }

            if (character == '\\' && index + 1 < text.Length
                && (text[index + 1] is '"' or '\\' or '`' or '$'
                    || char.IsWhiteSpace(text[index + 1])))
            {
                current.Append(text[++index]);
                hasToken = true;
                continue;
            }

            if (char.IsWhiteSpace(character))
            {
                if (hasToken)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                    hasToken = false;
                }

                continue;
            }

            current.Append(character);
            hasToken = true;
        }

        if (quoted)
            return false;
        if (hasToken)
            tokens.Add(current.ToString());
        return true;
    }

    private static bool TryStripFieldCodes(string token, out string value)
    {
        value = string.Empty;
        var builder = new StringBuilder(token.Length);
        for (var index = 0; index < token.Length; index++)
        {
            var character = token[index];
            if (character != '%')
            {
                builder.Append(character);
                continue;
            }

            if (index + 1 >= token.Length)
                return false;
            var next = token[++index];
            if (next == '%')
            {
                builder.Append('%');
                continue;
            }

            if (next is not ('f' or 'F' or 'u' or 'U' or 'i' or 'c' or 'k'
                or 'd' or 'D' or 'n' or 'N' or 'v' or 'm'))
            {
                return false;
            }
        }

        value = builder.ToString();
        return true;
    }

    private static bool IsEnvironmentName(string value)
    {
        if (value.Length == 0 || !(char.IsAsciiLetter(value[0]) || value[0] == '_'))
            return false;
        return value.All(character =>
            char.IsAsciiLetterOrDigit(character) || character == '_');
    }

    private static bool TryDirectory(string value, out string? directory)
    {
        directory = null;
        var path = value.Trim();
        if (!Path.IsPathRooted(path))
            return false;
        try
        {
            directory = Path.GetFullPath(path);
        }
        catch (Exception exception) when (exception is
            ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        return Directory.Exists(directory);
    }

    private static string? IconPath(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var icon = value.Trim();
        if (!Path.IsPathRooted(icon))
            return null;
        try
        {
            var path = Path.GetFullPath(icon);
            return File.Exists(path) ? path : null;
        }
        catch (Exception exception) when (exception is
            ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    /// <summary>Whether the program is already installed. A path is checked directly; a bare
    /// command name is looked up on PATH, exactly as a terminal would resolve it.</summary>
    private static bool ProgramExists(string program)
    {
        if (program.Contains('/'))
            return File.Exists(program);
        var path = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(path))
            return false;
        return path
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(directory => File.Exists(Path.Combine(directory, program)));
    }

    private readonly record struct DesktopExec(
        string Executable,
        string? Arguments,
        IReadOnlyDictionary<string, string> Environment);
}

/// <summary>Stable id rules shared by desktop scanning and by callers that test the preview
/// contract. A slug keeps the library id alphabet and is deterministic across runs and hosts.</summary>
internal static class LibraryScanIds
{
    internal const int MaxLength = 64;

    internal static string Slug(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return "game";
        var builder = new StringBuilder(value.Length);
        foreach (var character in value.ToLowerInvariant())
        {
            builder.Append(char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-'
                ? character
                : '-');
        }

        var text = builder.ToString().Trim('-');
        while (text.Length > 0 && !char.IsAsciiLetterOrDigit(text[0]))
            text = text[1..];
        text = text.TrimEnd('-');
        if (text.Length > MaxLength)
            text = text[..MaxLength].TrimEnd('-', '.', '_');
        return text.Length == 0 ? "game" : text;
    }

    /// <summary>The deterministic collision suffix. The first candidate keeps the bare slug; the
    /// second becomes <c>slug-2</c>, and so on, staying inside the id length limit.</summary>
    internal static string Suffixed(string baseId, int number)
    {
        var suffix = "-" + number.ToString(CultureInfo.InvariantCulture);
        var room = MaxLength - suffix.Length;
        if (room < 1)
            return suffix.TrimStart('-');
        var head = baseId.Length <= room ? baseId : baseId[..room].TrimEnd('-', '.', '_');
        return (head.Length == 0 ? "game" : head) + suffix;
    }
}

/// <summary>One source-neutral candidate read during a scan, before ids are reserved.</summary>
internal sealed record ScannedGameReadResult(
    bool IsGameEntry,
    ScannedGameCandidate? Candidate,
    string SourceId,
    string BaseId,
    string? Name,
    string? Reason);

/// <summary>One file or bundle read during a scan.</summary>
internal sealed record ScannedGameFile(string File, ScannedGameReadResult Read);

/// <summary>The complete read-only scan of one source.</summary>
internal sealed record ScannedGameDiscovery(
    IReadOnlyList<ScannedGameFile> Entries,
    int Scanned,
    int Shadowed);

/// <summary>Walks application directories and reads each desktop file once. The walk is ordered
/// and de-duplicates desktop file ids with earlier directories winning, so previews and applies
/// see the same candidates and the same collision order.</summary>
internal static class DesktopEntryScan
{
    internal static ScannedGameDiscovery Discover(IReadOnlyList<string> directories)
    {
        var entries = new List<ScannedGameFile>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var shadowed = 0;
        foreach (var directory in directories)
        {
            if (!Directory.Exists(directory))
                continue;
            foreach (var file in Enumerate(directory).OrderBy(path => path, StringComparer.Ordinal))
            {
                var desktopId = DesktopId(directory, file);
                if (!seen.Add(desktopId))
                {
                    shadowed++;
                    continue;
                }

                var read = DesktopEntryReader.Read(file, desktopId);
                entries.Add(new ScannedGameFile(file, ToCommon(read)));
            }
        }

        return new ScannedGameDiscovery(entries, entries.Count, shadowed);
    }

    private static ScannedGameReadResult ToCommon(DesktopEntryReadResult read) =>
        new(
            read.IsGameEntry,
            read.Candidate is null
                ? null
                : new ScannedGameCandidate(
                    read.Candidate.DesktopId,
                    "desktop",
                    read.Candidate.DesktopFile,
                    read.Candidate.BaseId,
                    read.Candidate.Name,
                    read.Candidate.Executable,
                    read.Candidate.Arguments,
                    read.Candidate.WorkingDirectory,
                    read.Candidate.Icon,
                    read.Candidate.Environment),
            read.DesktopId,
            read.BaseId,
            read.Name,
            read.Reason);

    private static string DesktopId(string root, string file)
    {
        var relative = Path.GetRelativePath(root, file);
        var withoutExtension = relative.EndsWith(".desktop", StringComparison.Ordinal)
            ? relative[..^".desktop".Length]
            : relative;
        return withoutExtension
            .Replace(Path.DirectorySeparatorChar, '-')
            .Replace(Path.AltDirectorySeparatorChar, '-');
    }

    private static IEnumerable<string> Enumerate(string root)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            string[] files;
            string[] children;
            try
            {
                files = Directory.GetFiles(directory, "*.desktop", SearchOption.TopDirectoryOnly);
                children = Directory.GetDirectories(directory);
            }
            catch (Exception exception) when (exception is
                IOException or UnauthorizedAccessException or NotSupportedException)
            {
                continue;
            }

            foreach (var file in files)
                yield return file;
            for (var index = children.Length - 1; index >= 0; index--)
            {
                try
                {
                    if ((File.GetAttributes(children[index]) & FileAttributes.ReparsePoint) == 0)
                        pending.Push(children[index]);
                }
                catch (Exception exception) when (exception is
                    IOException or UnauthorizedAccessException)
                {
                }
            }
        }
    }
}

/// <summary>Resolves the application directories a desktop scan reads. A caller-supplied root
/// replaces the XDG defaults; otherwise the same ordered set a desktop environment consults is
/// used. Nothing here writes or creates a directory.</summary>
internal static class LibraryScanPaths
{
    internal static IReadOnlyList<string> ExecutableDirectories(string? root)
    {
        if (string.IsNullOrWhiteSpace(root))
            return [];
        return root
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(Expand)
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    internal static IReadOnlyList<string> StartMenuDirectories()
    {
        if (!OperatingSystem.IsWindows())
            return [];
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var common = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        var directories = new List<string>();
        if (!string.IsNullOrWhiteSpace(roaming))
        {
            directories.Add(Path.Combine(
                roaming, "Microsoft", "Windows", "Start Menu", "Programs"));
        }
        if (!string.IsNullOrWhiteSpace(common))
        {
            directories.Add(Path.Combine(
                common, "Microsoft", "Windows", "Start Menu", "Programs"));
        }
        return Normalize(directories);
    }

    internal static IReadOnlyList<string> MacApplicationDirectories()
    {
        if (!OperatingSystem.IsMacOS())
            return [];
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var directories = new List<string> { "/Applications" };
        if (!string.IsNullOrWhiteSpace(home))
            directories.Add(Path.Combine(home, "Applications"));
        return Normalize(directories);
    }

    internal static IReadOnlyList<string> DesktopDirectories(string? root)
    {
        if (!string.IsNullOrWhiteSpace(root))
        {
            return root
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(Expand)
                .OfType<string>()
                .Distinct(StringComparer.Ordinal)
                .ToArray();
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var directories = new List<string>();
        var dataHome = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        directories.Add(Path.Combine(
            AbsoluteOr(dataHome, Path.Combine(home, ".local", "share")),
            "applications"));

        var dataDirs = Environment.GetEnvironmentVariable("XDG_DATA_DIRS");
        if (string.IsNullOrWhiteSpace(dataDirs))
            dataDirs = "/usr/local/share:/usr/share";
        foreach (var directory in dataDirs.Split(
            ':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (Path.IsPathRooted(directory))
                directories.Add(Path.Combine(directory, "applications"));
        }

        directories.Add(Path.Combine(home, ".local", "share", "applications"));
        return directories
            .Select(directory =>
            {
                try
                {
                    return Path.GetFullPath(directory);
                }
                catch (Exception exception) when (exception is
                    ArgumentException or NotSupportedException or PathTooLongException)
                {
                    return null;
                }
            })
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    private static IReadOnlyList<string> Normalize(IEnumerable<string> values) =>
        values
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(Expand)
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    private static string? Expand(string value)
    {
        try
        {
            return Path.GetFullPath(LibraryText.ExpandPath(value));
        }
        catch (Exception exception) when (exception is
            ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static string AbsoluteOr(string? value, string fallback) =>
        !string.IsNullOrWhiteSpace(value) && Path.IsPathRooted(value) ? value : fallback;
}
