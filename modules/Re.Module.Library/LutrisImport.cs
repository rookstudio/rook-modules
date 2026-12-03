using System.Globalization;
using Microsoft.Data.Sqlite;
using Re.Module.Sdk;

namespace Re.Module.Library;

/// <summary>One recipe found in another launcher before it is written to the local library.</summary>
internal sealed record LibraryImportCandidate(LocalGame Game, string? Detail);

/// <summary>An import source that cannot be read, with a stable command error code.</summary>
internal sealed class LibraryImportException(string code, string message) : Exception(message)
{
    internal string Code { get; } = code;
}

/// <summary>Reads Lutris's local pga.db and per-game YAML without modifying either. Lutris owns
/// its database and runner configuration; the importer only copies the fields the local runner
/// understands and reports recipes it cannot represent.</summary>
internal static class LutrisImport
{
    internal const string Source = "lutris";

    internal static IReadOnlyList<LibraryImportCandidate> Discover(ModuleOptions options)
    {
        var dataRoot = Setting(options, "RL_LUTRIS_DATA")
            ?? Path.Combine(Xdg("XDG_DATA_HOME", ".local/share"), "lutris");
        var configRoot = Setting(options, "RL_LUTRIS_CONFIG")
            ?? Path.Combine(Xdg("XDG_CONFIG_HOME", ".config"), "lutris");
        var database = Path.Combine(dataRoot, "pga.db");
        if (!File.Exists(database))
        {
            throw new LibraryImportException(
                LocalGameErrors.ImportSourceMissing,
                $"Lutris database not found at {database}. Start Lutris once or set RL_LUTRIS_DATA.");
        }

        IReadOnlyList<LutrisRow> rows;
        try
        {
            rows = ReadRows(database);
        }
        catch (Exception exception) when (exception is SqliteException or IOException)
        {
            throw new LibraryImportException(
                LocalGameErrors.ImportFailed, $"Could not read {database}: {exception.Message}");
        }

        var candidates = new List<LibraryImportCandidate>(rows.Count);
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var config = ReadConfig(ConfigPath(row, configRoot, dataRoot));
            var executable = config.Exe ?? row.Executable;
            if (string.IsNullOrWhiteSpace(executable))
            {
                candidates.Add(Skipped(row, "Lutris has no executable for this game."));
                continue;
            }

            var runner = MapRunner(row.Runner);
            if (runner is null)
            {
                candidates.Add(Skipped(
                    row, $"Lutris runner '{row.Runner ?? "unknown"}' needs the Steam client."));
                continue;
            }

            var id = UniqueId(row, used);
            var name = string.IsNullOrWhiteSpace(row.Name) ? id : row.Name.Trim();
            var environment = config.Environment.Count == 0 ? null : config.Environment;
            var profile = new LocalLaunchProfile(
                "default",
                "Default",
                LibraryText.NormalizeProgram(executable),
                runner,
                null,
                NormalizeDirectory(config.WorkingDirectory ?? row.Directory),
                NormalizeDirectory(config.Prefix),
                Trimmed(config.Arguments),
                environment,
                IsDefault: true,
                RunnerKind: KindOf(runner));
            var game = new LocalGame(
                id,
                name,
                Metadata: new LocalGameMetadata(
                    Source: Source,
                    SourceId: row.Id.ToString(CultureInfo.InvariantCulture)),
                Artwork: new LocalGameArtwork(
                    Logo: NormalizeLogo(config.Icon) ?? FindIcon(row.Slug, dataRoot)),
                Profiles: [profile],
                AddedAt: DateTimeOffset.UtcNow);
            candidates.Add(new LibraryImportCandidate(
                game, $"Lutris runner: {runner}; arguments and environment copied when present."));
        }

