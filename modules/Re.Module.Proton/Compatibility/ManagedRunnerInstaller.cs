using Re.GameKit;
using System.Diagnostics;
using Re.Module.Sdk;

namespace Re.Module.Proton.Compatibility;

/// <summary>Where managed runners and their downloaded archives live. Both are user data, not
/// module package content, so removing the module does not delete an installed runner.</summary>
internal static class ManagedRunnerPaths
{
    internal static string Root(ModuleOptions options) =>
        Path.GetFullPath(options.Setting("RL_RUNNERS_ROOT")
            ?? Path.Combine(Xdg("XDG_DATA_HOME", ".local/share"), "rook", "runners"));

    internal static string Cache(ModuleOptions options) =>
        Path.GetFullPath(options.Setting("RL_RUNNERS_CACHE")
            ?? Path.Combine(Xdg("XDG_CACHE_HOME", ".cache"), "rook", "runners"));

    private static string Xdg(string name, string fallback)
    {
        var value = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(value)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), fallback)
            : value;
    }
}

/// <summary>One managed-runner operation refused with a stable code.</summary>
internal sealed class ManagedRunnerException(string code, string message) : Exception(message)
{
    internal string Code { get; } = code;
}

/// <summary>Downloads a runner archive, verifies its SHA-256, extracts it into the managed root
/// and returns the record. The caller writes the record only after this method succeeds.</summary>
internal static class ManagedRunnerInstaller
{
    internal static async Task<ManagedRunner> InstallAsync(
        string id,
        string kind,
        string? version,
        string url,
        string checksum,
        string checksumAlgorithm,
        string runnersRoot,
        string cacheRoot,
        bool replace,
        CancellationToken ct)
    {
        if (!IsValidId(id))
            throw new ManagedRunnerException(
                ManagedRunnerErrors.Invalid,
                "Use a runner id of 1-64 characters: ASCII letters, digits, '.', '_' or '-'.");
        if (kind is not (LibraryRunnerKinds.Wine or LibraryRunnerKinds.Proton))
        {
            throw new ManagedRunnerException(
                ManagedRunnerErrors.Invalid,
                "Managed runners currently support kind wine or proton.");
        }

        string algorithm;
        string expected;
        try
        {
            algorithm = VerifiedArchive.NormalizeAlgorithm(checksumAlgorithm);
            expected = VerifiedArchive.NormalizeHash(checksum, algorithm);
        }
        catch (ArchiveFailure failure)
        {
            throw new ManagedRunnerException(ManagedRunnerErrors.Invalid, failure.Message);
        }

        var destination = Path.Combine(runnersRoot, id);
        if (Directory.Exists(destination) && !replace)
        {
            throw new ManagedRunnerException(
                ManagedRunnerErrors.Duplicate,
                $"Runner '{id}' is already installed at {destination}. Pass --replace to reinstall.");
        }

        Directory.CreateDirectory(runnersRoot);
        Directory.CreateDirectory(cacheRoot);
        string archive;
        try
        {
            archive = await VerifiedArchive.DownloadAsync(
                url, cacheRoot, expected, algorithm, ct).ConfigureAwait(false);
        }
        catch (ArchiveFailure failure)
        {
            var code = failure.Code switch
            {
                ArchiveFailureCodes.DownloadFailed => ManagedRunnerErrors.DownloadFailed,
                ArchiveFailureCodes.ChecksumMismatch => ManagedRunnerErrors.ChecksumMismatch,
                _ => ManagedRunnerErrors.Invalid,
            };
            throw new ManagedRunnerException(code, failure.Message);
        }

        var staging = Path.Combine(runnersRoot, ".staging-" + id + "-" + Guid.NewGuid().ToString("n"));
        try
        {
            Directory.CreateDirectory(staging);
            await ArchiveExtractor.ExtractAsync(archive, staging, ct).ConfigureAwait(false);
            var extracted = FindExtractedRoot(staging, kind);
            var relative = Path.GetRelativePath(extracted.Root, extracted.Executable);
            MakeExecutable(extracted.Executable);

            if (Directory.Exists(destination))
                Directory.Delete(destination, recursive: true);
            Directory.Move(extracted.Root, destination);
            if (!extracted.Root.Equals(staging, StringComparison.Ordinal)
                && Directory.Exists(staging))
            {
                Directory.Delete(staging, recursive: true);
            }

            var executable = Path.GetFullPath(Path.Combine(destination, relative));
            return new ManagedRunner(
                id,
                kind,
                string.IsNullOrWhiteSpace(version) ? Path.GetFileName(extracted.Root) : version.Trim(),
                destination,
                executable,
                url,
                expected,
                algorithm,
                DownloadedArchive.Complete(archive),
                DateTimeOffset.UtcNow);
        }
        catch (ArchiveFailure failure)
        {
            TryDelete(staging);
            throw new ManagedRunnerException(
                ManagedRunnerErrors.ArchiveInvalid, failure.Message);
        }
        catch (ManagedRunnerException)
        {
            TryDelete(staging);
            throw;
        }
        catch (Exception exception) when (exception is
            IOException or UnauthorizedAccessException or InvalidDataException
            or NotSupportedException or System.ComponentModel.Win32Exception)
        {
            TryDelete(staging);
            throw new ManagedRunnerException(
                ManagedRunnerErrors.InstallFailed,
                $"Could not install runner '{id}': {exception.Message}");
        }
    }

