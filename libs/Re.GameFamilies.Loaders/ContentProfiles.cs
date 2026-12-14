using System.Text;
using System.Text.Json;
using Re.GameKit;

namespace Re.GameFamilies.Loaders;

/// <summary>Owns named content profiles under the launcher data root. The family-specific shape
/// is supplied by <see cref="ContentProfileOptions"/>; activating a profile links its content
/// directories into the game, and deleting a profile never touches the game directory.</summary>
public sealed class ContentProfiles : IContentProfiles
{
    private readonly LoaderLayout _layout;
    private readonly ContentProfileOptions _options;
    private readonly string _contentRoot;
    private readonly IReadOnlyList<string> _contentDirectories;
    private readonly IProfileWriter _writer;
    private readonly IProfileLinker _linker;
    private readonly Func<bool> _isGameRunning;

    /// <summary>Creates the BepInEx profile store over one layout and the writer that applies its
    /// files. A new profile copies the loader's configuration when one exists.</summary>
    /// <param name="layout">The launcher and game directories.</param>
    /// <param name="loader">The loader whose configuration a new profile copies.</param>
    /// <param name="writer">The writer that applies profile changes.</param>
    /// <param name="linker">The directory linker used by activation.</param>
    /// <param name="isGameRunning">Whether the game is running; defaults to never running.</param>
    public ContentProfiles(
        LoaderLayout layout,
        LoaderInstaller loader,
        IProfileWriter writer,
        IProfileLinker? linker = null,
        Func<bool>? isGameRunning = null)
        : this(
            layout,
            new ContentProfileOptions
            {
                ContentRoot = "BepInEx",
                ContentDirectories = ["plugins", "config", "patchers", "monomod"],
                SeedWrites = profile =>
                {
                    var config = loader.ConfigPath();
                    return config is null
                        ? []
                        : [new ProfileFileWrite(
                            $"profiles/{profile}/BepInEx/config/BepInEx.cfg",
                            File.ReadAllBytes(config))];
                },
                IsManagedContentDirectory = target =>
                    IsLoaderManagedDirectory(layout, loader, target),
            },
            writer,
            linker,
            isGameRunning)
    {
        ArgumentNullException.ThrowIfNull(loader);
    }