        return candidates;
    }

    private static IReadOnlyList<LutrisRow> ReadRows(string path)
    {
        var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = SqliteOpenMode.ReadOnly,
            }.ToString());
        using (connection)
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText =
                "SELECT id, name, slug, runner, executable, directory, configpath, installed "
                + "FROM games";
            using var reader = command.ExecuteReader();
            var rows = new List<LutrisRow>();
            while (reader.Read())
            {
                if (reader.IsDBNull(7) || reader.GetInt64(7) == 0)
                    continue;
                rows.Add(new LutrisRow(
                    reader.GetInt64(0),
                    Text(reader, 1),
                    Text(reader, 2),
                    Text(reader, 3),
                    Text(reader, 4),
                    Text(reader, 5),
                    Text(reader, 6)));
            }

            return rows;
        }
    }

    private static LutrisConfig ReadConfig(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return new LutrisConfig();
        try
        {
            return LutrisConfig.Read(path);
        }
        catch (Exception exception) when (exception is
            IOException or UnauthorizedAccessException or FormatException)
        {
            return new LutrisConfig();
        }
    }

    private static string? ConfigPath(LutrisRow row, string configRoot, string dataRoot)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(row.ConfigPath))
        {
            var configured = LibraryText.ExpandPath(row.ConfigPath);
            if (Path.IsPathRooted(configured))
            {
                candidates.Add(configured);
            }
            else
            {
                var name = configured.EndsWith(".yml", StringComparison.OrdinalIgnoreCase)
                    ? configured
                    : configured + ".yml";
                foreach (var root in new[] { configRoot, dataRoot }.Distinct(StringComparer.Ordinal))
                    candidates.Add(Path.Combine(root, "games", name));
            }
        }

        foreach (var candidate in candidates)
        {
            if (File.Exists(candidate))
                return candidate;
        }

        // Lutris has used both ~/.config/lutris/games and ~/.local/share/lutris/games over time,
        // and an older database may omit configpath. Fall back to the stable slug/id stem.
        var stem = string.IsNullOrWhiteSpace(row.Slug)
            ? row.Id.ToString(CultureInfo.InvariantCulture)
            : row.Slug;
        foreach (var root in new[] { configRoot, dataRoot }.Distinct(StringComparer.Ordinal))
        {
            var directory = Path.Combine(root, "games");
            if (!Directory.Exists(directory))
                continue;
            try
            {
                var found = Directory.EnumerateFiles(directory, "*.yml")
                    .Where(file => Path.GetFileName(file).StartsWith(
                        stem + "-", StringComparison.OrdinalIgnoreCase)
                        || Path.GetFileNameWithoutExtension(file).Equals(
                            stem, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(file => file, StringComparer.Ordinal)
                    .FirstOrDefault();
                if (found is not null)
                    return found;
            }
            catch (Exception exception) when (exception is
                IOException or UnauthorizedAccessException)
            {
                // Try the other Lutris root.
            }
        }

        return null;
    }

    private static string? FindIcon(string? slug, string dataRoot)
    {
        if (string.IsNullOrWhiteSpace(slug))
            return null;
        var name = "lutris_" + slug + ".png";
        var iconRoots = new[]
        {
            Path.Combine(Path.GetDirectoryName(dataRoot) ?? dataRoot, "icons", "hicolor"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".local", "share", "icons", "hicolor"),
        };
        foreach (var root in iconRoots.Distinct(StringComparer.Ordinal))
        {
            if (!Directory.Exists(root))
                continue;
            try
            {
                var found = Directory.EnumerateFiles(
                    root, name, SearchOption.AllDirectories).FirstOrDefault();
                if (found is not null)
                    return Path.GetFullPath(found);
            }
            catch (Exception exception) when (exception is
                IOException or UnauthorizedAccessException)
            {
                // Icon discovery is optional; the launcher falls back to block letters.
            }
        }

        return null;
    }

    private static string UniqueId(LutrisRow row, HashSet<string> used)
    {
        var raw = string.IsNullOrWhiteSpace(row.Slug)
            ? $"game-{row.Id.ToString(CultureInfo.InvariantCulture)}"
            : row.Slug;
        var slug = new string(raw.ToLowerInvariant()
            .Select(character => char.IsAsciiLetterOrDigit(character)
                || character is '.' or '_' or '-'
                ? character
                : '-')
            .ToArray()).Trim('-');
        if (slug.Length == 0)
            slug = "game";
        var baseId = "lutris-" + slug;
        if (baseId.Length > 58)
            baseId = baseId[..58].TrimEnd('-');
        var id = baseId;
        var suffix = 2;
        while (!used.Add(id))
            id = $"{baseId}-{suffix++}";
        return id;
    }

    private static string KindOf(string runner) => runner switch
    {
        LibraryRunner.Native => LibraryRunnerKinds.Native,
        "wine" => LibraryRunnerKinds.Wine,
        "retroarch" or "dosbox" or "scummvm" or "pcsx2" or "dolphin" =>
            LibraryRunnerKinds.Emulator,
        _ => LibraryRunnerKinds.Custom,
    };

    private static string? MapRunner(string? runner)
    {
        if (string.IsNullOrWhiteSpace(runner))
            return LibraryRunner.Native;
        var value = runner.Trim();
        return value.ToLowerInvariant() switch
        {
            "linux" or "native" => LibraryRunner.Native,
            "wine" => "wine",
            "retroarch" => "retroarch",
            "dosbox" => "dosbox",
            "scummvm" => "scummvm",
            "pcsx2" => "pcsx2",
            "dolphin" => "dolphin",
            _ => value.Equals("steam", StringComparison.OrdinalIgnoreCase) ? null : value,
        };
    }

    private static LibraryImportCandidate Skipped(LutrisRow row, string detail) =>
        new(
            new LocalGame(
                $"lutris-{row.Id.ToString(CultureInfo.InvariantCulture)}",
                string.IsNullOrWhiteSpace(row.Name) ? $"Lutris {row.Id}" : row.Name,
                Profiles: []),
            detail);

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

    private static string? Trimmed(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? Text(SqliteDataReader reader, int index) =>
        reader.IsDBNull(index) ? null : reader.GetString(index);

    private static string Xdg(string name, string fallback)
    {
        var value = Environment.GetEnvironmentVariable(name);
        var root = string.IsNullOrWhiteSpace(value)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), fallback)
            : value;
        return root;
    }

    private static string? Setting(ModuleOptions options, string name) =>
        options.Setting(name) is { Length: > 0 } value ? value : null;

    private sealed record LutrisRow(
        long Id,
        string? Name,
        string? Slug,
        string? Runner,
        string? Executable,
        string? Directory,
        string? ConfigPath);

    private sealed class LutrisConfig
    {
        public string? Exe { get; private init; }

        public string? Arguments { get; private init; }

        public string? WorkingDirectory { get; private init; }

        public string? Prefix { get; private init; }

        public string? Icon { get; private init; }

        public Dictionary<string, string> Environment { get; private init; } =
            new(StringComparer.Ordinal);

        public static LutrisConfig Read(string path)
        {
            string? exe = null;
            string? arguments = null;
            string? workingDirectory = null;
            string? prefix = null;
            string? icon = null;
            var environment = new Dictionary<string, string>(StringComparer.Ordinal);
            var section = string.Empty;
            var directIndent = -1;
            var inEnvironment = false;
            var environmentIndent = -1;
            foreach (var raw in File.ReadLines(path))
            {
                if (string.IsNullOrWhiteSpace(raw))
                    continue;
                var trimmed = raw.Trim();
                if (trimmed.StartsWith('#'))
                    continue;
                var indent = raw.Length - raw.TrimStart().Length;
                if (indent == 0)
                {
                    section = KeyOf(trimmed) ?? string.Empty;
                    directIndent = -1;
                    inEnvironment = false;
                    continue;
                }

                if (!section.Equals("game", StringComparison.OrdinalIgnoreCase)
                    && !section.Equals("system", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (inEnvironment)
                {
                    if (indent > environmentIndent)
                    {
                        var (key, value) = Split(trimmed);
                        if (key is not null)
                            environment[key] = Scalar(value ?? string.Empty);
                        continue;
                    }

                    inEnvironment = false;
                }

                if (directIndent < 0)
                    directIndent = indent;
                if (indent != directIndent)
                    continue;

                var (name, rawValue) = Split(trimmed);
                if (name is null)
                    continue;
                var keyName = name.ToLowerInvariant();
                if (keyName == "env" && string.IsNullOrEmpty(rawValue))
                {
                    inEnvironment = true;
                    environmentIndent = indent;
                    continue;
                }

                if (!section.Equals("game", StringComparison.OrdinalIgnoreCase))
                    continue;

                switch (keyName)
                {
                    case "exe":
                        exe = Scalar(rawValue ?? string.Empty);
                        break;
                    case "main_file":
                        exe ??= Scalar(rawValue ?? string.Empty);
                        break;
                    case "args":
                        arguments = Scalar(rawValue ?? string.Empty);
                        break;
                    case "working_dir":
                        workingDirectory = Scalar(rawValue ?? string.Empty);
                        break;
                    case "prefix":
                        prefix = Scalar(rawValue ?? string.Empty);
                        break;
                    case "icon":
                        icon = Scalar(rawValue ?? string.Empty);
                        break;
                }
            }

            return new LutrisConfig
            {
                Exe = Blank(exe),
                Arguments = Blank(arguments),
                WorkingDirectory = Blank(workingDirectory),
                Prefix = Blank(prefix),
                Icon = Blank(icon),
                Environment = environment,
            };
        }

        private static string? KeyOf(string line)
        {
            var index = line.IndexOf(':');
            return index <= 0 ? null : line[..index].Trim();
        }

        private static (string? Key, string? Value) Split(string line)
        {
            var index = line.IndexOf(':');
            if (index <= 0)
                return (null, null);
            return (line[..index].Trim(), line[(index + 1)..].Trim());
        }

        private static string Scalar(string value)
        {
            var text = value.Trim();
            if (text.Length >= 2 && text[0] == text[^1] && text[0] is '"' or '\'')
                text = text[1..^1];
            return text;
        }

        private static string? Blank(string? value) =>
            string.IsNullOrWhiteSpace(value) ? null : value;
    }
}
