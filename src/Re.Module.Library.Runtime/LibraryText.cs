using Re.GameKit;
using System.Text;

namespace Re.Module.Library.Runtime;

/// <summary>The small parsing rules the command surface shares with the launcher: path expansion,
/// shell-like argument splitting and environment assignment parsing. They are intentionally
/// separate from the runner so a preview and a real launch cannot disagree.</summary>
public static class LibraryText
{
    public static string ExpandPath(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        var path = value.Trim();
        if (path == "~")
            return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (path.StartsWith("~/", StringComparison.Ordinal)
            || path.StartsWith("~" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            path = Path.Combine(home, path[2..]);
        }

        return Path.IsPathRooted(path) ? Path.GetFullPath(path) : path;
    }

    /// <summary>Expands a path that must identify a file or directory even when the caller used a
    /// relative path. A bare command name stays a command name so PATH lookup still works.</summary>
    public static string NormalizeProgram(string value)
    {
        var path = ExpandPath(value);
        return path.Contains(Path.DirectorySeparatorChar)
            || path.Contains(Path.AltDirectorySeparatorChar)
            ? Path.GetFullPath(path)
            : path;
    }

    /// <summary>Splits a quoted command-line fragment via the shared game-kit policy.</summary>
    public static IReadOnlyList<string> Split(string? text) => CommandLine.Split(text);
    /// <summary>Splits a comma-separated catalogue list, trimming entries and dropping duplicates
    /// while preserving first-seen order. An empty or blank value is an empty list.</summary>
    public static IReadOnlyList<string> List(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return [];
        var values = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in text.Split(
            ',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (seen.Add(entry))
                values.Add(entry);
        }

        return values;
    }

    /// <summary>Parses <c>KEY=VALUE;KEY2=VALUE</c>. Semicolons separate assignments; the first
    /// equals sign separates the name from a value that may contain more equals signs.</summary>
    public static IReadOnlyDictionary<string, string> EnvironmentAssignments(string? text)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(text))
            return values;
        foreach (var entry in text.Split(
            ';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var equals = entry.IndexOf('=');
            if (equals <= 0)
                throw new ArgumentException(
                    $"Environment entry '{entry}' must be KEY=VALUE.", nameof(text));
            var key = entry[..equals].Trim();
            if (!IsEnvironmentName(key))
                throw new ArgumentException(
                    $"Environment name '{key}' is not a valid shell assignment.", nameof(text));
            values[key] = entry[(equals + 1)..];
        }

        return values;
    }

    public static string Quote(string value)
    {
        if (value.Length == 0)
            return "\"\"";
        return value.Any(char.IsWhiteSpace) || value.Contains('"') || value.Contains('\'')
            ? "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal)
                .Replace("\"", "\\\"", StringComparison.Ordinal) + "\""
            : value;
    }

    public static string Command(string program, IReadOnlyList<string> arguments) =>
        string.Join(" ", new[] { Quote(program) }.Concat(arguments.Select(Quote)));

    private static bool IsEnvironmentName(string value)
    {
        if (value.Length == 0 || !(char.IsAsciiLetter(value[0]) || value[0] == '_'))
            return false;
        return value.All(character =>
            char.IsAsciiLetterOrDigit(character) || character == '_');
    }

    /// <summary>Whether a value is a valid library id: 1-64 ASCII letters, digits, '.', '_' or
    /// '-' and starting with a letter or digit.</summary>
    public static bool IsValidId(string value)
    {
        if (value.Length is 0 or > 64 || !char.IsAsciiLetterOrDigit(value[0]))
            return false;
        return value.All(character =>
            char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-');
    }
}