    /// <summary>Creates a profile store for any loader family.</summary>
    /// <param name="layout">The launcher and game directories.</param>
    /// <param name="options">The family's content roots and seed behavior.</param>
    /// <param name="writer">The writer that applies profile changes.</param>
    /// <param name="linker">The directory linker used by activation.</param>
    /// <param name="isGameRunning">Whether the game is running; defaults to never running.</param>
    public ContentProfiles(
        LoaderLayout layout,
        ContentProfileOptions options,
        IProfileWriter writer,
        IProfileLinker? linker = null,
        Func<bool>? isGameRunning = null)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(writer);
        var contentRoot = options.ContentRoot.Trim();
        if (contentRoot.Length > 0)
        {
            if (!PathSafety.TryRelative(contentRoot, out var normalized)
                || !string.Equals(normalized, contentRoot, StringComparison.Ordinal)
                || contentRoot.Contains('\\', StringComparison.Ordinal))
            {
                throw new ArgumentException(
                    $"content root '{contentRoot}' is not a normalized relative path",
                    nameof(options));
            }
            contentRoot = normalized;
        }
        var directories = options.ContentDirectories?.ToArray()
            ?? throw new ArgumentException("content directories are missing", nameof(options));
        if (directories.Length == 0)
            throw new ArgumentException("content directories are empty", nameof(options));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var directory in directories)
        {
            if (string.IsNullOrWhiteSpace(directory))
            {
                throw new ArgumentException(
                    "content directories contain an empty token", nameof(options));
            }
            if (!PathSafety.TryFileStem(directory, 128, out var directoryReason))
            {
                throw new ArgumentException(
                    $"content directory '{directory}' is not a token: {directoryReason}",
                    nameof(options));
            }
            if (!seen.Add(directory))
                throw new ArgumentException(
                    $"content directory '{directory}' is duplicated", nameof(options));
        }
        _layout = layout;
        _options = options with { ContentRoot = contentRoot, ContentDirectories = directories };
        _contentRoot = contentRoot;
        _contentDirectories = directories;
        _writer = writer;
        _linker = linker ?? new ProfileLinker();
        _isGameRunning = isGameRunning ?? (static () => false);
    }

    /// <summary>The writer that applies profile files, shared with the mod installer.</summary>
    internal IProfileWriter Writer => _writer;

    /// <summary>Applies a resolved set of profile files through the writer.</summary>
    /// <param name="change">The files to place and remove.</param>
    /// <param name="ct">Cancellation for the operation.</param>
    public async Task ApplyAsync(ProfileChange change, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(change);
        var previous = ActiveName;
        var oldManifest = _options.MergeContent ? ReadMergeManifest(previous) : null;
        await _writer.ApplyAsync(WithActivation(change), ct).ConfigureAwait(false);
        if (_options.MergeContent
            && string.Equals(ActiveName, change.ProfileName, StringComparison.Ordinal))
        {
            ReconcileMerged(previous, change.ProfileName, oldManifest);
        }
    }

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
    public IReadOnlyList<ProfileSummary> List()
    {
        var active = ActiveName;
        var summaries = new List<ProfileSummary>();
        if (!Directory.Exists(_layout.ProfilesRoot))
            return summaries;
        foreach (var directory in Directory.EnumerateDirectories(_layout.ProfilesRoot)
                     .OrderBy(path => path, StringComparer.Ordinal))
        {
            var name = Path.GetFileName(directory);
            if (!IsValidName(name) || !File.Exists(_layout.ProfileFile(name)))
                continue;
            var document = TryRead(name);
            summaries.Add(new ProfileSummary(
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
                Create(ProfileNames.DefaultName);
            active = names.FirstOrDefault(name => string.Equals(
                    name,
                    ProfileNames.DefaultName,
                    StringComparison.Ordinal))
                ?? names.FirstOrDefault()
                ?? ProfileNames.DefaultName;
            WriteActive(active);
        }
        return active;
    }

    /// <summary>Ensures the active profile is linked into the game, adopting only loader-owned
    /// pack directories; safe to call when the game is not installed.</summary>
    /// <returns>The active profile's summary and any adoption notes.</returns>
    public ProfileResult EnsureActiveLinks()
    {
        var name = EnsureDefaultActive();
        if (_layout.GameDirectory is null)
        {
            var document = TryRead(name);
            return new ProfileResult(
                new ProfileSummary(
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
    public ProfileSummary Create(string name)
    {
        ValidateName(name);
        var root = _layout.ProfileRoot(name);
        if (Directory.Exists(root))
        {
            throw new InvalidOperationException(
                $"Profile '{name}' already exists at {root}.");
        }
        EnsureProfileDirectoriesOnly(root);
        var writes = new List<ProfileFileWrite>();
        writes.AddRange(_options.SeedWrites?.Invoke(name) ?? []);
        var document = new ProfileDocument([]) { Name = name };
        writes.Add(ProfileDocument(name, document));
        Apply(new ProfileChange(name, writes, []));
        return new ProfileSummary(name, false, 0, 0, root);
    }

    /// <summary>Reads one profile document.</summary>
    /// <param name="name">The profile directory name.</param>
    /// <returns>The profile document with its name set from the directory.</returns>
    public ProfileDocument Read(string name)
    {
        ValidateName(name);
        var path = _layout.ProfileFile(name);
        if (!File.Exists(path))
            throw new FileNotFoundException($"Profile '{name}' does not exist.", path);
        var document = SafeFiles.ReadJson<ProfileDocument>(path)
            ?? throw new InvalidDataException($"Profile '{name}' is not readable JSON.");
        ValidateDocument(document, name);
        return document with
        {
            SchemaVersion = 2,
            Name = name,
            LoadOrder = ProfileOrder.Reconcile(document, document.LoadOrder),
        };
    }

    /// <summary>Replaces one profile document atomically.</summary>
    /// <param name="document">The document to store.</param>
    public void Save(ProfileDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        ValidateName(document.Name);
        ValidateDocument(document, document.Name);
        EnsureProfileDirectories(document.Name);
        var normalized = document with
        {
            SchemaVersion = 2,
            LoadOrder = ProfileOrder.Reconcile(document, document.LoadOrder),
        };
        Apply(new ProfileChange(
            document.Name,
            [ProfileDocument(document.Name, normalized)],
            []));
    }

    /// <summary>Links the game's BepInEx content directories at one profile.</summary>
    /// <param name="name">The profile to activate.</param>
    /// <param name="adopt">Whether to move unmanaged game content into the profile first.</param>
    /// <returns>The active profile's summary and any adoption notes.</returns>
    public ProfileResult Activate(string name, bool adopt)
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
        var document = TryRead(name)
            ?? throw new InvalidDataException($"Profile '{name}' is not readable JSON.");
        var activation = ActivationWrites(document);
        if (activation.Count > 0)
            Apply(new ProfileChange(name, activation, []));
        var previous = ActiveName;
        var adopted = new List<string>();
        var warnings = new List<string>();
        if (!_options.MergeContent)
        {
            Directory.CreateDirectory(Path.Combine(game, _contentRoot));
            foreach (var content in _contentDirectories)
            {
                LinkContent(game, name, content, adopt, adopted, warnings);
            }
        }
        WriteActive(name);
        return new ProfileResult(
            new ProfileSummary(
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
    public async Task<ProfileDocument> ExportAsync(
        string name,
        string path,
        CancellationToken ct)
    {
        var document = Read(name);
        var target = Path.GetFullPath(path);
        await SafeFiles.WriteJsonAtomicAsync(target, document, ct).ConfigureAwait(false);
        return document;
    }

    /// <summary>Imports a profile document without copying package files.</summary>
    /// <param name="path">The profile document to import.</param>
    /// <param name="name">The target profile name, or null to use the document's name.</param>
    /// <param name="overwrite">Whether an existing inactive profile may be replaced.</param>
    /// <returns>The imported profile's summary.</returns>
    public ProfileSummary Import(string path, string? name, bool overwrite)
    {
        var source = Path.GetFullPath(path);
        if (!File.Exists(source))
            throw new FileNotFoundException("The profile file does not exist.", source);
        var document = SafeFiles.ReadJson<ProfileDocument>(source)
            ?? throw new InvalidDataException("The profile file is not readable JSON.");
        ValidateDocument(document, document.Name);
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
        Apply(new ProfileChange(
            targetName,
            [ProfileDocument(targetName, document with { Name = targetName })],
            []));
        return new ProfileSummary(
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
    public ToggleResult SetEnabled(
        IReadOnlyList<string> tokens,
        bool enabled,
        bool force)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        var name = EnsureDefaultActive();
        var document = Read(name);
        var targets = tokens
            .Select(token => PackageMatcher.Match(document, token))
            .ToArray();
        var forced = new List<string>();
        var disabled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!enabled)
        {
            foreach (var target in targets)
            {
                foreach (var dependent in PackageMatcher.Dependents(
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
        return new ToggleResult(
            packages.Where(package => targetKeys.Contains(package.Key))
                .Select(package => package.Key)
                .ToArray(),
            forced);
    }

    /// <summary>Removes packages and their owned unchanged files.</summary>
    /// <param name="tokens">Keys, full names or unique bare names.</param>
    /// <param name="force">Whether to remove enabled dependents too.</param>
    /// <returns>The removed packages and any files deliberately kept.</returns>
    public RemoveResult Remove(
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
            .Select(token => PackageMatcher.Match(document, token))
            .ToArray();
        var forced = new List<string>();
        var extra = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var target in targets)
        {
            foreach (var dependent in PackageMatcher.Dependents(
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
        var deletes = new Dictionary<string, ManagedFile>(StringComparer.Ordinal);
        var root = _layout.ProfileRoot(name);
        var winners = ProfileFileOwners.Winners(document, enabledOnly: true);
        foreach (var package in document.Packages.Where(package => targets.Any(target =>
                     string.Equals(target.Key, package.Key, StringComparison.OrdinalIgnoreCase))))
        {
            foreach (var file in package.Files)
            {
                if (file.ShadowPath.Length > 0)
                {
                    var shadow = SafeFiles.CombineChecked(root, file.ShadowPath);
                    if (File.Exists(shadow) && !IsLink(shadow)
                        && string.Equals(
                            SafeFiles.Sha256(shadow), file.Sha256, StringComparison.Ordinal))
                    {
                        var relative = ProfileTarget(name, file.ShadowPath);
                        deletes.TryAdd(relative, new ManagedFile(relative, file.Sha256));
                    }
                    else if (File.Exists(shadow) && !IsLink(shadow))
                    {
                        warnings.Add(
                            $"Kept changed shadow {file.ShadowPath} from {package.Key}.");
                    }
                }
                if (!winners.TryGetValue(file.Path, out var winner)
                    || !string.Equals(
                        winner.Key, package.Key, StringComparison.OrdinalIgnoreCase))
                {
                    // A loser's bytes live in its shadow; the target belongs to the winner.
                    continue;
                }
                var path = SafeFiles.CombineChecked(root, file.Path);
                if (!File.Exists(path))
                    continue;
                if (IsLink(path))
                {
                    kept.Add(file.Path);
                    warnings.Add($"Kept link {file.Path} from {package.Key}.");
                    continue;
                }
                if (string.Equals(
                        SafeFiles.Sha256(path),
                        file.Sha256,
                        StringComparison.Ordinal))
                {
                    var relative = ProfileTarget(name, file.Path);
                    deletes.TryAdd(relative, new ManagedFile(relative, file.Sha256));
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
        var normalized = updated with
        {
            SchemaVersion = 2,
            LoadOrder = ProfileOrder.Reconcile(updated, updated.LoadOrder),
        };
        Apply(new ProfileChange(
            name,
            [ProfileDocument(name, normalized)],
            deletes.Values.ToArray()));
        DeleteEmptyDirectories(root);
        return new RemoveResult(removed, forced, kept, warnings);
    }

    private static void ValidateDocument(ProfileDocument document, string profile)
    {
        if (document.Packages is null)
            throw new InvalidDataException($"Profile '{profile}' has no package list.");
        if (document.SchemaVersion is not (1 or 2))
        {
            throw new InvalidDataException(
                $"Profile '{profile}' schema {document.SchemaVersion} is not 1 or 2.");
        }
        var packages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // A target may be recorded by more than one package only when exactly one record has no
        // shadow. Counting empty shadows catches a duplicate without a shadow record while still
        // reading a schema 1 or schema 2 document whose paths are unique.
        var targets = new Dictionary<string, int>(StringComparer.Ordinal);
        var shadows = new HashSet<string>(StringComparer.Ordinal);
        foreach (var package in document.Packages)
        {
            if (package is null)
                throw new InvalidDataException($"Profile '{profile}' contains a null package.");
            if (!PathSafety.TryFileStem(package.Namespace, 128, out var namespaceReason))
            {
                throw new InvalidDataException(
                    $"Profile '{profile}' package namespace is unsafe: {namespaceReason}");
            }
            if (!PathSafety.TryFileStem(package.Name, 128, out var nameReason))
            {
                throw new InvalidDataException(
                    $"Profile '{profile}' package name is unsafe: {nameReason}");
            }
            if (string.IsNullOrWhiteSpace(package.Version)
                || package.Version.Any(char.IsControl))
            {
                throw new InvalidDataException(
                    $"Profile '{profile}' package '{package.Key}' has an unsafe version.");
            }
            if (!packages.Add(package.Key))
            {
                throw new InvalidDataException(
                    $"Profile '{profile}' lists package '{package.Key}' more than once.");
            }
            if (package.Files is null)
            {
                throw new InvalidDataException(
                    $"Profile '{profile}' package '{package.Key}' has no file list.");
            }
            if (package.InstallRule is null || package.ModType is null
                || package.InstallChoices is null)
            {
                throw new InvalidDataException(
                    $"Profile '{profile}' package '{package.Key}' has null install metadata.");
            }
            var packagePaths = new HashSet<string>(StringComparer.Ordinal);
            var choices = new HashSet<string>(StringComparer.Ordinal);
            foreach (var choice in package.InstallChoices)
            {
                if (string.IsNullOrWhiteSpace(choice)
                    || choice.Contains('\n', StringComparison.Ordinal)
                    || choice.Contains('\r', StringComparison.Ordinal)
                    || !choice.Contains('=', StringComparison.Ordinal)
                    || !choices.Add(choice))
                {
                    throw new InvalidDataException(
                        $"Profile '{profile}' package '{package.Key}' has an invalid install "
                        + "choice; expected one unique group=value line.");
                }
            }
            foreach (var file in package.Files)
            {
                if (file is null
                    || !PathSafety.TryRelative(file.Path, out var normalized)
                    || !string.Equals(normalized, file.Path, StringComparison.Ordinal)
                    || file.Path.Contains('\\', StringComparison.Ordinal))
                {
                    throw new InvalidDataException(
                        $"Profile '{profile}' owns an unsafe path '{file?.Path}'.");
                }
                if (!IsSha256(file.Sha256))
                {
                    throw new InvalidDataException(
                        $"Profile '{profile}' has an invalid hash for '{file.Path}'.");
                }
                if (file.ShadowPath is null)
                {
                    throw new InvalidDataException(
                        $"Profile '{profile}' has a null shadow for '{file.Path}'.");
                }
                if (!packagePaths.Add(file.Path))
                {
                    throw new InvalidDataException(
                        $"Profile '{profile}' package '{package.Key}' owns '{file.Path}' "
                        + "more than once.");
                }
                var emptyShadow = file.ShadowPath.Length == 0;
                targets[file.Path] = targets.GetValueOrDefault(file.Path)
                    + (emptyShadow ? 1 : 0);
                if (!emptyShadow)
                {
                    if (!PathSafety.TryRelative(file.ShadowPath, out var shadow)
                        || !string.Equals(shadow, file.ShadowPath, StringComparison.Ordinal)
                        || file.ShadowPath.Contains('\\', StringComparison.Ordinal)
                        || !string.Equals(
                            file.ShadowPath,
                            ProfileFileOwners.ShadowPath(package, file.Path),
                            StringComparison.Ordinal))
                    {
                        throw new InvalidDataException(
                            $"Profile '{profile}' owns an unsafe shadow '{file.ShadowPath}' "
                            + $"for '{file.Path}'.");
                    }
                    if (!shadows.Add(file.ShadowPath))
                    {
                        throw new InvalidDataException(
                            $"Profile '{profile}' reuses shadow '{file.ShadowPath}'.");
                    }
                }
            }
        }
        foreach (var (path, empty) in targets)
        {
            if (empty > 1)
            {
                throw new InvalidDataException(
                    $"Profile '{profile}' owns '{path}' more than once without a shadow copy.");
            }
        }
        var order = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (document.LoadOrder is null)
        {
            throw new InvalidDataException($"Profile '{profile}' has a null load order.");
        }
        foreach (var key in document.LoadOrder)
        {
            if (!packages.Contains(key) || !order.Add(key))
            {
                throw new InvalidDataException(
                    $"Profile '{profile}' load order names an unknown or duplicate package "
                    + $"'{key}'.");
            }
        }
    }

    /// <summary>Replaces the active profile's load order. Every named package must be enabled and
    /// every enabled package must be named; a family without the capability refuses this at the
    /// runtime instead of pretending the order has an effect.</summary>
    /// <param name="entryIds">Enabled package keys, full names or unique bare names.</param>
    /// <returns>The stored order.</returns>
    public IReadOnlyList<string> SetLoadOrder(IReadOnlyList<string> entryIds)
    {
        ArgumentNullException.ThrowIfNull(entryIds);
        var name = EnsureDefaultActive();
        var document = Read(name);
        var matched = entryIds
            .Select(token => PackageMatcher.Match(document, token))
            .GroupBy(package => package.Key, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToArray();
        if (matched.Length != entryIds.Count)
        {
            throw new InvalidOperationException(
                "The load order names a package more than once.");
        }
        if (matched.Any(package => !package.Enabled))
        {
            throw new InvalidOperationException(
                "A disabled package cannot be part of the active load order.");
        }
        var enabled = document.Packages
            .Where(package => package.Enabled)
            .Select(package => package.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var package in matched)
            enabled.Remove(package.Key);
        if (enabled.Count > 0)
        {
            throw new InvalidOperationException(
                "The load order must name every enabled package exactly once.");
        }
        var order = matched.Select(package => package.Key).ToArray();
        Save(document with { LoadOrder = order });
        return order;
    }

    private IReadOnlyList<ProfileFileWrite> ActivationWrites(ProfileDocument document) =>
        _options.ActivationWrites?.Invoke(document) ?? [];

    private static bool IsSha256(string value) =>
        value.Length == 64
        && value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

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
        var profileDirectory = Path.Combine(_layout.ProfileRoot(name), _contentRoot, content);
        var target = Path.Combine(game, _contentRoot, content);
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
                if (!adopt && !(_options.IsManagedContentDirectory?.Invoke(target) ?? false))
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

    /// <summary>The game-relative paths the active merged profile currently places. A loader
    /// inspector uses this to distinguish profile-managed files from unrecorded extras.</summary>
    public static IReadOnlySet<string> MergedPaths(LoaderLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        if (!File.Exists(layout.ActiveProfileFile))
            return new HashSet<string>(StringComparer.Ordinal);
        var profile = File.ReadAllText(layout.ActiveProfileFile).Trim();
        if (string.IsNullOrWhiteSpace(profile))
            return new HashSet<string>(StringComparer.Ordinal);
        var path = Path.Combine(layout.ProfileRoot(profile), MergeManifestRelative);
        if (!File.Exists(path))
            return new HashSet<string>(StringComparer.Ordinal);
        try
        {
            var manifest = SafeFiles.ReadJson<ProfileMergeManifest>(path);
            return (manifest?.Files ?? [])
                .Where(file => file is not null && !string.IsNullOrWhiteSpace(file.Path))
                .Select(file => file.Path)
                .ToHashSet(StringComparer.Ordinal);
        }
        catch (Exception exception) when (exception is IOException or JsonException
            or InvalidDataException)
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }
    }

    /// <summary>Whether one game-relative file belongs to the installed loader manifest. Merged
    /// profiles use this to refuse replacing a loader built-in.</summary>
    public static bool IsLoaderManagedFile(
        LoaderLayout layout,
        LoaderInstaller loader,
        string relativePath)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(loader);
        if (layout.GameDirectory is null)
            return false;
        var manifest = loader.ReadManifest();
        return manifest?.Files?.Any(file => file is not null
            && string.Equals(file.Path, relativePath, StringComparison.Ordinal)) == true;
    }

    /// <summary>Whether every file under <paramref name="target"/> belongs to the installed
    /// loader manifest. A family uses this to adopt an existing game directory without explicit
    /// consent; unmanaged files still require <c>--adopt</c>.</summary>
    public static bool IsLoaderManagedDirectory(
        LoaderLayout layout,
        LoaderInstaller loader,
        string target)
    {
        if (layout.GameDirectory is not { } game)
            return false;
        var manifest = loader.ReadManifest();
        if (manifest is null)
            return false;
        var managed = manifest.Files
            .Select(file => file.Path)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var file in EnumerateFilesWithoutLinks(target))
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
        foreach (var file in EnumerateFilesWithoutLinks(source))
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
        var directories = new List<string>();
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            foreach (var child in Directory.EnumerateDirectories(directory))
            {
                if (IsLink(child))
                    continue;
                directories.Add(child);
                pending.Push(child);
            }
        }
        foreach (var directory in directories.OrderByDescending(path => path.Length))
        {
            if (Directory.Exists(directory)
                && !Directory.EnumerateFileSystemEntries(directory).Any())
            {
                Directory.Delete(directory);
            }
        }
    }

    private static IEnumerable<string> EnumerateFilesWithoutLinks(string root)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            foreach (var child in Directory.EnumerateDirectories(directory))
            {
                if (!IsLink(child))
                    pending.Push(child);
            }
            foreach (var file in Directory.EnumerateFiles(directory))
            {
                if (!IsLink(file))
                    yield return file;
            }
        }
    }

    private static bool IsLink(string path) =>
        (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0
        || new FileInfo(path).LinkTarget is not null
        || new DirectoryInfo(path).LinkTarget is not null;

    private void EnsureProfileDirectories(string name)
    {
        EnsureProfileDirectoriesOnly(_layout.ProfileRoot(name));
        if (!File.Exists(_layout.ProfileFile(name)))
        {
            Apply(new ProfileChange(
                name,
                [ProfileDocument(name, new ProfileDocument([]) { Name = name })],
                []));
        }
    }

    private void EnsureProfileDirectoriesOnly(string root)
    {
        foreach (var content in _contentDirectories)
            Directory.CreateDirectory(Path.Combine(root, _contentRoot, content));
    }

    private ProfileDocument? TryRead(string name)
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
        Apply(new ProfileChange(
            name,
            [new ProfileFileWrite(
                ProfileChange.ActiveProfileTarget,
                Encoding.UTF8.GetBytes(name + Environment.NewLine))],
            []));
    }

    private void Apply(ProfileChange change) =>
        Task.Run(() => ApplyAsync(change, CancellationToken.None))
            .GetAwaiter()
            .GetResult();

    /// <summary>Appends family-derived files in the same write as any profile document. That keeps
    /// a load-order or generated loader file in sync with every profile mutation, including the
    /// package service's direct journaled apply.</summary>
    private ProfileChange WithActivation(ProfileChange change)
    {
        var target = ProfileTarget(change.ProfileName, "profile.json");
        var write = change.Writes.FirstOrDefault(candidate =>
            string.Equals(candidate.RelativePath, target, StringComparison.Ordinal));
        if (write is null)
            return change;
        ProfileDocument? document;
        try
        {
            document = JsonSerializer.Deserialize<ProfileDocument>(
                write.Content,
                SafeFiles.JsonOptions);
        }
        catch (JsonException)
        {
            return change;
        }
        if (document is null)
            return change;

        // A direct journaled apply (the package service, a share import) may not have reconciled
        // the order after changing packages. Store the same order the family will render.
        var normalized = document with
        {
            SchemaVersion = 2,
            Name = change.ProfileName,
            LoadOrder = ProfileOrder.Reconcile(document, document.LoadOrder),
        };
        var pending = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var candidate in change.Writes)
            pending[candidate.RelativePath] = candidate.Content;
        var pendingFiles = new Dictionary<(string PackageKey, string Path), byte[]>();
        foreach (var package in normalized.Packages)
        {
            foreach (var file in package.Files)
            {
                if (pending.TryGetValue(
                    ProfileTarget(change.ProfileName, file.Path), out var bytes))
                {
                    pendingFiles[(package.Key, file.Path)] = bytes;
                }
            }
        }
        var materialized = ProfileMaterializer.Materialize(
            change.ProfileName,
            _layout,
            normalized,
            TryRead(change.ProfileName),
            pendingFiles,
            pending.Keys.ToHashSet(StringComparer.Ordinal));
        var normalizedWrite = new ProfileFileWrite(
            write.RelativePath,
            JsonSerializer.SerializeToUtf8Bytes(materialized.Document, SafeFiles.JsonOptions));
        var writes = change.Writes
            .Select(candidate => ReferenceEquals(candidate, write) ? normalizedWrite : candidate)
            .ToList();
        var known = writes
            .Select(candidate => candidate.RelativePath)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var extra in materialized.Writes)
        {
            if (known.Add(extra.RelativePath))
                writes.Add(extra);
        }
        if (_options.MergeContent)
        {
            var mergeTarget = ProfileTarget(change.ProfileName, MergeManifestRelative);
            var mergeWrite = new ProfileFileWrite(
                mergeTarget,
                JsonSerializer.SerializeToUtf8Bytes(
                    MergeManifest(materialized.Document),
                    SafeFiles.JsonOptions));
            var existing = writes.FindIndex(candidate =>
                string.Equals(candidate.RelativePath, mergeTarget, StringComparison.Ordinal));
            if (existing >= 0)
                writes[existing] = mergeWrite;
            else if (known.Add(mergeTarget))
                writes.Add(mergeWrite);
        }
        if (_options.ActivationWrites is not null)
        {
            var activationDocument = materialized.Document with
            {
                LoadOrder = ProfileOrder.Effective(materialized.Document),
            };
            var extra = ActivationWrites(activationDocument)
                .Where(candidate => known.Add(candidate.RelativePath))
                .ToArray();
            if (extra.Length > 0)
                writes.AddRange(extra);
        }
        var written = writes
            .Select(candidate => candidate.RelativePath)
            .ToHashSet(StringComparer.Ordinal);
        var deletes = change.Deletes
            .Concat(materialized.Deletes)
            .Where(deletion => !written.Contains(deletion.Path))
            .GroupBy(deletion => deletion.Path, StringComparer.Ordinal)
            .Select(group => group.First())
            .ToArray();
        return change with { Writes = writes, Deletes = deletes };
    }

    private const string MergeManifestRelative = ".rook/merge.json";

    private ProfileMergeManifest MergeManifest(ProfileDocument document)
    {
        var entries = new List<ProfileMergeFile>();
        foreach (var (path, winner) in ProfileFileOwners.Winners(document, enabledOnly: true))
        {
            if (!IsContentPath(path))
                continue;
            var file = winner.Files.First(candidate =>
                string.Equals(candidate.Path, path, StringComparison.Ordinal));
            var source = file.ShadowPath.Length > 0 ? file.ShadowPath : path;
            entries.Add(new ProfileMergeFile(path, file.Sha256, source));
        }
        entries.Sort((left, right) => string.CompareOrdinal(left.Path, right.Path));
        return new ProfileMergeManifest(1, entries);
    }

    private bool IsContentPath(string path)
    {
        foreach (var content in _contentDirectories)
        {
            var prefix = _contentRoot.Length == 0
                ? content + "/"
                : _contentRoot + "/" + content + "/";
            if (path.StartsWith(prefix, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private ProfileMergeManifest? ReadMergeManifest(string? profile)
    {
        if (string.IsNullOrWhiteSpace(profile))
            return null;
        var path = Path.Combine(_layout.ProfileRoot(profile), MergeManifestRelative);
        if (!File.Exists(path))
            return null;
        var manifest = SafeFiles.ReadJson<ProfileMergeManifest>(path)
            ?? throw new InvalidDataException(
                $"Profile '{profile}' merge manifest is not readable JSON.");
        if (manifest.Schema != 1 || manifest.Files is null)
        {
            throw new InvalidDataException(
                $"Profile '{profile}' merge manifest has an unsupported schema.");
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in manifest.Files)
        {
            if (file is null || file.Path is null || file.Source is null
                || !PathSafety.TryRelative(file.Path, out var pathNormalized)
                || !string.Equals(pathNormalized, file.Path, StringComparison.Ordinal)
                || file.Path.Contains('\\', StringComparison.Ordinal)
                || !PathSafety.TryRelative(file.Source, out var sourceNormalized)
                || !string.Equals(sourceNormalized, file.Source, StringComparison.Ordinal)
                || file.Source.Contains('\\', StringComparison.Ordinal)
                || !IsSha256(file.Sha256)
                || !seen.Add(file.Path))
            {
                throw new InvalidDataException(
                    $"Profile '{profile}' merge manifest contains an invalid entry.");
            }
        }
        return manifest;
    }

    private void ReconcileMerged(
        string? previous,
        string next,
        ProfileMergeManifest? oldManifest)
    {
        if (_layout.GameDirectory is not { } game || !Directory.Exists(game))
            return;
        var desired = ReadMergeManifest(next);
        var desiredByPath = (desired?.Files ?? [])
            .ToDictionary(file => file.Path, StringComparer.Ordinal);
        var oldByPath = (oldManifest?.Files ?? [])
            .ToDictionary(file => file.Path, StringComparer.Ordinal);
        using var set = new ConfinedFileSet(game);
        var changed = false;
        foreach (var old in oldByPath.Values)
        {
            if (desiredByPath.ContainsKey(old.Path))
                continue;
            var target = Path.Combine(game, old.Path);
            if (!File.Exists(target) || IsLink(target))
                continue;
            if (_options.IsLoaderOwnedFile?.Invoke(old.Path) == true)
                continue;
            if (!string.Equals(
                    AtomicFile.Sha256File(target), old.Sha256, StringComparison.Ordinal))
                continue;
            set.Remove(old.Path);
            changed = true;
        }
        foreach (var file in desiredByPath.Values)
        {
            var source = Path.Combine(_layout.ProfileRoot(next), file.Source);
            if (!File.Exists(source))
            {
                throw new InvalidDataException(
                    $"Profile '{next}' merge source '{file.Source}' is missing.");
            }
            var target = Path.Combine(game, file.Path);
            if (Directory.Exists(target))
            {
                throw new InvalidOperationException(
                    $"Cannot merge '{file.Path}': the game path is a directory.");
            }
            var exists = File.Exists(target);
            string? currentHash = null;
            if (exists)
            {
                if (IsLink(target))
                {
                    throw new InvalidOperationException(
                        $"Cannot merge '{file.Path}': the game path is a link.");
                }
                if (_options.IsLoaderOwnedFile?.Invoke(file.Path) == true)
                {
                    throw new InvalidOperationException(
                        $"Cannot merge '{file.Path}': it belongs to the installed loader.");
                }
                currentHash = AtomicFile.Sha256File(target);
                if (!string.Equals(currentHash, file.Sha256, StringComparison.Ordinal)
                    && (!oldByPath.TryGetValue(file.Path, out var old)
                        || !string.Equals(currentHash, old.Sha256, StringComparison.Ordinal)))
                {
                    throw new InvalidOperationException(
                        $"Cannot merge '{file.Path}': a file outside this profile is in the way.");
                }
                if (string.Equals(currentHash, file.Sha256, StringComparison.Ordinal))
                    continue;
            }
            using var stream = File.OpenRead(source);
            set.Write(file.Path, stream);
            changed = true;
        }
        if (changed)
            set.Commit();
    }

    private static ProfileFileWrite ProfileDocument(
        string name,
        ProfileDocument document) =>
        new(
            ProfileTarget(name, "profile.json"),
            JsonSerializer.SerializeToUtf8Bytes(document, SafeFiles.JsonOptions));

    private static string ProfileTarget(string name, string relative) =>
        $"profiles/{name}/{relative}";

}
