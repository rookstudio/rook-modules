using System.Globalization;
using Microsoft.Data.Sqlite;
using Re.Module.Sdk;

namespace Re.Module.Library.Local;

/// <summary>Reads Lutris's local pga.db and per-game YAML without modifying either. Lutris owns
/// its database and runner configuration; the importer only copies the fields the local runner
/// understands and reports recipes it cannot represent.</summary>
internal static class LutrisImport
{
    internal const string Source = "lutris";

    internal static IReadOnlyList<LibraryImportCandidate> Discover(ModuleOptions options)
    {
        var configuredData = LibraryImportSupport.Setting(options, "RL_LUTRIS_DATA");
        var configuredConfig = LibraryImportSupport.Setting(options, "RL_LUTRIS_CONFIG");
        var dataRoot = Path.GetFullPath(configuredData is null
            ? LibraryImportSupport.Xdg("XDG_DATA_HOME", ".local/share") + "/lutris"
            : LibraryText.ExpandPath(configuredData));
        var configRoot = Path.GetFullPath(configuredConfig is null
            ? LibraryImportSupport.Xdg("XDG_CONFIG_HOME", ".config") + "/lutris"
            : LibraryText.ExpandPath(configuredConfig));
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
        var usedIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var config = ReadConfig(ConfigPath(row, configRoot, dataRoot));
            var executable = LibraryImportSupport.FirstText(config.Exe, row.Executable);
            if (string.IsNullOrWhiteSpace(executable))
            {
                candidates.Add(Skipped(row, "Lutris has no executable for this game."));
                continue;
            }

            var mappedRunner = MapRunner(row.Runner);
            if (mappedRunner is null)
            {
                candidates.Add(Skipped(
                    row, $"Lutris runner '{row.Runner ?? "unknown"}' needs the Steam client."));
                continue;
            }

            var profiles = BuildProfiles(row, config, mappedRunner, dataRoot);
            if (profiles.Count == 0)
            {
                candidates.Add(Skipped(row, "Lutris has no usable launch configuration."));
                continue;
            }

            var id = UniqueId(row, usedIds);
            var name = string.IsNullOrWhiteSpace(row.Name) ? id : row.Name.Trim();
            var artwork = new LocalGameArtwork(
                Logo: NormalizeLogo(config.Icon) ?? FindIcon(row.Slug, dataRoot),
                Cover: FindArtwork(dataRoot, row.Slug, "coverart", "covers"),
                Banner: FindArtwork(dataRoot, row.Slug, "banners"),
                Hero: FindArtwork(dataRoot, row.Slug, "heroes", "banners"),
                Icon: FindIcon(row.Slug, dataRoot));
            var game = new LocalGame(
                id,
                name,
                Metadata: new LocalGameMetadata(
                    config.Year,
                    config.Developer,
                    config.Publisher,
                    config.Platform,
                    config.Description,
                    config.Genres,
                    Source,
                    row.Id.ToString(CultureInfo.InvariantCulture)),
                Artwork: artwork,
                Profiles: profiles,
                Categories: config.Categories,
                Hidden: row.Hidden,
                AddedAt: row.InstalledAt ?? DateTimeOffset.UtcNow,
                LastLaunchedAt: row.LastPlayed,
                PlaytimeSeconds: row.Playtime,
                LaunchCount: 0);
            var profileWord = profiles.Count == 1 ? "1 launch profile" : $"{profiles.Count} launch profiles";
            candidates.Add(new LibraryImportCandidate(
                game,
                $"Lutris runner: {row.Runner ?? "native"}; {profileWord}; launch options copied."));
        }

