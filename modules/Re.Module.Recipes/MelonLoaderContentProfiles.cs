using System.Text;
using System.Text.Json;
using Re.GameFamilies.BepInEx;
using Re.GameKit;

namespace Re.Module.Recipes;

/// <summary>Owns recursive MelonLoader profiles. A profile is <c>Mods/</c> plus <c>UserData/</c>
/// under the launcher data root; activating one links both directories into the game directory.
/// The loader files themselves stay beside the game executable and are never part of a profile.</summary>
internal sealed class MelonLoaderContentProfiles : IRecipeProfiles
{
    private static readonly string[] ContentDirectories = ["Mods", "UserData"];

    private readonly BepInExLayout _layout;
    private readonly IBepInExProfileWriter _writer;
    private readonly IProfileLinker _linker;
    private readonly Func<bool> _isGameRunning;

    public MelonLoaderContentProfiles(
        BepInExLayout layout,
        IBepInExProfileWriter writer,
        IProfileLinker? linker = null,
        Func<bool>? isGameRunning = null)
    {
        _layout = layout ?? throw new ArgumentNullException(nameof(layout));
        _writer = writer ?? throw new ArgumentNullException(nameof(writer));
        _linker = linker ?? new ProfileLinker();
        _isGameRunning = isGameRunning ?? (static () => false);
    }

    public string? ActiveName
    {
        get
        {
            if (!File.Exists(_layout.ActiveProfileFile))
                return null;
            var name = File.ReadAllText(_layout.ActiveProfileFile).Trim();
            return string.IsNullOrWhiteSpace(name) ? null : name;
        }
    }

    public IReadOnlyList<BepInExProfileSummary> List()
    {
        var active = ActiveName;
        var summaries = new List<BepInExProfileSummary>();
        if (!Directory.Exists(_layout.ProfilesRoot))
            return summaries;
        foreach (var directory in Directory.EnumerateDirectories(_layout.ProfilesRoot)
                     .OrderBy(path => path, StringComparer.Ordinal))
        {
            var name = Path.GetFileName(directory);
            if (!IsValidName(name) || !File.Exists(_layout.ProfileFile(name)))
                continue;
            var document = TryRead(name);
            summaries.Add(new BepInExProfileSummary(
                name,
                string.Equals(name, active, StringComparison.Ordinal),
                document?.Packages.Count ?? 0,
                document?.Packages.Count(package => package.Enabled) ?? 0,
                _layout.ProfileRoot(name)));
        }
        return summaries;
    }

    public string EnsureDefaultActive()
    {
        Directory.CreateDirectory(_layout.ProfilesRoot);
        var names = List().Select(profile => profile.Name).ToArray();
        var active = ActiveName;
        if (active is null || !Directory.Exists(_layout.ProfileRoot(active)))
        {
            if (names.Length == 0)
                Create(BepInExProfileNames.DefaultName);
            active = names.FirstOrDefault(name => string.Equals(
                    name,
                    BepInExProfileNames.DefaultName,
                    StringComparison.Ordinal))
                ?? names.FirstOrDefault()
                ?? BepInExProfileNames.DefaultName;
            WriteActive(active);
        }
        return active;
    }

    public BepInExProfileResult EnsureActiveLinks()
    {
        var name = EnsureDefaultActive();
        if (_layout.GameDirectory is null)
        {
            var document = TryRead(name);
            return new BepInExProfileResult(
                new BepInExProfileSummary(
                    name,
                    true,
                    document?.Packages.Count ?? 0,
                    document?.Packages.Count(package => package.Enabled) ?? 0,
                    _layout.ProfileRoot(name)),
                null,
                [],
                []);
        }
        return Activate(name, adopt: false);
    }

    public BepInExProfileSummary Create(string name)
    {
        BepInExContentProfiles.ValidateName(name);
        var root = _layout.ProfileRoot(name);
        if (Directory.Exists(root))
        {
            throw new InvalidOperationException(
                $"Profile '{name}' already exists at {root}.");
        }
        EnsureProfileDirectoriesOnly(root);
        var document = new BepInExProfileDocument([]) { Name = name };
        Apply(new BepInExProfileChange(name, [ProfileDocument(name, document)], []));
        return new BepInExProfileSummary(name, false, 0, 0, root);
    }

    public BepInExProfileDocument Read(string name)
    {
        BepInExContentProfiles.ValidateName(name);
        var path = _layout.ProfileFile(name);
        if (!File.Exists(path))
            throw new FileNotFoundException($"Profile '{name}' does not exist.", path);
        var document = BepInExFiles.ReadJson<BepInExProfileDocument>(path)
            ?? throw new InvalidDataException($"Profile '{name}' is not readable JSON.");
        return document with { Name = name };
    }

