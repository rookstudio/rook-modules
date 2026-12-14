using System.Text.Json;
using Re.GameKit;

namespace Re.GameFamilies.Loaders;

/// <summary>Installs, inspects and removes a loader pack through a closed allowlist. Every written
/// file is recorded
/// with its SHA-256; removal deletes only files whose bytes still match that record and whose path
/// is on the declared allowlist. Installation stages the complete file set in a hidden directory
/// under the game root, verifies it, and only then commits, so a crash before the commit leaves the
/// previous loader and manifest intact. Inspect verifies the recorded bytes and detects unrecorded
/// files under the loader-owned directories. The loader core and root files stay in the game
/// directory; content directories belong to the profile store.</summary>
public sealed class LoaderInstaller
{
    /// <summary>The hidden directory under the game root that holds a staged installation.</summary>
    internal const string StagingDirectoryName = ".relauncher-loader-staging";

    /// <summary>The launcher-owned file that records an installation in flight.</summary>
    internal const string TransactionFileName = "loader-transaction.json";

    /// <summary>The launcher-owned file that holds the per-game cross-process operation lock.</summary>
    internal const string LockFileName = "loader-operation.lock";

    private readonly LoaderLayout _layout;
    private readonly LoaderOptions _options;
    private readonly Func<bool> _isGameRunning;
    private readonly Dictionary<string, string> _allowed;