        return candidates;
    }

    private static IReadOnlyList<LocalLaunchProfile> BuildProfiles(
        LutrisRow row,
        LutrisConfig config,
        string mappedRunner,
        string dataRoot)
    {
        var kind = KindOf(row.Runner ?? mappedRunner);
        var runner = kind == LibraryRunnerKinds.Wine
            ? WineCommand(config.WineVersion, dataRoot)
            : mappedRunner;
        var baseExecutable = LibraryImportSupport.FirstText(config.Exe, row.Executable);
        var profiles = new List<LocalLaunchProfile>();
        var used = new HashSet<string>(StringComparer.Ordinal);

        void Add(
            string id,
            string name,
            string executable,
            string? arguments,
            string? workingDirectory,
            string? prefix,
            bool isDefault)
        {
            profiles.Add(new LocalLaunchProfile(
                id,
                name,
                LibraryImportSupport.Program(executable) ?? executable,
                runner,
                null,
                LibraryImportSupport.DirectoryPath(workingDirectory),
                LibraryImportSupport.DirectoryPath(prefix),
                string.IsNullOrWhiteSpace(arguments) ? null : arguments.Trim(),
                config.Environment.Count == 0 ? null : config.Environment,
                isDefault,
                kind,
                kind == LibraryRunnerKinds.Wine ? config.WineArch ?? "win64" : null,
                kind == LibraryRunnerKinds.Wine ? config.WineOverrides : null,
                null,
                null));
        }

        if (!string.IsNullOrWhiteSpace(baseExecutable))
        {
            Add(
                UniqueProfileId("default", used),
                "Default",
                baseExecutable,
                config.Arguments,
                config.WorkingDirectory ?? row.Directory,
                config.Prefix,
                isDefault: true);
        }

        for (var index = 0; index < config.Launches.Count; index++)
        {
            var launch = config.Launches[index];
            var executable = LibraryImportSupport.FirstText(launch.Executable, baseExecutable);
            if (string.IsNullOrWhiteSpace(executable))
                continue;
            var id = UniqueProfileId($"launch-{index + 1}", used);
            var name = string.IsNullOrWhiteSpace(launch.Name)
                ? $"Launch {index + 1}"
                : launch.Name.Trim();
            Add(
                id,
                name,
                executable,
                launch.Arguments ?? config.Arguments,
                launch.WorkingDirectory ?? config.WorkingDirectory ?? row.Directory,
                launch.Prefix ?? config.Prefix,
                isDefault: profiles.Count == 0);
        }

        if (profiles.Count > 0 && profiles.All(profile => !profile.IsDefault))
            profiles[0] = profiles[0] with { IsDefault = true };
        return profiles;
    }

    private static string UniqueProfileId(string baseId, HashSet<string> used)
    {
        var id = baseId;
        var suffix = 2;
        while (!used.Add(id))
            id = $"{baseId}-{suffix++}";
        return id;
    }

    private static string WineCommand(string? version, string dataRoot)
    {
        if (string.IsNullOrWhiteSpace(version))
            return "wine";
        var root = Path.Combine(dataRoot, "runners", "wine", version.Trim());
        var candidate = Path.Combine(root, "bin", "wine");
        return File.Exists(candidate) ? Path.GetFullPath(candidate) : "wine";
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
            var columns = ColumnNames(connection);
            var fields = new List<string>
            {
                "id", "name", "slug", "runner", "executable", "directory", "configpath",
                "installed",
            };
            foreach (var optional in new[]
            {
                "playtime", "lastplayed", "installed_at", "hidden",
            })
            {
                if (columns.Contains(optional))
                    fields.Add(optional);
            }

            using var command = connection.CreateCommand();
            command.CommandText = "SELECT " + string.Join(", ", fields) + " FROM games";
            using var reader = command.ExecuteReader();
            var indexes = fields
                .Select((field, index) => (field, index))
                .ToDictionary(pair => pair.field, pair => pair.index, StringComparer.Ordinal);
            var rows = new List<LutrisRow>();
            while (reader.Read())
            {
                if (ReadLong(reader, indexes, "installed") is not long installed || installed == 0)
                    continue;
                rows.Add(new LutrisRow(
                    ReadLong(reader, indexes, "id") ?? 0,
                    ReadText(reader, indexes, "name"),
                    ReadText(reader, indexes, "slug"),
                    ReadText(reader, indexes, "runner"),
                    ReadText(reader, indexes, "executable"),
                    ReadText(reader, indexes, "directory"),
                    ReadText(reader, indexes, "configpath"),
                    ReadLong(reader, indexes, "playtime") ?? 0,
                    ReadDate(reader, indexes, "lastplayed"),
                    ReadDate(reader, indexes, "installed_at"),
                    ReadLong(reader, indexes, "hidden") is long hidden && hidden != 0));
            }

            return rows;
        }
    }

    private static HashSet<string> ColumnNames(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA table_info(games)";
        using var reader = command.ExecuteReader();
        var columns = new HashSet<string>(StringComparer.Ordinal);
        while (reader.Read())
            columns.Add(reader.GetString(1));
        return columns;
    }

    private static string? ReadText(
        SqliteDataReader reader,
        IReadOnlyDictionary<string, int> indexes,
        string field)
    {
        if (!indexes.TryGetValue(field, out var index) || reader.IsDBNull(index))
            return null;
        return reader.GetValue(index) switch
        {
            string text => text,
            long number => number.ToString(CultureInfo.InvariantCulture),
            _ => null,
        };
    }

    private static long? ReadLong(
        SqliteDataReader reader,
        IReadOnlyDictionary<string, int> indexes,
        string field)
    {
        if (!indexes.TryGetValue(field, out var index) || reader.IsDBNull(index))
            return null;
        return reader.GetValue(index) switch
        {
            long number => number,
            int number => number,
            string text when long.TryParse(
                text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) => number,
            _ => null,
        };
    }

    private static DateTimeOffset? ReadDate(
        SqliteDataReader reader,
        IReadOnlyDictionary<string, int> indexes,
        string field)
    {
        if (!indexes.TryGetValue(field, out var index) || reader.IsDBNull(index))
            return null;
        return LibraryImportSupport.Date(reader.GetValue(index));
    }

    private static LutrisConfig ReadConfig(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return new LutrisConfig();
        try
        {
            return LutrisConfig.Read(File.ReadAllText(path));
        }
        catch (Exception exception) when (exception is
            IOException or UnauthorizedAccessException or FormatException
            or ArgumentException or InstallerException)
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

    private static string? FindArtwork(string dataRoot, string? slug, params string[] directories)
    {
        if (string.IsNullOrWhiteSpace(slug))
            return null;
        foreach (var directory in directories)
        {
            var found = LibraryImportSupport.FindNamedFile(
                Path.Combine(dataRoot, directory), slug, ".jpg", ".png", ".jpeg", ".webp");
            if (found is not null)
                return found;
        }

        return null;
    }

    private static string UniqueId(LutrisRow row, HashSet<string> used)
    {
        var raw = string.IsNullOrWhiteSpace(row.Slug)
            ? $"game-{row.Id.ToString(CultureInfo.InvariantCulture)}"
            : row.Slug;
        return LibraryImportSupport.UniqueId("lutris-" + LibraryImportSupport.Slug(raw), used);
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

    private static string? NormalizeLogo(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var path = Path.GetFullPath(LibraryText.ExpandPath(value));
        return File.Exists(path) ? path : null;
    }

    private sealed record LutrisRow(
        long Id,
        string? Name,
        string? Slug,
        string? Runner,
        string? Executable,
        string? Directory,
        string? ConfigPath,
        long Playtime,
        DateTimeOffset? LastPlayed,
        DateTimeOffset? InstalledAt,
        bool Hidden);

    private sealed record LutrisLaunch(
        string? Name,
        string? Executable,
        string? Arguments,
        string? WorkingDirectory,
        string? Prefix);

    private sealed class LutrisConfig
    {
        public string? Exe { get; init; }

        public string? Arguments { get; init; }

        public string? WorkingDirectory { get; init; }

        public string? Prefix { get; init; }

        public string? Icon { get; init; }

        public string? Description { get; init; }

        public int? Year { get; init; }

        public string? Developer { get; init; }

        public string? Publisher { get; init; }

        public string? Platform { get; init; }

        public IReadOnlyList<string> Categories { get; init; } = [];

        public IReadOnlyList<string> Genres { get; init; } = [];

        public IReadOnlyList<LutrisLaunch> Launches { get; init; } = [];

        public Dictionary<string, string> Environment { get; init; } =
            new(StringComparer.Ordinal);

        public string? WineArch { get; init; }

        public string? WineVersion { get; init; }

        public IReadOnlyDictionary<string, string> WineOverrides { get; init; } =
            new Dictionary<string, string>(StringComparer.Ordinal);

        public static LutrisConfig Read(string text)
        {
            var root = LibraryImportSupport.Map(YamlSubset.Parse(text));
            var game = LibraryImportSupport.Map(LibraryImportSupport.Value(root, "game"));
            var system = LibraryImportSupport.Map(LibraryImportSupport.Value(root, "system"));
            var wine = LibraryImportSupport.Map(LibraryImportSupport.Value(root, "wine"));
            var environment = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var pair in LibraryImportSupport.StringMap(system, "env")
                ?? new Dictionary<string, string>(StringComparer.Ordinal))
            {
                environment[pair.Key] = pair.Value;
            }

            foreach (var pair in LibraryImportSupport.StringMap(game, "env")
                ?? new Dictionary<string, string>(StringComparer.Ordinal))
            {
                environment[pair.Key] = pair.Value;
            }

            var launches = new List<LutrisLaunch>();
            foreach (var item in LibraryImportSupport.List(
                LibraryImportSupport.Value(game, "launch_configs")) ?? [])
            {
                var launch = LibraryImportSupport.Map(item);
                if (launch is null)
                    continue;
                launches.Add(new LutrisLaunch(
                    LibraryImportSupport.Text(launch, "name"),
                    LibraryImportSupport.Text(launch, "exe")
                        ?? LibraryImportSupport.Text(launch, "executable"),
                    LibraryImportSupport.Text(launch, "args"),
                    LibraryImportSupport.Text(launch, "working_dir"),
                    LibraryImportSupport.Text(launch, "prefix")));
            }

            return new LutrisConfig
            {
                Exe = LibraryImportSupport.Text(game, "exe")
                    ?? LibraryImportSupport.Text(game, "main_file"),
                Arguments = LibraryImportSupport.Text(game, "args"),
                WorkingDirectory = LibraryImportSupport.Text(game, "working_dir"),
                Prefix = LibraryImportSupport.Text(game, "prefix")
                    ?? LibraryImportSupport.Text(system, "prefix"),
                Icon = LibraryImportSupport.Text(game, "icon"),
                Description = LibraryImportSupport.Text(game, "description"),
                Year = (int?)LibraryImportSupport.Long(game, "year"),
                Developer = LibraryImportSupport.Text(game, "developer"),
                Publisher = LibraryImportSupport.Text(game, "publisher"),
                Platform = LibraryImportSupport.Text(game, "platform"),
                Categories = LibraryImportSupport.Strings(game, "categories") ?? [],
                Genres = LibraryImportSupport.Strings(game, "genres") ?? [],
                Launches = launches,
                Environment = environment,
                WineArch = NormalizeArch(LibraryImportSupport.Text(wine, "arch")),
                WineVersion = LibraryImportSupport.Text(wine, "version"),
                WineOverrides = LibraryImportSupport.StringMap(wine, "overrides") ?? new Dictionary<string, string>(StringComparer.Ordinal),
            };
        }

        private static string? NormalizeArch(string? value) =>
            value is "win32" or "win64" ? value : null;
    }
}
