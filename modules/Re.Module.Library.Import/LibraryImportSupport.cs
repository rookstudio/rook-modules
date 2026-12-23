using System.Globalization;
using System.Text.Json;
using Re.Module.Sdk;

namespace Re.Module.Library.Import;

/// <summary>Small, source-neutral path and map helpers shared by the import scanners. They never
/// write and never start a process; a malformed optional file is skipped by its scanner.</summary>
internal static class LibraryImportSupport
{
    internal static string? Setting(ModuleOptions options, params string[] names)
    {
        foreach (var name in names)
        {
            if (options.Setting(name) is { Length: > 0 } value)
                return value;
        }

        return null;
    }

    internal static string Xdg(string name, string fallback)
    {
        var value = Environment.GetEnvironmentVariable(name);
        var root = string.IsNullOrWhiteSpace(value)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), fallback)
            : value;
        return Path.GetFullPath(root);
    }

    internal static string? ExistingFile(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        try
        {
            var path = Path.GetFullPath(LibraryText.ExpandPath(value));
            return File.Exists(path) ? path : null;
        }
        catch (Exception exception) when (exception is
            ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    internal static string? ExistingDirectory(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        try
        {
            var path = Path.GetFullPath(LibraryText.ExpandPath(value));
            return Directory.Exists(path) ? path : null;
        }
        catch (Exception exception) when (exception is
            ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    internal static string[] RequiredRoots(
        string? configured,
        Func<IEnumerable<string?>> defaults,
        string missingDefault,
        Func<string, string> missingConfigured)
    {
        IEnumerable<string?> candidates = configured is not null
            ? [ExistingDirectory(configured)]
            : defaults();
        var existing = candidates
            .Where(root => root is not null)
            .Cast<string>()
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (existing.Length == 0)
        {
            throw new LibraryImportException(
                LocalGameErrors.ImportSourceMissing,
                configured is null ? missingDefault : missingConfigured(configured));
        }

        return existing;
    }

    internal static string XdgRoot(
        string? configured,
        string variable,
        string fallback,
        string child)
    {
        var path = configured is null
            ? Xdg(variable, fallback) + "/" + child
            : LibraryText.ExpandPath(configured);
        return Path.GetFullPath(path);
    }

    internal static string? Program(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        try
        {
            return LibraryText.NormalizeProgram(value.Trim());
        }
        catch (Exception exception) when (exception is
            ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    internal static string? DirectoryPath(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        try
        {
            return Path.GetFullPath(LibraryText.ExpandPath(value.Trim()));
        }
        catch (Exception exception) when (exception is
            ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    internal static string Slug(string? value, string fallback = "game")
    {
        var raw = string.IsNullOrWhiteSpace(value) ? fallback : value.Trim().ToLowerInvariant();
        var slug = new string(raw
            .Select(character => char.IsAsciiLetterOrDigit(character)
                || character is '.' or '_' or '-'
                ? character
                : '-')
            .ToArray()).Trim('-');
        return slug.Length == 0 ? fallback : slug;
    }

    internal static string UniqueId(string baseId, HashSet<string> used)
    {
        var id = baseId.Length > 58 ? baseId[..58].TrimEnd('-') : baseId;
        var unique = id;
        var suffix = 2;
        while (!used.Add(unique))
            unique = $"{id}-{suffix++}";
        return unique;
    }

    internal static IReadOnlyDictionary<string, object?>? Map(object? value) =>
        value as IReadOnlyDictionary<string, object?>;

    internal static IReadOnlyList<object?>? List(object? value) =>
        value as IReadOnlyList<object?>;

    internal static object? Value(IReadOnlyDictionary<string, object?>? map, string key)
    {
        if (map is null)
            return null;
        if (map.TryGetValue(key, out var exact))
            return exact;
        foreach (var pair in map)
        {
            if (pair.Key.Equals(key, StringComparison.OrdinalIgnoreCase))
                return pair.Value;
        }

        return null;
    }

    internal static string? Text(IReadOnlyDictionary<string, object?>? map, params string[] keys)
    {
        foreach (var key in keys)
        {
            var value = Value(map, key);
            if (value is string text && !string.IsNullOrWhiteSpace(text))
                return text.Trim();
        }

        return null;
    }

    internal static bool? Bool(IReadOnlyDictionary<string, object?>? map, params string[] keys)
    {
        foreach (var key in keys)
        {
            var value = Value(map, key) switch
            {
                bool boolean => boolean,
                string text when bool.TryParse(text, out var parsed) => parsed,
                long number => number != 0,
                int number => number != 0,
                _ => (bool?)null,
            };
            if (value is not null)
                return value;
        }

        return null;
    }

    internal static long? Long(IReadOnlyDictionary<string, object?>? map, params string[] keys)
    {
        foreach (var key in keys)
        {
            var value = Value(map, key) switch
            {
                long number => number,
                int number => number,
                string text when long.TryParse(
                    text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) =>
                    parsed,
                _ => (long?)null,
            };
            if (value is not null)
                return value;
        }

        return null;
    }

    internal static IReadOnlyList<string>? Strings(IReadOnlyDictionary<string, object?>? map,
        string key)
    {
        var value = Value(map, key);
        if (value is string text)
        {
            var list = LibraryText.List(text);
            return list.Count == 0 ? null : list;
        }

        if (value is not IReadOnlyList<object?> items)
            return null;
        var values = items
            .OfType<string>()
            .Select(item => item.Trim())
            .Where(item => item.Length > 0)
            .ToArray();
        return values.Length == 0 ? null : values;
    }

    internal static IReadOnlyDictionary<string, string>? StringMap(
        IReadOnlyDictionary<string, object?>? map,
        string key)
    {
        var value = Map(Value(map, key));
        if (value is null)
            return null;
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in value)
        {
            if (pair.Value is string text)
                result[pair.Key] = text;
        }

        return result.Count == 0 ? null : result;
    }

    internal static string? FindNamedFile(
        string directory,
        string name,
        params string[] extensions)
    {
        if (!Directory.Exists(directory))
            return null;
        foreach (var extension in extensions)
        {
            var path = Path.Combine(directory, name + extension);
            if (File.Exists(path))
                return path;
        }

        return null;
    }

    internal static LocalGameArtwork Artwork(string directory)
    {
        string? Find(string role) =>
            FindNamedFile(directory, role, ".jpg", ".png", ".jpeg", ".webp");
        return new LocalGameArtwork(
            Logo: Find("logo"),
            Cover: Find("cover"),
            Banner: Find("banner"),
            Hero: Find("hero"),
            Icon: Find("icon"));
    }

    internal static LibraryImportCandidate Unreadable(string id, string name, string detail) =>
        new(new LocalGame(id, name, Profiles: []), detail);

    internal static void ScanFiles(
        Func<IEnumerable<string>> files,
        List<LibraryImportCandidate> candidates,
        Action<string> read,
        Func<Exception, LibraryImportCandidate> scanFailure,
        Func<string, Exception, LibraryImportCandidate> fileFailure,
        Func<Exception, bool>? handled = null) =>
        ScanFiles(
            files,
            candidates,
            path =>
            {
                read(path);
                return true;
            },
            _ => { },
            scanFailure,
            fileFailure,
            handled);

    internal static void ScanFiles<T>(
        Func<IEnumerable<string>> files,
        List<LibraryImportCandidate> candidates,
        Func<string, T> read,
        Action<T> process,
        Func<Exception, LibraryImportCandidate> scanFailure,
        Func<string, Exception, LibraryImportCandidate> fileFailure,
        Func<Exception, bool>? handled = null)
    {
        string[] paths;
        try
        {
            paths = files().ToArray();
        }
        catch (Exception exception) when (exception is
            IOException or UnauthorizedAccessException)
        {
            candidates.Add(scanFailure(exception));
            return;
        }

        foreach (var path in paths)
        {
            T value;
            try
            {
                value = read(path);
            }
            catch (Exception exception) when (
                handled is null ? IsReadFailure(exception) : handled(exception))
            {
                candidates.Add(fileFailure(path, exception));
                continue;
            }

            process(value);
        }
    }

    internal static void ReadOrCorrupt(
        string path,
        List<LibraryImportCandidate> candidates,
        Action read,
        Func<string, Exception, LibraryImportCandidate> failure,
        Func<Exception, bool>? handled = null)
    {
        try
        {
            read();
        }
        catch (Exception exception) when (
            handled is null ? IsReadFailure(exception) : handled(exception))
        {
            candidates.Add(failure(path, exception));
        }
    }

    private static bool IsReadFailure(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or JsonException;

    internal static DateTimeOffset? Date(object? value)
    {
        if (value is null)
            return null;
        if (value is long number)
            return Unix(number);
        if (value is int integer)
            return Unix(integer);
        if (value is string text)
        {
            if (long.TryParse(
                text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            {
                return Unix(parsed);
            }

            if (DateTimeOffset.TryParse(
                text, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var date))
            {
                return date;
            }
        }

        return null;
    }

    internal static DateTimeOffset? Unix(long value) =>
        value <= 0 ? null : DateTimeOffset.FromUnixTimeSeconds(value);

    internal static string? FirstText(params string?[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim();

    internal static string? MapWindowsPath(string? prefix, string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || string.IsNullOrWhiteSpace(prefix))
            return null;
        var text = value.Trim();
        if (text.Length >= 2 && char.IsAsciiLetter(text[0]) && text[1] == ':')
        {
            var drive = char.ToLowerInvariant(text[0]);
            var rest = text[2..].TrimStart('\\', '/');
            return Path.Combine(prefix, "drive_" + drive, rest.Replace('\\', '/'));
        }

        return null;
    }

    internal static string? ResolveRelative(string baseDirectory, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        if (value.StartsWith('~'))
            return PathText(LibraryText.ExpandPath(value));
        if (Path.IsPathRooted(value))
            return PathText(value);
        return PathText(Path.Combine(baseDirectory, value));
    }

    private static string? PathText(string value)
    {
        try
        {
            return Path.GetFullPath(value);
        }
        catch (Exception exception) when (exception is
            ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    internal static class Json
    {
        internal static bool TryProperty(
            JsonElement element,
            out JsonElement value,
            string name)
        {
            if (element.TryGetProperty(name, out value))
                return true;
            foreach (var property in element.EnumerateObject())
            {
                if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }

            value = default;
            return false;
        }

        internal static JsonElement? Property(JsonElement? parent, params string[] names)
        {
            if (parent is not { ValueKind: JsonValueKind.Object } value)
                return null;
            foreach (var name in names)
            {
                if (TryProperty(value, out var child, name))
                    return child;
            }

            return null;
        }

        internal static JsonElement? Object(JsonElement? parent, params string[] names)
        {
            if (parent is not { ValueKind: JsonValueKind.Object } value)
                return null;
            foreach (var name in names)
            {
                if (TryProperty(value, out var child, name)
                    && child.ValueKind == JsonValueKind.Object)
                {
                    return child;
                }
            }

            return null;
        }

        internal static string? Text(JsonElement? parent, params string[] names)
        {
            if (parent is not { ValueKind: JsonValueKind.Object } value)
                return null;
            foreach (var name in names)
            {
                if (!TryProperty(value, out var child, name))
                    continue;
                return child.ValueKind switch
                {
                    JsonValueKind.String => child.GetString(),
                    JsonValueKind.Number => child.GetRawText(),
                    _ => null,
                };
            }

            return null;
        }

        internal static string? String(JsonElement? parent, params string[] names)
        {
            if (parent is not { ValueKind: JsonValueKind.Object } value)
                return null;
            foreach (var name in names)
            {
                if (!TryProperty(value, out var child, name))
                    continue;
                return child.ValueKind == JsonValueKind.String ? child.GetString() : null;
            }

            return null;
        }

        internal static bool? Bool(JsonElement? parent, params string[] names)
        {
            if (parent is not { ValueKind: JsonValueKind.Object } value)
                return null;
            foreach (var name in names)
            {
                if (!TryProperty(value, out var child, name))
                    continue;
                return child.ValueKind switch
                {
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    JsonValueKind.Number => child.GetInt32() != 0,
                    JsonValueKind.String when bool.TryParse(child.GetString(), out var parsed) =>
                        parsed,
                    _ => null,
                };
            }

            return null;
        }
    }
}
