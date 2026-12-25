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
        var effective = WithActivation(change, _layout, TryRead(change.ProfileName));
        var oldManifest = _options.MergeContent ? ReadMergeManifest(previous) : null;
        var activeAfter = WritesActiveMarker(effective)
            ? change.ProfileName
            : previous;
        var reconcile = _options.MergeContent
            && string.Equals(activeAfter, change.ProfileName, StringComparison.Ordinal);
        string? mergeRoot = null;
        IReadOnlyList<(string Relative, FileTargetSnapshot Snapshot)>? mergeSnapshots = null;
        if (reconcile)
        {
            var plan = BuildMergePlan(change.ProfileName, oldManifest, effective);
            if (plan is { HasChanges: true })
            {
                mergeRoot = plan.Game;
                mergeSnapshots = await CommitMergePlanAsync(plan, ct).ConfigureAwait(false);
            }
        }
        try
        {
            await _writer.ApplyAsync(effective, ct).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            if (mergeSnapshots is not null && mergeRoot is not null)
            {
                try
                {
                    await FileTargetSnapshots.RestoreAsync(
                        mergeRoot, null, mergeSnapshots).ConfigureAwait(false);
                }
                catch (Exception rollbackError)
                {
                    throw new AggregateException(
                        "The profile change failed and its game merge rollback did not complete.",
                        error,
                        rollbackError);
                }
            }
            throw;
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
                _layout.ProfileRoot(name)) { DisplayName = document?.DisplayName ?? name });
        }
        return summaries;
    }

    /// <summary>Creates and records the default profile on first run; returns the active name.</summary>
    /// <returns>The active profile name.</returns>
    public string EnsureDefaultActive()
    {
        ConfinedFileSystem.CreateDirectory(Path.GetFullPath(_layout.LauncherRoot), "profiles");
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
        var previous = ActiveName;
        var activation = ActivationWrites(document);
        var writes = new List<ProfileFileWrite>(activation.Count + 1);
        writes.AddRange(activation);
        writes.Add(new ProfileFileWrite(
            ProfileChange.ActiveProfileTarget,
            Encoding.UTF8.GetBytes(name + Environment.NewLine)));
        var change = new ProfileChange(name, writes, []);
        var adopted = new List<string>();
        var warnings = new List<string>();
        if (_options.MergeContent)
        {
            // ApplyAsync reconciles the game tree before the writer publishes the derived files
            // and the active marker, and rolls the game back if the writer fails.
            Apply(change);
        }
        else
        {
            var rollbackLinks = PrepareAndApplyLinks(game, name, adopt, adopted, warnings);
            try
            {
                Apply(change);
            }
            catch (Exception activationError)
            {
                try
                {
                    rollbackLinks();
                }
                catch (Exception rollbackError)
                {
                    throw new AggregateException(
                        $"Activating profile '{name}' failed and its links were not fully restored.",
                        activationError,
                        rollbackError);
                }
                throw;
            }
        }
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
        var launcherRoot = Path.GetFullPath(_layout.LauncherRoot);
        _ = ConfinedFileSystem.DeleteDirectory(
            launcherRoot,
            RelativeTo(launcherRoot, Path.GetFullPath(root)),
            recursive: true);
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
        var existing = CheckImportTarget(targetName, overwrite);
        return Task.Run(() => ImportFilesCoreAsync(
                targetName,
                document,
                [],
                existing,
                includeSeed: false,
                CancellationToken.None))
            .GetAwaiter()
            .GetResult();
    }

    /// <summary>Imports a profile document and its owned files by staging a complete replacement
    /// directory and swapping it into place. A failure leaves the previous profile untouched.</summary>
    /// <param name="name">The target profile name.</param>
    /// <param name="document">The profile document to store.</param>
    /// <param name="files">Launcher-relative profile file writes, all under the target profile.</param>
    /// <param name="overwrite">Whether an existing inactive profile may be replaced.</param>
    /// <param name="includeSeed">Whether the family's seed files are written before the supplied files.</param>
    /// <param name="ct">Cancellation for the operation.</param>
    /// <returns>The imported profile's summary.</returns>
    public async Task<ProfileSummary> ImportFilesAsync(
        string name,
        ProfileDocument document,
        IReadOnlyList<ProfileFileWrite> files,
        bool overwrite,
        bool includeSeed,
        CancellationToken ct)
    {
        ValidateName(name);
        ValidateDocument(document, name);
        ArgumentNullException.ThrowIfNull(files);
        var existing = CheckImportTarget(name, overwrite);
        return await ImportFilesCoreAsync(
            name, document, files, existing, includeSeed, ct).ConfigureAwait(false);
    }

    private bool CheckImportTarget(string name, bool overwrite)
    {
        var root = _layout.ProfileRoot(name);
        var exists = Directory.Exists(root);
        if (exists && !overwrite)
        {
            throw new InvalidOperationException(
                $"Profile '{name}' already exists. Re-run with --overwrite to replace it.");
        }
        if (exists && string.Equals(ActiveName, name, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Profile '{name}' is active. Switch profiles before importing over it.");
        }
        if (exists && IsLink(root))
        {
            throw new InvalidOperationException(
                $"Profile '{name}' is a symbolic link; refusing to replace it.");
        }
        return exists;
    }

    private async Task<ProfileSummary> ImportFilesCoreAsync(
        string name,
        ProfileDocument document,
        IReadOnlyList<ProfileFileWrite> files,
        bool existed,
        bool includeSeed,
        CancellationToken ct)
    {
        var prefix = $"profiles/{name}/";
        var writes = new List<ProfileFileWrite>(
            files.Count + (includeSeed ? 2 : 1));
        if (includeSeed)
            writes.AddRange(_options.SeedWrites?.Invoke(name) ?? []);
        foreach (var file in files)
        {
            ArgumentNullException.ThrowIfNull(file);
            var relative = PathSafety.Relative(file.RelativePath);
            if (!relative.StartsWith(prefix, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"'{relative}' is outside profile '{name}'.");
            }
            writes.Add(new ProfileFileWrite(relative, file.Content));
        }
        writes.Add(ProfileDocument(name, document with { Name = name }));
        var change = new ProfileChange(name, writes, []);
        var launcherRoot = Path.GetFullPath(_layout.LauncherRoot);
        var stagingName = ".profile-staging-" + Guid.NewGuid().ToString("N");
        var stagingBase = Path.Combine(launcherRoot, stagingName);
        var preserveStaging = false;
        try
        {
            var stageLayout = new LoaderLayout(stagingBase, _layout.GameDirectory);
            var effective = WithActivation(change, stageLayout, previous: null);
            ConfinedFileSystem.CreateDirectory(launcherRoot, stagingName);
            EnsureProfileDirectoriesOnly(stageLayout.ProfileRoot(name));
            using (var set = new ConfinedFileSet(stagingBase))
            {
                var staged = new Dictionary<string, byte[]>(StringComparer.Ordinal);
                foreach (var write in effective.Writes)
                {
                    var relative = PathSafety.Relative(write.RelativePath);
                    if (!relative.StartsWith(prefix, StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException(
                            $"'{relative}' is outside profile '{name}'.");
                    }
                    staged[relative] = write.Content;
                }
                foreach (var (relative, content) in staged)
                    set.Write(relative, content);
                await set.CommitAsync(ct).ConfigureAwait(false);
            }
            var stagedRoot = stageLayout.ProfileRoot(name);
            if (!File.Exists(Path.Combine(stagedRoot, "profile.json")))
            {
                throw new InvalidDataException(
                    $"The staged profile '{name}' did not produce profile.json.");
            }
            ConfinedFileSystem.CreateDirectory(launcherRoot, "profiles");
            var root = _layout.ProfileRoot(name);
            var profileRelative = RelativeTo(launcherRoot, Path.GetFullPath(root));
            var stagedProfileRelative = RelativeTo(
                launcherRoot, Path.GetFullPath(stagedRoot));
            var nowExists = Directory.Exists(root);
            if (nowExists && !existed)
            {
                throw new InvalidOperationException(
                    $"Profile '{name}' already exists. Re-run with --overwrite to replace it.");
            }
            if (nowExists && string.Equals(ActiveName, name, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Profile '{name}' is active. Switch profiles before importing over it.");
            }
            if (nowExists && IsLink(root))
            {
                throw new InvalidOperationException(
                    $"Profile '{name}' is a symbolic link; refusing to replace it.");
            }
            if (nowExists)
            {
                var backup = Path.Combine(stagingBase, "previous");
                var backupRelative = $"{stagingName}/previous";
                ConfinedFileSystem.MoveDirectory(
                    launcherRoot,
                    profileRelative,
                    launcherRoot,
                    backupRelative,
                    replace: false);
                try
                {
                    ConfinedFileSystem.MoveDirectory(
                        launcherRoot,
                        stagedProfileRelative,
                        launcherRoot,
                        profileRelative,
                        replace: false);
                }
                catch (Exception swapError)
                {
                    try
                    {
                        ConfinedFileSystem.MoveDirectory(
                            launcherRoot,
                            backupRelative,
                            launcherRoot,
                            profileRelative,
                            replace: false);
                    }
                    catch (Exception restoreError)
                    {
                        preserveStaging = true;
                        throw new AggregateException(
                            $"Replacing profile '{name}' failed and its backup was not restored. "
                            + $"The previous profile is at '{backup}'.",
                            swapError,
                            restoreError);
                    }
                    throw;
                }
            }
            else
            {
                ConfinedFileSystem.MoveDirectory(
                    launcherRoot,
                    stagedProfileRelative,
                    launcherRoot,
                    profileRelative,
                    replace: false);
            }
            try
            {
                _ = ConfinedFileSystem.DeleteDirectory(
                    launcherRoot, stagingName, recursive: true);
            }
            catch (Exception exception) when (exception is IOException
                or UnauthorizedAccessException
                or PathSafetyException)
            {
                // The new profile is already in place; a leftover hidden backup hurts nothing.
            }
            var saved = Read(name);
            return new ProfileSummary(
                name,
                string.Equals(ActiveName, name, StringComparison.Ordinal),
                saved.Packages.Count,
                saved.Packages.Count(package => package.Enabled),
                root);
        }
        finally
        {
            if (!preserveStaging)
            {
                try
                {
                    _ = ConfinedFileSystem.DeleteDirectory(
                        launcherRoot, stagingName, recursive: true);
                }
                catch (Exception exception) when (exception is IOException
                    or UnauthorizedAccessException
                    or PathSafetyException)
                {
                }
            }
        }
    }

    /// <summary>Enables or disables packages, refusing to orphan enabled dependents without force.</summary>
    /// <param name="tokens">Keys, full names or unique bare names.</param>
    /// <param name="enabled">Whether to enable or disable.</param>
    /// <param name="force">Whether to change enabled dependents too.</param>
    /// <returns>The changed packages and any dependents changed with them.</returns>
    public ToggleResult SetEnabled(
        IReadOnlyList<string> tokens,
        bool enabled,
        bool force) =>
        SetEnabled(EnsureDefaultActive(), tokens, enabled, force);

    /// <summary>Enables or disables packages in one named profile.</summary>
    /// <param name="profileName">The profile directory name.</param>
    /// <param name="tokens">Keys, full names or unique bare names.</param>
    /// <param name="enabled">Whether to enable or disable.</param>
    /// <param name="force">Whether to change enabled dependents too.</param>
    /// <returns>The changed packages and any dependents changed with them.</returns>
    public ToggleResult SetEnabled(
        string profileName,
        IReadOnlyList<string> tokens,
        bool enabled,
        bool force)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        ValidateName(profileName);
        var document = Read(profileName);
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
        var launcherRoot = Path.GetFullPath(_layout.LauncherRoot);
        DeleteEmptyDirectories(
            launcherRoot,
            RelativeTo(launcherRoot, Path.GetFullPath(root)));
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
    public IReadOnlyList<string> SetLoadOrder(IReadOnlyList<string> entryIds) =>
        SetLoadOrder(EnsureDefaultActive(), entryIds);

    /// <summary>Replaces one named profile's load order.</summary>
    /// <param name="profileName">The profile directory name.</param>
    /// <param name="entryIds">Enabled package keys, full names or unique bare names.</param>
    /// <returns>The stored order.</returns>
    public IReadOnlyList<string> SetLoadOrder(
        string profileName,
        IReadOnlyList<string> entryIds)
    {
        ArgumentNullException.ThrowIfNull(entryIds);
        ValidateName(profileName);
        var document = Read(profileName);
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

    private enum LinkActionKind
    {
        Create,
        ReplaceLink,
        EmptyDirectory,
        Adopt,
        Keep,
    }

    private sealed record LinkAction(
        string Content,
        string Target,
        string TargetRelative,
        string ProfileDirectory,
        string ProfileRelative,
        LinkActionKind Kind,
        string? PreviousLinkTarget,
        List<(string SourceRelative, string DestinationRelative)>? Moves = null);

    private Action PrepareAndApplyLinks(
        string game,
        string name,
        bool adopt,
        List<string> adopted,
        List<string> warnings)
    {
        var gameRoot = Path.GetFullPath(game);
        var launcherRoot = Path.GetFullPath(_layout.LauncherRoot);
        var actions = new List<LinkAction>(_contentDirectories.Count);
        foreach (var content in _contentDirectories)
        {
            var profileDirectory = Path.GetFullPath(Path.Combine(
                _layout.ProfileRoot(name), _contentRoot, content));
            var target = Path.GetFullPath(Path.Combine(game, _contentRoot, content));
            var targetRelative = RelativeTo(gameRoot, target);
            var profileRelative = RelativeTo(launcherRoot, profileDirectory);
            if (_linker.IsLink(target))
            {
                var current = _linker.LinkTarget(target);
                if (current is not null
                    && string.Equals(
                        Path.TrimEndingDirectorySeparator(current),
                        Path.TrimEndingDirectorySeparator(profileDirectory),
                        StringComparison.Ordinal))
                {
                    actions.Add(new LinkAction(
                        content,
                        target,
                        targetRelative,
                        profileDirectory,
                        profileRelative,
                        LinkActionKind.Keep,
                        current));
                    continue;
                }
                actions.Add(new LinkAction(
                    content,
                    target,
                    targetRelative,
                    profileDirectory,
                    profileRelative,
                    LinkActionKind.ReplaceLink,
                    current));
            }
            else if (Directory.Exists(target))
            {
                var entries = Directory.EnumerateFileSystemEntries(target).Any();
                if (entries)
                {
                    if (!adopt
                        && !(_options.IsManagedContentDirectory?.Invoke(target) ?? false))
                    {
                        throw new InvalidOperationException(
                            $"'{target}' already contains files this launcher does not manage. "
                            + "Re-run with --adopt to move them into the profile first.");
                    }
                    actions.Add(new LinkAction(
                        content,
                        target,
                        targetRelative,
                        profileDirectory,
                        profileRelative,
                        LinkActionKind.Adopt,
                        null,
                        []));
                }
                else
                {
                    actions.Add(new LinkAction(
                        content,
                        target,
                        targetRelative,
                        profileDirectory,
                        profileRelative,
                        LinkActionKind.EmptyDirectory,
                        null));
                }
            }
            else if (File.Exists(target))
            {
                throw new InvalidOperationException(
                    $"'{target}' is a file, not a directory that can be linked.");
            }
            else
            {
                actions.Add(new LinkAction(
                    content,
                    target,
                    targetRelative,
                    profileDirectory,
                    profileRelative,
                    LinkActionKind.Create,
                    null));
            }
        }

        var applied = new List<LinkAction>(actions.Count);
        try
        {
            if (_contentRoot.Length > 0)
                ConfinedFileSystem.CreateDirectory(gameRoot, _contentRoot);
            foreach (var action in actions)
            {
                ConfinedFileSystem.CreateDirectory(launcherRoot, action.ProfileRelative);
                if (action.Kind == LinkActionKind.Keep)
                    continue;
                applied.Add(action);
                if (action.Kind == LinkActionKind.ReplaceLink)
                    _linker.RemoveLink(gameRoot, action.Target);
                else if (action.Kind == LinkActionKind.EmptyDirectory)
                    _ = ConfinedFileSystem.DeleteDirectory(
                        gameRoot, action.TargetRelative, recursive: false);
                else if (action.Kind == LinkActionKind.Adopt)
                {
                    Adopt(
                        gameRoot,
                        action.TargetRelative,
                        launcherRoot,
                        action.ProfileRelative,
                        name,
                        action.Content,
                        adopted,
                        warnings,
                        action.Moves);
                }
                _linker.CreateLink(gameRoot, action.Target, action.ProfileDirectory);
                var verified = _linker.LinkTarget(action.Target);
                if (verified is null && !Directory.Exists(action.Target))
                {
                    throw new InvalidOperationException(
                        $"Could not verify the link at '{action.Target}'.");
                }
            }
        }
        catch (Exception activationError)
        {
            try
            {
                RollbackLinks(applied, gameRoot, launcherRoot);
            }
            catch (Exception rollbackError)
            {
                throw new AggregateException(
                    $"Activating profile '{name}' failed and its links were not fully restored.",
                    activationError,
                    rollbackError);
            }
            throw;
        }
        return () => RollbackLinks(applied, gameRoot, launcherRoot);
    }

    private void RollbackLinks(
        IReadOnlyList<LinkAction> applied,
        string gameRoot,
        string launcherRoot)
    {
        var errors = new List<Exception>();
        for (var index = applied.Count - 1; index >= 0; index--)
        {
            var action = applied[index];
            try
            {
                if (_linker.IsLink(action.Target))
                    _linker.RemoveLink(gameRoot, action.Target);
                switch (action.Kind)
                {
                    case LinkActionKind.ReplaceLink:
                        if (action.PreviousLinkTarget is not null)
                        {
                            _linker.CreateLink(
                                gameRoot,
                                action.Target,
                                action.PreviousLinkTarget);
                        }
                        break;
                    case LinkActionKind.EmptyDirectory:
                        ConfinedFileSystem.CreateDirectory(gameRoot, action.TargetRelative);
                        break;
                    case LinkActionKind.Adopt:
                        ConfinedFileSystem.CreateDirectory(gameRoot, action.TargetRelative);
                        if (action.Moves is not null)
                        {
                            for (var move = action.Moves.Count - 1; move >= 0; move--)
                            {
                                var (source, destination) = action.Moves[move];
                                var current = PathSafety.CombineWithin(
                                    launcherRoot, destination);
                                if (!File.Exists(current))
                                    continue;
                                var parent = ParentRelative(source);
                                if (parent.Length > 0)
                                {
                                    ConfinedFileSystem.CreateDirectory(
                                        gameRoot, parent);
                                }
                                ConfinedFileSystem.MoveFile(
                                    launcherRoot,
                                    destination,
                                    gameRoot,
                                    source,
                                    replace: false);
                            }
                            DeleteEmptyDirectories(launcherRoot, action.ProfileRelative);
                        }
                        break;
                    case LinkActionKind.Create:
                        break;
                    case LinkActionKind.Keep:
                        break;
                }
            }
            catch (Exception exception) when (exception is IOException
                or UnauthorizedAccessException
                or InvalidOperationException
                or PathSafetyException)
            {
                errors.Add(exception);
            }
        }
        if (errors.Count > 0)
            throw new AggregateException("Not every activation link was rolled back.", errors);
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
        string gameRoot,
        string sourceRelative,
        string launcherRoot,
        string destinationRelative,
        string profile,
        string content,
        List<string> adopted,
        List<string> warnings,
        List<(string SourceRelative, string DestinationRelative)>? moves = null)
    {
        var source = PathSafety.CombineWithin(gameRoot, sourceRelative);
        var destination = PathSafety.CombineWithin(launcherRoot, destinationRelative);
        var backupRoot = Path.Combine(
            launcherRoot,
            "backups",
            $"adopt-{profile}-{content}-{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}");
        foreach (var file in EnumerateFilesWithoutLinks(source))
        {
            var relative = Path.GetRelativePath(source, file);
            var normalized = relative.Replace('\\', '/');
            var sourceFile = sourceRelative + "/" + normalized;
            var target = Path.Combine(destination, relative);
            var targetRelative = destinationRelative + "/" + normalized;
            if (!File.Exists(target))
            {
                var parent = ParentRelative(targetRelative);
                if (parent.Length > 0)
                    ConfinedFileSystem.CreateDirectory(launcherRoot, parent);
                ConfinedFileSystem.MoveFile(
                    gameRoot,
                    sourceFile,
                    launcherRoot,
                    targetRelative,
                    replace: false);
                moves?.Add((sourceFile, targetRelative));
                adopted.Add($"{content}/{normalized}");
                continue;
            }
            var backup = Path.Combine(backupRoot, relative);
            var backupRelative = RelativeTo(launcherRoot, backup);
            var backupParent = ParentRelative(backupRelative);
            if (backupParent.Length > 0)
                ConfinedFileSystem.CreateDirectory(launcherRoot, backupParent);
            ConfinedFileSystem.MoveFile(
                gameRoot,
                sourceFile,
                launcherRoot,
                backupRelative,
                replace: false);
            moves?.Add((sourceFile, backupRelative));
            warnings.Add(
                $"Kept existing {content}/{normalized}; the game copy is in {backup}.");
        }
        DeleteEmptyDirectories(gameRoot, sourceRelative);
        if (Directory.Exists(source) && !Directory.EnumerateFileSystemEntries(source).Any())
        {
            _ = ConfinedFileSystem.DeleteDirectory(
                gameRoot, sourceRelative, recursive: false);
        }
    }

    private static string RelativeTo(string root, string path)
    {
        var rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var full = Path.GetFullPath(path);
        if (!PathSafety.IsWithin(rootFull, full)
            || string.Equals(rootFull, full, StringComparison.Ordinal))
        {
            throw new PathSafetyException($"'{path}' is outside '{root}'.");
        }
        var relative = Path.GetRelativePath(rootFull, full).Replace('\\', '/');
        return PathSafety.Relative(relative);
    }

    private static string ParentRelative(string relative)
    {
        var slash = relative.LastIndexOf('/');
        return slash < 0 ? string.Empty : relative[..slash];
    }

    private static void DeleteEmptyDirectories(string root, string relativeRoot)
    {
        var fullRoot = Path.GetFullPath(root);
        var targetRoot = PathSafety.CombineWithin(fullRoot, relativeRoot);
        if (!Directory.Exists(targetRoot))
            return;
        var directories = new List<string>();
        var pending = new Stack<string>();
        pending.Push(targetRoot);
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
                _ = ConfinedFileSystem.DeleteDirectory(
                    fullRoot,
                    RelativeTo(fullRoot, directory),
                    recursive: false);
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

    private static bool IsLink(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                return true;
        }
        catch (FileNotFoundException)
        {
        }
        catch (DirectoryNotFoundException)
        {
        }

        try
        {
            return new FileInfo(path).LinkTarget is not null
                || new DirectoryInfo(path).LinkTarget is not null;
        }
        catch (IOException)
        {
            return false;
        }
    }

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
        var launcherRoot = Path.GetFullPath(_layout.LauncherRoot);
        var relativeRoot = RelativeTo(launcherRoot, Path.GetFullPath(root));
        foreach (var content in _contentDirectories)
        {
            var relative = _contentRoot.Length == 0
                ? $"{relativeRoot}/{content}"
                : $"{relativeRoot}/{_contentRoot}/{content}";
            ConfinedFileSystem.CreateDirectory(launcherRoot, relative);
        }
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
    private ProfileChange WithActivation(
        ProfileChange change,
        LoaderLayout layout,
        ProfileDocument? previous)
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
            layout,
            normalized,
            previous,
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
        ProfileMergeManifest? manifest;
        try
        {
            manifest = SafeFiles.ReadJson<ProfileMergeManifest>(path);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException(
                $"Profile '{profile}' merge manifest is not readable JSON.",
                exception);
        }
        return ValidateMergeManifest(profile, manifest);
    }

    private static ProfileMergeManifest ValidateMergeManifest(
        string profile,
        ProfileMergeManifest? manifest)
    {
        if (manifest is null)
        {
            throw new InvalidDataException(
                $"Profile '{profile}' merge manifest is not readable JSON.");
        }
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

    private static bool WritesActiveMarker(ProfileChange change) =>
        change.Writes.Any(candidate => string.Equals(
            candidate.RelativePath,
            ProfileChange.ActiveProfileTarget,
            StringComparison.Ordinal));

    private ProfileMergeManifest? DesiredMergeManifest(string next, ProfileChange effective)
    {
        var manifestTarget = ProfileTarget(next, MergeManifestRelative);
        var write = effective.Writes.LastOrDefault(candidate => string.Equals(
            candidate.RelativePath,
            manifestTarget,
            StringComparison.Ordinal));
        if (write is not null)
        {
            ProfileMergeManifest? manifest;
            try
            {
                manifest = JsonSerializer.Deserialize<ProfileMergeManifest>(
                    write.Content,
                    SafeFiles.JsonOptions);
            }
            catch (JsonException exception)
            {
                throw new InvalidDataException(
                    $"Profile '{next}' merge manifest is not readable JSON.",
                    exception);
            }
            return ValidateMergeManifest(next, manifest);
        }
        return ReadMergeManifest(next);
    }

    private sealed record MergeWrite(string Path, byte[]? Bytes, string? SourcePath);

    private sealed record MergePlan(
        string Game,
        IReadOnlyList<string> Deletes,
        IReadOnlyList<MergeWrite> Writes)
    {
        public bool HasChanges => Deletes.Count > 0 || Writes.Count > 0;
    }

    private MergePlan? BuildMergePlan(
        string next,
        ProfileMergeManifest? oldManifest,
        ProfileChange effective)
    {
        if (_layout.GameDirectory is not { } game || !Directory.Exists(game))
            return null;
        var desired = DesiredMergeManifest(next, effective);
        var desiredByPath = (desired?.Files ?? [])
            .ToDictionary(file => file.Path, StringComparer.Ordinal);
        var oldByPath = (oldManifest?.Files ?? [])
            .ToDictionary(file => file.Path, StringComparer.Ordinal);
        var prefix = $"profiles/{next}/";
        var deleted = effective.Deletes
            .Select(deletion => deletion.Path)
            .ToHashSet(StringComparer.Ordinal);
        var pending = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var write in effective.Writes)
        {
            if (!write.RelativePath.StartsWith(prefix, StringComparison.Ordinal)
                || deleted.Contains(write.RelativePath))
            {
                continue;
            }
            pending[write.RelativePath[prefix.Length..]] = write.Content;
        }
        var deletes = new List<string>();
        foreach (var old in oldByPath.Values)
        {
            if (desiredByPath.ContainsKey(old.Path))
                continue;
            var target = PathSafety.CombineWithin(game, old.Path);
            if (!File.Exists(target) || IsLink(target))
                continue;
            if (_options.IsLoaderOwnedFile?.Invoke(old.Path) == true)
                continue;
            if (!string.Equals(
                    AtomicFile.Sha256File(target), old.Sha256, StringComparison.Ordinal))
                continue;
            deletes.Add(old.Path);
        }
        var writes = new List<MergeWrite>(desiredByPath.Count);
        foreach (var file in desiredByPath.Values)
        {
            pending.TryGetValue(file.Source, out var pendingBytes);
            string? source = null;
            if (pendingBytes is null)
            {
                source = PathSafety.CombineWithin(_layout.ProfileRoot(next), file.Source);
                if (!File.Exists(source))
                {
                    throw new InvalidDataException(
                        $"Profile '{next}' merge source '{file.Source}' is missing.");
                }
                if (IsLink(source))
                {
                    throw new InvalidDataException(
                        $"Profile '{next}' merge source '{file.Source}' is a symbolic link.");
                }
            }
            var target = PathSafety.CombineWithin(game, file.Path);
            if (Directory.Exists(target))
            {
                throw new InvalidOperationException(
                    $"Cannot merge '{file.Path}': the game path is a directory.");
            }
            if (IsLink(target))
            {
                throw new InvalidOperationException(
                    $"Cannot merge '{file.Path}': the game path is a link.");
            }
            if (File.Exists(target))
            {
                if (_options.IsLoaderOwnedFile?.Invoke(file.Path) == true)
                {
                    throw new InvalidOperationException(
                        $"Cannot merge '{file.Path}': it belongs to the installed loader.");
                }
                var currentHash = AtomicFile.Sha256File(target);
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
            writes.Add(new MergeWrite(file.Path, pendingBytes, source));
        }
        return new MergePlan(game, deletes, writes);
    }

    private async Task<IReadOnlyList<(string Relative, FileTargetSnapshot Snapshot)>>
        CommitMergePlanAsync(MergePlan plan, CancellationToken ct)
    {
        var snapshots = new List<(string Relative, FileTargetSnapshot Snapshot)>(
            plan.Deletes.Count + plan.Writes.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var relative in plan.Deletes.Concat(plan.Writes.Select(write => write.Path)))
        {
            if (seen.Add(relative))
                snapshots.Add((relative, FileTargetSnapshots.Capture(plan.Game, relative)));
        }
        using var set = new ConfinedFileSet(plan.Game);
        foreach (var relative in plan.Deletes)
            set.Remove(relative);
        foreach (var write in plan.Writes)
        {
            if (write.Bytes is not null)
            {
                set.Write(write.Path, write.Bytes);
            }
            else
            {
                using var stream = File.OpenRead(write.SourcePath!);
                set.Write(write.Path, stream);
            }
        }
        try
        {
            await set.CommitAsync(ct).ConfigureAwait(false);
        }
        catch (Exception commitError)
        {
            try
            {
                await FileTargetSnapshots.RestoreAsync(plan.Game, null, snapshots)
                    .ConfigureAwait(false);
            }
            catch (Exception rollbackError)
            {
                throw new AggregateException(
                    "The game merge failed and its rollback did not complete.",
                    commitError,
                    rollbackError);
            }
            throw;
        }
        return snapshots;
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
