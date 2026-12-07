using System.Text;
using System.Text.Json;
using Re.GameKit;

namespace Re.GameFamilies.BepInEx;

/// <summary>Owns named profiles under the launcher data root. A profile is a complete BepInEx data
/// tree; activating it links the four game BepInEx content directories at the profile. Switching
/// never copies or reinstalls packages, and deleting a profile never touches the game directory.</summary>
public sealed class BepInExContentProfiles
{
    private static readonly string[] ContentDirectories =
        ["plugins", "config", "patchers", "monomod"];

    private readonly BepInExLayout _layout;
    private readonly BepInExLoader _loader;
    private readonly IBepInExProfileWriter _writer;
    private readonly IProfileLinker _linker;
    private readonly Func<bool> _isGameRunning;

    /// <summary>Creates the profile store over one layout and the writer that applies its files.</summary>
    /// <param name="layout">The launcher and game directories.</param>
    /// <param name="loader">The loader whose configuration a new profile copies.</param>
    /// <param name="writer">The writer that applies profile changes.</param>
    /// <param name="linker">The directory linker used by activation.</param>
    /// <param name="isGameRunning">Whether the game is running; defaults to never running.</param>
    public BepInExContentProfiles(
        BepInExLayout layout,
        BepInExLoader loader,
        IBepInExProfileWriter writer,
        IProfileLinker? linker = null,
        Func<bool>? isGameRunning = null)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(loader);
        ArgumentNullException.ThrowIfNull(writer);
        _layout = layout;
        _loader = loader;
        _writer = writer;
        _linker = linker ?? new ProfileLinker();
        _isGameRunning = isGameRunning ?? (static () => false);
    }

    /// <summary>The writer that applies profile files, shared with the mod installer.</summary>
    internal IBepInExProfileWriter Writer => _writer;

    /// <summary>Applies a resolved set of profile files through the writer.</summary>
    /// <param name="change">The files to place and remove.</param>
    /// <param name="ct">Cancellation for the operation.</param>
    internal Task ApplyAsync(BepInExProfileChange change, CancellationToken ct) =>
        _writer.ApplyAsync(change, ct);

    /// <summary>The profile currently recorded as active, or null when none is recorded.</summary>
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

    /// <summary>Every profile on disk, with its package counts and active flag.</summary>
    /// <returns>The profile rows ordered by directory name.</returns>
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

    /// <summary>Creates and records the default profile on first run; returns the active name.</summary>
    /// <returns>The active profile name.</returns>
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

    /// <summary>Ensures the active profile is linked into the game, adopting only loader-owned
    /// pack directories; safe to call when the game is not installed.</summary>
    /// <returns>The active profile's summary and any adoption notes.</returns>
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

    /// <summary>Creates a profile and copies the loader's configuration when one exists.</summary>
    /// <param name="name">The new profile's directory name.</param>
    /// <returns>The created profile's summary.</returns>
    public BepInExProfileSummary Create(string name)
    {
        ValidateName(name);
        var root = _layout.ProfileRoot(name);
        if (Directory.Exists(root))
        {
            throw new InvalidOperationException(
                $"Profile '{name}' already exists at {root}.");
        }
        EnsureProfileDirectoriesOnly(root);
        var writes = new List<BepInExFileWrite>();
        var config = _loader.BepInExConfigPath();
        if (config is not null)
        {
            writes.Add(new BepInExFileWrite(
                ProfileTarget(name, "BepInEx/config/BepInEx.cfg"),
                File.ReadAllBytes(config)));
        }
        var document = new BepInExProfileDocument([]) { Name = name };
        writes.Add(ProfileDocument(name, document));
        Apply(new BepInExProfileChange(name, writes, []));
        return new BepInExProfileSummary(name, false, 0, 0, root);
    }

    /// <summary>Reads one profile document.</summary>
    /// <param name="name">The profile directory name.</param>
    /// <returns>The profile document with its name set from the directory.</returns>
    public BepInExProfileDocument Read(string name)
    {
        ValidateName(name);
        var path = _layout.ProfileFile(name);
        if (!File.Exists(path))
            throw new FileNotFoundException($"Profile '{name}' does not exist.", path);
        var document = BepInExFiles.ReadJson<BepInExProfileDocument>(path)
            ?? throw new InvalidDataException($"Profile '{name}' is not readable JSON.");
        return document with { Name = name };
    }

    /// <summary>Replaces one profile document atomically.</summary>
    /// <param name="document">The document to store.</param>
    public void Save(BepInExProfileDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        ValidateName(document.Name);
        EnsureProfileDirectories(document.Name);
        Apply(new BepInExProfileChange(
            document.Name,
            [ProfileDocument(document.Name, document)],
            []));
    }

    /// <summary>Links the game's BepInEx content directories at one profile.</summary>
    /// <param name="name">The profile to activate.</param>
    /// <param name="adopt">Whether to move unmanaged game content into the profile first.</param>
    /// <returns>The active profile's summary and any adoption notes.</returns>
    public BepInExProfileResult Activate(string name, bool adopt)
    {
        ValidateName(name);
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
        Directory.CreateDirectory(Path.Combine(game, "BepInEx"));
        foreach (var content in ContentDirectories)
        {
            LinkContent(game, name, content, adopt, adopted, warnings);
        }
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

    /// <summary>Deletes an inactive profile; the game directory is never touched.</summary>
    /// <param name="name">The profile to delete.</param>
    public void Delete(string name)
    {
        ValidateName(name);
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

    /// <summary>Writes a profile document to an explicit path.</summary>
    /// <param name="name">The profile to export.</param>
    /// <param name="path">The destination file.</param>
    /// <param name="ct">Cancellation for the write.</param>
    /// <returns>The exported document.</returns>
    public async Task<BepInExProfileDocument> ExportAsync(
        string name,
        string path,
        CancellationToken ct)
    {
        var document = Read(name);
        var target = Path.GetFullPath(path);
        await BepInExFiles.WriteJsonAtomicAsync(target, document, ct).ConfigureAwait(false);
        return document;
    }

    /// <summary>Imports a profile document without copying package files.</summary>
    /// <param name="path">The profile document to import.</param>
    /// <param name="name">The target profile name, or null to use the document's name.</param>
    /// <param name="overwrite">Whether an existing inactive profile may be replaced.</param>
    /// <returns>The imported profile's summary.</returns>
    public BepInExProfileSummary Import(string path, string? name, bool overwrite)
    {
        var source = Path.GetFullPath(path);
        if (!File.Exists(source))
            throw new FileNotFoundException("The profile file does not exist.", source);
        var document = BepInExFiles.ReadJson<BepInExProfileDocument>(source)
            ?? throw new InvalidDataException("The profile file is not readable JSON.");
        var targetName = string.IsNullOrWhiteSpace(name) ? document.Name : name.Trim();
        ValidateName(targetName);
        var root = _layout.ProfileRoot(targetName);
        if (Directory.Exists(root) && !overwrite)
        {
            throw new InvalidOperationException(
                $"Profile '{targetName}' already exists. Re-run with --overwrite to replace it.");
        }
        if (Directory.Exists(root)
            && string.Equals(ActiveName, targetName, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Profile '{targetName}' is active. Switch profiles before importing over it.");
        }
        if (Directory.Exists(root))
            Directory.Delete(root, recursive: true);
        EnsureProfileDirectories(targetName);
        Apply(new BepInExProfileChange(
            targetName,
            [ProfileDocument(targetName, document with { Name = targetName })],
            []));
        return new BepInExProfileSummary(
            targetName,
            string.Equals(ActiveName, targetName, StringComparison.Ordinal),
            document.Packages.Count,
            document.Packages.Count(package => package.Enabled),
            root);
    }

    /// <summary>Enables or disables packages, refusing to orphan enabled dependents without force.</summary>
    /// <param name="tokens">Keys, full names or unique bare names.</param>
    /// <param name="enabled">Whether to enable or disable.</param>
    /// <param name="force">Whether to change enabled dependents too.</param>
    /// <returns>The changed packages and any dependents changed with them.</returns>
    public BepInExToggleResult SetEnabled(
        IReadOnlyList<string> tokens,
        bool enabled,
        bool force)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        var name = EnsureDefaultActive();
        var document = Read(name);
        var targets = tokens
            .Select(token => BepInExPackageMatcher.Match(document, token))
            .ToArray();
        var forced = new List<string>();
        var disabled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!enabled)
        {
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
                            + "Re-run with --force to disable it too.");
                    }
                    disabled.Add(dependent.Key);
                    forced.Add(dependent.Key);
                }
            }
        }
        var targetKeys = targets
            .Select(target => target.Key)
            .Concat(disabled)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var packages = document.Packages
            .Select(package => targetKeys.Contains(package.Key)
                ? package with { Enabled = enabled }
                : package)
            .ToArray();
        Save(document with { Packages = packages });
        return new BepInExToggleResult(
            packages.Where(package => targetKeys.Contains(package.Key))
                .Select(package => package.Key)
                .ToArray(),
            forced);
    }

    /// <summary>Removes packages and their owned unchanged files.</summary>
    /// <param name="tokens">Keys, full names or unique bare names.</param>
    /// <param name="force">Whether to remove enabled dependents too.</param>
    /// <returns>The removed packages and any files deliberately kept.</returns>
    public BepInExRemoveResult Remove(
        IReadOnlyList<string> tokens,
        bool force)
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

    /// <summary>Validates a profile directory name.</summary>
    /// <param name="name">The candidate name.</param>
    public static void ValidateName(string name)
    {
        if (!PathSafety.TryFileStem(name, 64, out var reason))
            throw new ArgumentException(reason, nameof(name));
    }

    private static bool IsValidName(string name)
    {
        try
        {
            ValidateName(name);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private void LinkContent(
        string game,
        string name,
        string content,
        bool adopt,
        List<string> adopted,
        List<string> warnings)
    {
        var profileDirectory = Path.Combine(_layout.ProfileRoot(name), "BepInEx", content);
        var target = Path.Combine(game, "BepInEx", content);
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
                if (!adopt && !IsLoaderManagedDirectory(target))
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

    private bool IsLoaderManagedDirectory(string target)
    {
        if (_layout.GameDirectory is not { } game)
            return false;
        var manifest = _loader.ReadManifest();
        if (manifest is null)
            return false;
        var managed = manifest.Files
            .Select(file => file.Path)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(target, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(game, file).Replace('\\', '/');
            if (!managed.Contains(relative))
                return false;
        }
        return true;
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
            Directory.CreateDirectory(Path.Combine(root, "BepInEx", content));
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

    private static bool IsLink(string path) =>
        (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0
        || new DirectoryInfo(path).LinkTarget is not null;
}