    /// <summary>Creates a loader over one layout and one closed pack declaration.</summary>
    /// <param name="layout">The launcher and game directories.</param>
    /// <param name="options">The pack's display name, wrapper, exact allowlist and required
    /// preloader.</param>
    public LoaderInstaller(LoaderLayout layout, LoaderOptions options)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(options);
        _layout = layout;
        _options = options;
        _isGameRunning = options.IsGameRunning;
        _allowed = options.AllowedPaths.ToDictionary(
            path => path,
            path => path,
            StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(options.PreloaderRelativePath))
        {
            throw new ArgumentException(
                "The loader preloader path is required.",
                nameof(options));
        }
        var preloader = Normalize(options.PreloaderRelativePath);
        if (!_allowed.ContainsKey(preloader))
        {
            throw new ArgumentException(
                $"The preloader path '{options.PreloaderRelativePath}' is not on the loader "
                + "allowlist.",
                nameof(options));
        }
    }

    /// <summary>The layout this loader writes into.</summary>
    public LoaderLayout Layout => _layout;

    /// <summary>The closed pack declaration this loader applies.</summary>
    public LoaderOptions Options => _options;

    /// <summary>Where an installation in flight is recorded.</summary>
    private string TransactionFile => Path.Combine(_layout.LauncherRoot, TransactionFileName);

    /// <summary>Where the per-game operation lock lives.</summary>
    internal string LockFile => Path.Combine(_layout.LauncherRoot, LockFileName);

    /// <summary>The hidden staging root inside one game install.</summary>
    internal static string StagingDirectory(string game) =>
        Path.Combine(game, StagingDirectoryName);

    /// <summary>The unique staging directory one transaction owns.</summary>
    internal static string StagingDirectory(string game, string stagingId)
    {
        if (!Guid.TryParseExact(stagingId, "N", out _))
        {
            throw new InvalidDataException(
                $"The loader staging id '{stagingId}' is not a valid operation id.");
        }
        return SafeFiles.CombineChecked(StagingDirectory(game), stagingId);
    }

    private GameOperationLock AcquireOperationLock() => GameOperationLock.Acquire(LockFile);

    private Task<GameOperationLock> AcquireOperationLockAsync(CancellationToken ct) =>
        GameOperationLock.AcquireAsync(LockFile, ct);

    /// <summary>Reconciles an interrupted installation, then reads the current loader state. The
    /// recorded files are hashed and the loader-owned directories are scanned, so a tampered or
    /// half-removed loader never reports as installed.</summary>
    public LoaderState Inspect()
    {
        ValidateConfiguration();
        if (_layout.GameDirectory is not { } game)
        {
            return new LoaderState(
                false,
                $"{_options.DisplayName} is not installed; the loader has no game directory.",
                null,
                0,
                false,
                false,
                false);
        }

        using var operation = AcquireOperationLock();
        if (!_isGameRunning())
            Recover(game);
        return InspectCore(game);
    }

    private LoaderState InspectCore(string game)
    {
        var manifest = ReadManifest();
        var manifestPresent = manifest is not null;
        var manifestUsable = manifest is { Files: not null }
            && manifest.Files.All(file => file is not null
                && !string.IsNullOrEmpty(file.Path)
                && !string.IsNullOrEmpty(file.Sha256)
                && SafeFiles.IsSafeRelative(file.Path));
        var preloader = SafeCombine(game, _options.PreloaderRelativePath);
        var preloaderPresent = File.Exists(preloader);
        var missingTopLevel = _options.TopLevelFiles
            .FirstOrDefault(file => !File.Exists(SafeCombine(game, file)));
        var topLevelPresent = missingTopLevel is null;

        var missing = new List<string>();
        var tampered = new List<string>();
        var extra = new List<string>();
        var integrity = LoaderIntegrity.None;
        if (manifest is not null && !manifestUsable)
        {
            integrity |= LoaderIntegrity.Tampered;
        }
        else if (manifest is not null)
        {
            foreach (var file in manifest.Files ?? [])
            {
                // BepInEx rewrites its config on first launch; it is user state, not loader
                // integrity. An old manifest may still carry it.
                if (string.Equals(file.Path, ManagedConfigPath, StringComparison.Ordinal))
                    continue;
                if (!_allowed.ContainsKey(file.Path))
                {
                    tampered.Add(file.Path);
                    continue;
                }
                if (IsUnderLink(game, file.Path))
                    continue;
                var path = SafeCombine(game, file.Path);
                if (!File.Exists(path))
                    missing.Add(file.Path);
                else if (!string.Equals(
                        SafeFiles.Sha256(path),
                        file.Sha256,
                        StringComparison.Ordinal))
                    tampered.Add(file.Path);
            }

            var managed = (manifest.Files ?? [])
                .Select(file => file.Path)
                .Append(ManagedConfigPath)
                .ToHashSet(StringComparer.Ordinal);
            extra = UnknownFiles(game, managed)
                .Where(relative => !IsUnderLink(game, relative)
                    && !IsLink(SafeCombine(game, relative))
                    && !(_options.IsManagedExtra?.Invoke(relative) ?? false))
                .Distinct(StringComparer.Ordinal)
                .OrderBy(relative => relative, StringComparer.Ordinal)
                .ToList();

            if (missing.Count > 0)
                integrity |= LoaderIntegrity.Missing;
            if (tampered.Count > 0)
                integrity |= LoaderIntegrity.Tampered;
            if (extra.Count > 0)
                integrity |= LoaderIntegrity.Extra;
            if (integrity == LoaderIntegrity.None)
                integrity = LoaderIntegrity.Verified;
        }

        var installed = preloaderPresent
            && topLevelPresent
            && manifestPresent
            && manifestUsable
            && missing.Count == 0
            && tampered.Count == 0;
        string detail;
        if (installed)
        {
            detail = extra.Count == 0
                ? $"{_options.DisplayName} is installed and ready to load mods."
                : $"{_options.DisplayName} is installed; {extra.Count} extra file(s) under the "
                    + "loader directories were not installed by this launcher.";
        }
        else if (!manifestPresent)
        {
            detail = "The loader manifest is missing.";
        }
        else if (!manifestUsable)
        {
            detail = "The loader manifest cannot be read.";
        }
        else if (!preloaderPresent)
        {
            detail = $"{_options.PreloaderRelativePath} is missing.";
        }
        else if (missingTopLevel is not null)
        {
            detail = $"{missingTopLevel} is missing.";
        }
        else if (missing.Count > 0)
        {
            detail = $"{missing.Count} loader file(s) are missing.";
        }
        else
        {
            detail = $"{tampered.Count} loader file(s) changed after installation.";
        }
        return new LoaderState(
            installed,
            detail,
            manifest?.Version,
            manifest?.Files?.Count ?? 0,
            preloaderPresent,
            topLevelPresent,
            manifestPresent)
        {
            Integrity = integrity,
            MissingFiles = missing,
            TamperedFiles = tampered,
            ExtraFiles = extra,
        };
    }

    /// <summary>Installs loader files from the pack zip, stripping its wrapper directory. The
    /// archive's file set after root documentation filtering must equal the declared allowlist
    /// exactly.</summary>
    /// <param name="zip">The complete pack archive.</param>
    /// <param name="version">The pack version recorded in the manifest.</param>
    /// <param name="force">Whether to reinstall even when the same version is present.</param>
    /// <param name="ct">Cancellation for writes.</param>
    public async Task<LoaderInstallResult> InstallAsync(
        byte[] zip,
        string? version,
        bool force,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(zip);
        ValidateConfiguration();
        if (_layout.GameDirectory is not { } game || !Directory.Exists(game))
        {
            throw new InvalidOperationException(
                $"{_options.DisplayName} is not installed; the loader has no game directory.");
        }
        if (_isGameRunning())
        {
            throw new InvalidOperationException(
                $"{_options.DisplayName} is running. Close the game before installing the loader.");
        }

        using var operation = await AcquireOperationLockAsync(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (_isGameRunning())
        {
            throw new InvalidOperationException(
                $"{_options.DisplayName} is running. Close the game before installing the loader.");
        }
        LoaderState current;
        try
        {
            Recover(game);
            current = InspectCore(game);
        }
        catch (InvalidDataException)
        {
            // A saved commit that can no longer be verified cannot be completed. A fresh install
            // replaces every loader file and record, so discard only this transaction's staging
            // and inspect the clean state.
            DiscardInterrupted(game);
            Recover(game);
            current = InspectCore(game);
        }
        if (!force && current.Installed && version is not null
            && string.Equals(current.Version, version, StringComparison.Ordinal))
        {
            return new LoaderInstallResult(current, 0, 0, []) { AlreadyInstalled = true };
        }

        var entries = ArchiveReader.StripPrefix(
                ArchiveReader.Read(zip),
                _options.LoaderName)
            .Where(entry => !ArchiveReader.IsRootDocumentation(entry.Path))
            .ToArray();
        ArchiveReader.RequireFiles(entries);

        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (entry.IsDirectory)
                continue;
            if (!_allowed.TryGetValue(entry.Path, out var canonical))
            {
                throw new InvalidDataException(
                    $"The loader archive contains '{entry.Path}', which is not on the allowlist.");
            }
            if (!files.TryAdd(canonical, entry.Content))
            {
                throw new InvalidDataException(
                    $"The loader archive contains '{entry.Path}' more than once.");
            }
        }

        RequireExactFileSet(files.Keys);
        var preloader = Normalize(_options.PreloaderRelativePath);
        if (!_allowed.TryGetValue(preloader, out var canonicalPreloader)
            || !files.ContainsKey(canonicalPreloader))
        {
            throw new InvalidDataException(
                $"The archive is not a usable loader pack: {_options.PreloaderRelativePath} "
                + "is absent.");
        }

        foreach (var relative in files.Keys)
        {
            _ = SafeFiles.CombineChecked(game, relative);
            RefuseLinkedParent(game, relative);
        }

        var warnings = new List<string>();
        var previous = ReadManifest();
        var previousFiles = previous?.Files ?? Array.Empty<LoaderFile>();
        var managed = previousFiles
            .Where(file => file is not null)
            .Select(file => _allowed.TryGetValue(file.Path, out var canonical)
                ? canonical
                : file.Path)
            .Append(ManagedConfigPath)
            .ToHashSet(StringComparer.Ordinal);
        var unknown = UnknownFiles(game, managed)
            .Where(relative => !(_options.IsManagedExtra?.Invoke(relative) ?? false))
            .ToList();
        if (unknown.Count > 0 && !force)
        {
            var sample = string.Join(", ", unknown.Take(3));
            throw new InvalidOperationException(
                $"{_options.DisplayName} already has loader files this launcher did not install "
                + $"({sample}). Re-run with --force to take ownership.");
        }

        var deletions = new List<LoaderFile>();
        foreach (var file in previousFiles)
        {
            if (file is null || files.ContainsKey(file.Path)
                || string.Equals(file.Path, ManagedConfigPath, StringComparison.Ordinal))
            {
                continue;
            }
            if (!_allowed.ContainsKey(file.Path))
            {
                warnings.Add(
                    $"Kept {file.Path}; the previous manifest names a path outside the "
                    + "allowlist.");
                continue;
            }
            if (IsUnderLink(game, file.Path))
            {
                warnings.Add($"Kept {file.Path}; it is inside an active profile link.");
                continue;
            }
            var path = SafeFiles.CombineChecked(game, file.Path);
            if (!File.Exists(path))
                continue;
            if (string.Equals(
                    SafeFiles.Sha256(path),
                    file.Sha256,
                    StringComparison.Ordinal))
            {
                deletions.Add(file);
            }
            else
            {
                warnings.Add($"Kept changed file {file.Path}.");
            }
        }

        var written = files
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => new LoaderFile(pair.Key, SafeFiles.Sha256(pair.Value)))
            .ToList();
        var manifest = new LoaderManifest(written) { Version = version };
        await StageAsync(game, files, manifest, deletions, ct).ConfigureAwait(false);
        return new LoaderInstallResult(InspectCore(game), written.Count, deletions.Count, warnings);
    }

    /// <summary>Deletes only files that are both on the allowlist and whose hash still matches the
    /// recorded installation. A manifest entry outside the allowlist is left untouched.</summary>
    /// <param name="ct">Cancellation for the manifest removal.</param>
    public async Task<LoaderRemoval> RemoveAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ValidateConfiguration();
        if (_layout.GameDirectory is not { } game)
        {
            throw new InvalidOperationException(
                $"{_options.DisplayName} is not installed; there is no loader to remove.");
        }
        if (_isGameRunning())
        {
            throw new InvalidOperationException(
                $"{_options.DisplayName} is running. Close the game before removing the loader.");
        }
        using var operation = await AcquireOperationLockAsync(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (_isGameRunning())
        {
            throw new InvalidOperationException(
                $"{_options.DisplayName} is running. Close the game before removing the loader.");
        }
        Recover(game);
        var manifest = ReadManifest()
            ?? throw new InvalidOperationException(
                "No loader manifest was recorded; this launcher has no loader files to remove.");

        var kept = new List<string>();
        var warnings = new List<string>();
        var deleted = 0;
        foreach (var file in manifest.Files)
        {
            if (!_allowed.ContainsKey(file.Path))
            {
                warnings.Add(
                    $"Skipped {file.Path}; the manifest names a path outside the allowlist.");
                continue;
            }
            if (IsUnderLink(game, file.Path))
            {
                kept.Add(file.Path + " (active profile)");
                continue;
            }
            var path = SafeFiles.CombineChecked(game, file.Path);
            if (!File.Exists(path))
                continue;
            if (IsLink(path))
            {
                kept.Add(file.Path);
                continue;
            }
            if (string.Equals(SafeFiles.Sha256(path), file.Sha256, StringComparison.Ordinal))
            {
                File.Delete(path);
                deleted++;
            }
            else
            {
                kept.Add(file.Path);
            }
        }

        File.Delete(_layout.LoaderFile);
        if (kept.Count > 0)
            warnings.Add($"Kept {kept.Count} file(s) you changed after installation.");
        return new LoaderRemoval(deleted, kept, warnings);
    }

    /// <summary>Whether the loader's own configuration file exists, for a new profile to copy.</summary>
    public string? ConfigPath()
    {
        ValidateConfiguration();
        if (_layout.GameDirectory is not { } game
            || string.IsNullOrWhiteSpace(_options.ConfigRelativePath))
            return null;
        var path = SafeCombine(game, _options.ConfigRelativePath);
        return File.Exists(path) ? path : null;
    }

    /// <summary>Reads the recorded manifest, when present and readable. A malformed manifest is an
    /// unavailable state, not a crash: the caller reports the loader as not installed and can
    /// reinstall it.</summary>
    internal LoaderManifest? ReadManifest()
    {
        try
        {
            return SafeFiles.ReadJson<LoaderManifest>(_layout.LoaderFile);
        }
        catch (JsonException)
        {
            return null;
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>Stages the complete new file set under the game root, verifies every byte and the
    /// exact set, then records the commit and applies it. A failure up to the commit record leaves
    /// the installed loader and manifest untouched.</summary>
    private async Task StageAsync(
        string game,
        Dictionary<string, byte[]> files,
        LoaderManifest manifest,
        IReadOnlyList<LoaderFile> deletions,
        CancellationToken ct)
    {
        var stagingRoot = StagingDirectory(game);
        if (IsLink(stagingRoot))
        {
            throw new InvalidOperationException(
                $"The loader staging root '{stagingRoot}' is a symbolic link.");
        }
        var stagingId = Guid.NewGuid().ToString("N");
        var staging = StagingDirectory(game, stagingId);
        var staged = new LoaderTransaction(
            LoaderTransactionPhase.Staged,
            manifest)
        {
            Deletions = deletions,
            StagingId = stagingId,
        };
        // The marker records ownership before the unique staging directory exists, so a crash at
        // any point names exactly the staging tree recovery may delete.
        await SafeFiles.WriteJsonAtomicAsync(TransactionFile, staged, ct)
            .ConfigureAwait(false);
        if (Directory.Exists(staging) || File.Exists(staging) || IsLink(staging))
            throw new IOException($"The loader staging directory '{staging}' already exists.");
        Directory.CreateDirectory(staging);
        using (var stagedFiles = new ConfinedFileSet(staging, _options.SealedRoots))
        {
            foreach (var (relative, content) in files)
            {
                ct.ThrowIfCancellationRequested();
                stagedFiles.Write(relative, content);
            }
            await stagedFiles.CommitAsync(ct).ConfigureAwait(false);
        }

        VerifyStaging(staging, manifest);
        var commit = new LoaderTransaction(
            LoaderTransactionPhase.Committing,
            manifest)
        {
            Deletions = deletions,
            StagingId = stagingId,
        };
        await SafeFiles.WriteJsonAtomicAsync(TransactionFile, commit, ct)
            .ConfigureAwait(false);
        Commit(commit, game);
        DeleteStaging(game, staging, stagingId);
        File.Delete(TransactionFile);
    }

    private static string StagingFor(string game, LoaderTransaction transaction) =>
        string.IsNullOrEmpty(transaction.StagingId)
            ? StagingDirectory(game)
            : StagingDirectory(game, transaction.StagingId);

    private static void DeleteStaging(string game, string staging, string? stagingId)
    {
        DeleteEntry(staging);
        if (!string.IsNullOrEmpty(stagingId))
            TryRemoveEmptyDirectory(StagingDirectory(game));
    }

    private static void TryRemoveEmptyDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path) && !IsLink(path))
                Directory.Delete(path, recursive: false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Another staging directory is still present; leave the root in place.
        }
    }

    /// <summary>Proves the staging directory holds exactly the manifest's file set and that every
    /// staged byte still hashes to its recorded value.</summary>
    private static void VerifyStaging(string staging, LoaderManifest manifest)
    {
        var expected = manifest.Files
            .Select(file => file.Path)
            .ToHashSet(StringComparer.Ordinal);
        var actual = EnumerateFilesWithoutLinks(staging)
            .Select(path => Path.GetRelativePath(staging, path).Replace('\\', '/'))
            .ToHashSet(StringComparer.Ordinal);
        if (!expected.SetEquals(actual))
        {
            throw new InvalidDataException(
                "The staged loader file set does not equal the manifest.");
        }
        foreach (var file in manifest.Files)
        {
            var path = SafeFiles.CombineChecked(staging, file.Path);
            if (!string.Equals(
                    SafeFiles.Sha256(path),
                    file.Sha256,
                    StringComparison.Ordinal))
            {
                throw new InvalidDataException(
                    $"The staged loader file '{file.Path}' does not match its written bytes.");
            }
        }
    }

    /// <summary>Finishes or discards an installation a previous run left behind. A staging-only
    /// crash is rolled back by deleting the staging directory; a recorded commit is rolled
    /// forward from the verified staged bytes.</summary>
    private void Recover(string game)
    {
        var transaction = ReadTransaction();
        if (!Directory.Exists(game))
        {
            // The game tree is gone, so a recorded commit has nowhere to land. Drop the marker so
            // inspection reports the manifest's files as missing instead of throwing.
            if (transaction is not null)
            {
                DeleteStaging(game, StagingFor(game, transaction), transaction.StagingId);
                File.Delete(TransactionFile);
            }
            return;
        }

        if (transaction is null)
        {
            // No marker names a staging tree, so nothing here is proven to be ours. Never delete
            // another attempt's staging directory.
            return;
        }

        if (transaction.Phase == LoaderTransactionPhase.Staged)
        {
            DeleteStaging(game, StagingFor(game, transaction), transaction.StagingId);
            File.Delete(TransactionFile);
            return;
        }

        if (transaction.Phase != LoaderTransactionPhase.Committing)
        {
            throw new InvalidDataException(
                $"The loader transaction '{TransactionFile}' records an unknown phase.");
        }

        Commit(transaction, game);
        DeleteStaging(game, StagingFor(game, transaction), transaction.StagingId);
        File.Delete(TransactionFile);
    }

    private LoaderTransaction? ReadTransaction()
    {
        if (IsLink(TransactionFile))
        {
            throw new InvalidDataException(
                $"The loader transaction '{TransactionFile}' is a symbolic link.");
        }
        if (!File.Exists(TransactionFile))
            return null;
        try
        {
            return SafeFiles.ReadJson<LoaderTransaction>(TransactionFile);
        }
        catch (JsonException)
        {
            return null;
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    private void DiscardInterrupted(string game)
    {
        LoaderTransaction? transaction;
        try
        {
            transaction = ReadTransaction();
        }
        catch (InvalidDataException)
        {
            transaction = null;
        }
        if (transaction is not null)
        {
            try
            {
                DeleteStaging(game, StagingFor(game, transaction), transaction.StagingId);
            }
            catch (InvalidDataException)
            {
                // An unusable staging id cannot name a directory this operation owns.
            }
        }
        DeleteEntry(TransactionFile);
    }

    /// <summary>Applies a recorded commit: move every verified staged file into place, remove the
    /// planned deletions, then record the new manifest. Repeating it after a crash is harmless
    /// because a moved file is proven by its installed copy.</summary>
    private void Commit(LoaderTransaction transaction, string game)
    {
        var manifest = transaction.Manifest;
        if (manifest is null || manifest.Files is null || manifest.Files.Count == 0)
        {
            throw new InvalidDataException(
                $"The loader transaction '{TransactionFile}' records no manifest.");
        }
        if (manifest.Files.Any(file => file is null || string.IsNullOrEmpty(file.Path)))
        {
            throw new InvalidDataException(
                $"The loader transaction '{TransactionFile}' records an unusable file entry.");
        }
        RequireExactFileSet(manifest.Files.Select(file => file.Path));

        var staging = StagingFor(game, transaction);
        using var committed = new ConfinedFileSet(game, _options.SealedRoots);
        foreach (var file in manifest.Files)
        {
            if (!_allowed.ContainsKey(file.Path))
            {
                throw new InvalidDataException(
                    $"The loader transaction names '{file.Path}', which is not on the allowlist.");
            }
            RefuseLinkedParent(game, file.Path);
            var staged = SafeFiles.CombineChecked(staging, file.Path);
            var destination = SafeFiles.CombineChecked(game, file.Path);
            if (File.Exists(staged))
            {
                if (!string.Equals(
                        SafeFiles.Sha256(staged),
                        file.Sha256,
                        StringComparison.Ordinal))
                {
                    throw new InvalidDataException(
                        $"The staged loader file '{file.Path}' does not match its recorded hash.");
                }
                committed.Write(file.Path, File.ReadAllBytes(staged));
            }
            else if (!File.Exists(destination)
                || !string.Equals(
                    SafeFiles.Sha256(destination),
                    file.Sha256,
                    StringComparison.Ordinal))
            {
                throw new InvalidDataException(
                    $"The staged loader file '{file.Path}' is gone and no matching installed copy "
                    + "exists; reinstall the loader pack.");
            }
        }

        foreach (var file in transaction.Deletions ?? Array.Empty<LoaderFile>())
        {
            if (file is null
                || !_allowed.TryGetValue(file.Path, out var canonical)
                || !string.Equals(canonical, file.Path, StringComparison.Ordinal)
                || IsUnderLink(game, file.Path))
            {
                continue;
            }
            var path = SafeFiles.CombineChecked(game, file.Path);
            if (File.Exists(path)
                && !IsLink(path)
                && string.Equals(
                    SafeFiles.Sha256(path),
                    file.Sha256,
                    StringComparison.Ordinal))
            {
                committed.Remove(file.Path);
            }
        }

        committed.Commit();
        SafeFiles.WriteAtomic(
            _layout.LoaderFile,
            JsonSerializer.SerializeToUtf8Bytes(manifest, SafeFiles.JsonOptions));
    }

    /// <summary>Deletes a staging directory or a stale file at its path without following a
    /// link.</summary>
    private static void DeleteEntry(string path)
    {
        if (!Directory.Exists(path) && !File.Exists(path))
            return;
        if (IsLink(path))
        {
            if (Directory.Exists(path))
                Directory.Delete(path);
            else
                File.Delete(path);
            return;
        }
        if (Directory.Exists(path))
            Directory.Delete(path, recursive: true);
        else
            File.Delete(path);
    }

    private string ManagedConfigPath =>
        string.IsNullOrWhiteSpace(_options.ConfigRelativePath)
            ? string.Empty
            : Normalize(_options.ConfigRelativePath);

    private void ValidateConfiguration()
    {
        if (!string.IsNullOrWhiteSpace(_options.ConfigRelativePath))
            _ = Normalize(_options.ConfigRelativePath);
    }

    private void RequireExactFileSet(IEnumerable<string> archived)
    {
        var present = new HashSet<string>(archived, StringComparer.Ordinal);
        var missing = _options.AllowedPaths
            .Where(path => !present.Contains(path))
            .Take(3)
            .ToArray();
        if (missing.Length > 0)
        {
            throw new InvalidDataException(
                "The loader archive is missing allowlisted file(s): "
                + string.Join(", ", missing) + ".");
        }
        if (present.Count != _allowed.Count)
        {
            throw new InvalidDataException(
                "The loader archive file set does not equal the declared allowlist.");
        }
    }

    private static string Normalize(string path)
    {
        if (!PathSafety.TryRelative(path, out var normalized))
            throw new InvalidOperationException($"'{path}' is not a safe relative path.");
        return normalized;
    }

    private static string SafeCombine(string root, string relative) =>
        SafeFiles.CombineChecked(root, relative);

    private static void RefuseLinkedParent(string root, string relative)
    {
        if (IsUnderLink(root, relative))
        {
            throw new InvalidOperationException(
                $"'{relative}' would be written through a symbolic link.");
        }
    }

    private List<string> UnknownFiles(string game, HashSet<string> managed)
    {
        var unknown = new List<string>();
        foreach (var relative in _options.TopLevelFiles)
        {
            if (File.Exists(SafeFiles.CombineChecked(game, relative))
                && !managed.Contains(relative))
            {
                unknown.Add(relative);
            }
        }
        foreach (var directoryName in _options.AllowedRoots)
        {
            var directory = Path.Combine(game, directoryName);
            if (!Directory.Exists(directory) || IsLink(directory))
                continue;
            foreach (var file in EnumerateFilesWithoutLinks(directory))
            {
                var relative = Path.GetRelativePath(game, file).Replace('\\', '/');
                if (!managed.Contains(relative))
                    unknown.Add(relative);
            }
        }
        return unknown;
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
                yield return file;
        }
    }

    private static bool IsUnderLink(string root, string relative)
    {
        var current = root;
        var segments = relative.Replace('\\', '/').Split('/');
        for (var index = 0; index < segments.Length - 1; index++)
        {
            current = Path.Combine(current, segments[index]);
            if (IsLink(current))
                return true;
            if (!File.Exists(current) && !Directory.Exists(current))
                return false;
        }
        return false;
    }

    private static bool IsLink(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path))
            return new DirectoryInfo(path).LinkTarget is not null;
        return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0
            || new DirectoryInfo(path).LinkTarget is not null;
    }
}