    internal static void Remove(ManagedRunner runner, string runnersRoot)
    {
        var root = Path.GetFullPath(runner.Root);
        var managed = Path.TrimEndingDirectorySeparator(Path.GetFullPath(runnersRoot))
            + Path.DirectorySeparatorChar;
        if (!root.StartsWith(managed, StringComparison.Ordinal))
        {
            throw new ManagedRunnerException(
                ManagedRunnerErrors.RemoveFailed,
                "The runner root is outside the managed runner directory; refusing to delete it.");
        }

        try
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
        catch (Exception exception) when (exception is
            IOException or UnauthorizedAccessException)
        {
            throw new ManagedRunnerException(
                ManagedRunnerErrors.RemoveFailed,
                $"Could not remove '{root}': {exception.Message}");
        }
    }

    private static ExtractedRunner FindExtractedRoot(string staging, string kind)
    {
        var entries = Directory.GetFileSystemEntries(staging);
        var root = entries.Length == 1 && Directory.Exists(entries[0]) ? entries[0] : staging;
        var candidates = kind == LibraryRunnerKinds.Proton
            ? new[] { "proton", "files/bin/wine", "bin/wine", "bin/wine64" }
            : new[] { "bin/wine", "bin/wine64", "files/bin/wine" };
        foreach (var candidate in candidates)
        {
            var path = Path.Combine(root, candidate.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(path))
                return new ExtractedRunner(root, path);
        }

        var found = Directory.EnumerateFiles(root, "wine", SearchOption.AllDirectories)
            .Concat(Directory.EnumerateFiles(root, "wine64", SearchOption.AllDirectories))
            .FirstOrDefault();
        if (found is not null)
            return new ExtractedRunner(root, found);
        throw new ManagedRunnerException(
            ManagedRunnerErrors.ExecutableMissing,
            "The archive does not contain bin/wine, bin/wine64 or proton.");
    }

    private static void MakeExecutable(string path)
    {
        if (OperatingSystem.IsWindows())
            return;
        try
        {
            var mode = File.GetUnixFileMode(path);
            File.SetUnixFileMode(
                path,
                mode | UnixFileMode.UserExecute | UnixFileMode.GroupExecute
                    | UnixFileMode.OtherExecute);
        }
        catch (Exception exception) when (exception is
            IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // The runner may still be usable through a wrapper; let the launch report it.
        }
    }

    private static bool IsValidId(string value)
    {
        if (value.Length is 0 or > 64 || !char.IsAsciiLetterOrDigit(value[0]))
            return false;
        return value.All(character =>
            char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-');
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
            else if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch (Exception exception) when (exception is
            IOException or UnauthorizedAccessException)
        {
            // Cleanup is best effort; the original failure is the useful diagnostic.
        }
    }

    private sealed record ExtractedRunner(string Root, string Executable);
}