    public BepInExProfileResult Activate(string name, bool adopt)
    {
        BepInExContentProfiles.ValidateName(name);
        if (_layout.GameDirectory is not { } game || !Directory.Exists(game))
        {
            throw new InvalidOperationException(
                "The game is not installed; there is no game directory to activate a profile in.");
        }
        if (_isGameRunning())
        {
            throw new InvalidOperationException(
                "The game is running. Close the game before switching profiles.");
        }
        if (!File.Exists(_layout.ProfileFile(name)))
            throw new FileNotFoundException($"Profile '{name}' does not exist.");
        EnsureProfileDirectories(name);
        var previous = ActiveName;
        var adopted = new List<string>();
        var warnings = new List<string>();
        foreach (var content in ContentDirectories)
            LinkContent(game, name, content, adopt, adopted, warnings);
        WriteActive(name);
        var document = TryRead(name);
        return new BepInExProfileResult(
            new BepInExProfileSummary(
                name,
                true,
                document?.Packages.Count ?? 0,
                document?.Packages.Count(package => package.Enabled) ?? 0,
                _layout.ProfileRoot(name)),
            previous,
            adopted,
            warnings);
    }

    public void Delete(string name)
    {
        BepInExContentProfiles.ValidateName(name);
        if (string.Equals(ActiveName, name, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Profile '{name}' is active. Switch to another profile before deleting it.");
        }
        var root = _layout.ProfileRoot(name);
        if (!Directory.Exists(root))
            throw new DirectoryNotFoundException($"Profile '{name}' does not exist.");
        Directory.Delete(root, recursive: true);
    }

    public BepInExRemoveResult Remove(IReadOnlyList<string> tokens, bool force)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        if (_isGameRunning())
        {
            throw new InvalidOperationException(
                "The game is running. Close the game before removing packages.");
        }
        var name = EnsureDefaultActive();
        var document = Read(name);
        var targets = tokens
            .Select(token => BepInExPackageMatcher.Match(document, token))
            .ToArray();
        var forced = new List<string>();
        var extra = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var target in targets)
        {
            foreach (var dependent in BepInExPackageMatcher.Dependents(
                         document,
                         target,
                         onlyEnabled: true))
            {
                if (targets.Any(candidate => string.Equals(
                        candidate.Key,
                        dependent.Key,
                        StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }
                if (!force)
                {
                    throw new InvalidOperationException(
                        $"'{dependent.Key}' depends on '{target.Key}' and is enabled. "
                        + "Re-run with --force to disable and remove the dependency.");
                }
                extra.Add(dependent.Key);
                forced.Add(dependent.Key);
            }
        }
        var removed = new List<string>();
        var kept = new List<string>();
        var warnings = new List<string>();
        var deletes = new List<string>();
        var root = _layout.ProfileRoot(name);
        foreach (var package in document.Packages.Where(package => targets.Any(target =>
                     string.Equals(target.Key, package.Key, StringComparison.OrdinalIgnoreCase))))
        {
            foreach (var file in package.Files)
            {
                var path = BepInExFiles.CombineChecked(root, file.Path);
                if (!File.Exists(path))
                    continue;
                if (IsLink(path))
                {
                    kept.Add(file.Path);
                    warnings.Add($"Kept link {file.Path} from {package.Key}.");
                    continue;
                }
                if (string.Equals(
                        BepInExFiles.Sha256(path),
                        file.Sha256,
                        StringComparison.Ordinal))
                {
                    deletes.Add(ProfileTarget(name, file.Path));
                }
                else
                {
                    kept.Add(file.Path);
                    warnings.Add($"Kept changed file {file.Path} from {package.Key}.");
                }
            }
            removed.Add(package.Key);
        }
        var updated = document with
        {
            Packages = document.Packages
                .Where(package => !targets.Any(target => string.Equals(
                    target.Key,
                    package.Key,
                    StringComparison.OrdinalIgnoreCase)))
                .Select(package => extra.Contains(package.Key)
                    ? package with { Enabled = false }
                    : package)
                .ToArray(),
        };
        Apply(new BepInExProfileChange(
            name,
            [ProfileDocument(name, updated)],
            deletes));
        DeleteEmptyDirectories(root);
        return new BepInExRemoveResult(removed, forced, kept, warnings);
    }

    public Task ApplyAsync(BepInExProfileChange change, CancellationToken ct) =>
        _writer.ApplyAsync(change, ct);

    private void LinkContent(
        string game,
        string name,
        string content,
        bool adopt,
        List<string> adopted,
        List<string> warnings)
    {
        var profileDirectory = Path.Combine(_layout.ProfileRoot(name), content);
        var target = Path.Combine(game, content);
        Directory.CreateDirectory(profileDirectory);
        if (_linker.IsLink(target))
        {
            var current = _linker.LinkTarget(target);
            if (current is not null
                && string.Equals(
                    Path.TrimEndingDirectorySeparator(current),
                    Path.TrimEndingDirectorySeparator(Path.GetFullPath(profileDirectory)),
                    StringComparison.Ordinal))
            {
                return;
            }
            _linker.RemoveLink(target);
        }
        else if (Directory.Exists(target))
        {
            var entries = Directory.EnumerateFileSystemEntries(target).Any();
            if (entries)
            {
                if (!adopt)
                {
                    throw new InvalidOperationException(
                        $"'{target}' already contains files this launcher does not manage. "
                        + "Re-run with --adopt to move them into the profile first.");
                }
                Adopt(target, profileDirectory, name, content, adopted, warnings);
            }
            if (Directory.Exists(target) && !Directory.EnumerateFileSystemEntries(target).Any())
                Directory.Delete(target);
        }
        else if (File.Exists(target))
        {
            throw new InvalidOperationException(
                $"'{target}' is a file, not a directory that can be linked.");
        }
        _linker.CreateLink(target, profileDirectory);
        var verified = _linker.LinkTarget(target);
        if (verified is null && !Directory.Exists(target))
        {
            throw new InvalidOperationException(
                $"Could not verify the link at '{target}'.");
        }
    }

    private void Adopt(
        string source,
        string destination,
        string profile,
        string content,
        List<string> adopted,
        List<string> warnings)
    {
        var backupRoot = Path.Combine(
            _layout.LauncherRoot,
            "backups",
            $"adopt-{profile}-{content}-{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}");
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, file);
            var target = Path.Combine(destination, relative);
            if (!File.Exists(target))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Move(file, target);
                adopted.Add($"{content}/{relative.Replace('\\', '/')}");
                continue;
            }
            var backup = Path.Combine(backupRoot, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
            File.Move(file, backup);
            warnings.Add(
                $"Kept existing {content}/{relative.Replace('\\', '/')}; the game copy is in "
                + $"{backup}.");
        }
        DeleteEmptyDirectories(source);
        if (Directory.Exists(source) && !Directory.EnumerateFileSystemEntries(source).Any())
            Directory.Delete(source);
    }

    private void EnsureProfileDirectories(string name)
    {
        EnsureProfileDirectoriesOnly(_layout.ProfileRoot(name));
        if (!File.Exists(_layout.ProfileFile(name)))
        {
            Apply(new BepInExProfileChange(
                name,
                [ProfileDocument(name, new BepInExProfileDocument([]) { Name = name })],
                []));
        }
    }

    private static void EnsureProfileDirectoriesOnly(string root)
    {
        foreach (var content in ContentDirectories)
            Directory.CreateDirectory(Path.Combine(root, content));
    }

    private BepInExProfileDocument? TryRead(string name)
    {
        try
        {
            return Read(name);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException
            or JsonException)
        {
            return null;
        }
    }

    private void WriteActive(string name)
    {
        Apply(new BepInExProfileChange(
            name,
            [new BepInExFileWrite(
                BepInExProfileChange.ActiveProfileTarget,
                Encoding.UTF8.GetBytes(name + Environment.NewLine))],
            []));
    }

    private void Apply(BepInExProfileChange change) =>
        Task.Run(() => _writer.ApplyAsync(change, CancellationToken.None))
            .GetAwaiter()
            .GetResult();

    private static BepInExFileWrite ProfileDocument(
        string name,
        BepInExProfileDocument document) =>
        new(
            ProfileTarget(name, "profile.json"),
            JsonSerializer.SerializeToUtf8Bytes(document, BepInExFiles.JsonOptions));

    private static string ProfileTarget(string name, string relative) =>
        $"profiles/{name}/{relative}";

    private static bool IsValidName(string name)
    {
        try
        {
            BepInExContentProfiles.ValidateName(name);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static void DeleteEmptyDirectories(string root)
    {
        if (!Directory.Exists(root))
            return;
        foreach (var directory in Directory
                     .EnumerateDirectories(root, "*", SearchOption.AllDirectories)
                     .OrderByDescending(path => path.Length))
        {
            if (Directory.Exists(directory)
                && !Directory.EnumerateFileSystemEntries(directory).Any())
            {
                Directory.Delete(directory);
            }
        }
    }

    private static bool IsLink(string path) =>
        (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0
        || new DirectoryInfo(path).LinkTarget is not null;
}
