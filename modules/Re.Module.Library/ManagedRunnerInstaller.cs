using Re.GameKit;
using System.Diagnostics;
using System.IO.Compression;
using Re.Module.Sdk;

namespace Re.Module.Library;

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
                new FileInfo(archive).Length,
                DateTimeOffset.UtcNow);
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

/// <summary>Archive extraction for managed runners. ZIP uses the BCL; tar variants use the system
/// tar because Wine-GE and Proton-GE ship .tar.xz, which the BCL does not decode.</summary>
internal static class ArchiveExtractor
{
    internal static async Task ExtractAsync(
        string archive,
        string destination,
        CancellationToken ct)
    {
        if (IsZip(archive) || IsGzip(archive))
        {
            try
            {
                await Archives.ExtractAsync(archive, destination, ct: ct).ConfigureAwait(false);
                return;
            }
            catch (Exception exception) when (exception is PathSafetyException
                or ArchiveLimitException)
            {
                throw new ManagedRunnerException(
                    ManagedRunnerErrors.ArchiveInvalid, exception.Message);
            }
        }

        var entries = await TarAsync(["-tf", archive], ct).ConfigureAwait(false);
        foreach (var entry in entries.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            ValidateEntry(entry.Trim(), destination);

        var result = await TarAsync(
            ["-xf", archive, "-C", destination, "--no-same-owner"], ct).ConfigureAwait(false);
        _ = result;
    }

    private static bool IsZip(string archive)
    {
        using var stream = File.OpenRead(archive);
        Span<byte> magic = stackalloc byte[4];
        if (stream.Read(magic) < 4)
            return false;
        return magic[0] == 0x50 && magic[1] == 0x4b
            && magic[2] is 0x03 or 0x05 or 0x07 && magic[3] is 0x04 or 0x06 or 0x08;
    }

    private static bool IsGzip(string archive)
    {
        using var stream = File.OpenRead(archive);
        Span<byte> magic = stackalloc byte[2];
        return stream.Read(magic) == 2 && magic[0] == 0x1F && magic[1] == 0x8B;
    }

    private static void ExtractZip(string archive, string destination)
    {
        using var zip = ZipFile.OpenRead(archive);
        foreach (var entry in zip.Entries)
            ValidateEntry(entry.FullName, destination);
        zip.ExtractToDirectory(destination, overwriteFiles: false);
    }

    private static void ValidateEntry(string name, string destination)
    {
        var normalized = name.Replace('\\', '/');
        if (normalized.Length == 0)
            return;
        if (normalized.StartsWith('/')
            || normalized.Split('/').Any(part => part == ".."))
        {
            throw new ManagedRunnerException(
                ManagedRunnerErrors.ArchiveInvalid,
                $"Archive entry '{name}' escapes the destination.");
        }

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination))
            + Path.DirectorySeparatorChar;
        var target = Path.GetFullPath(Path.Combine(destination, normalized));
        if (!target.StartsWith(root, StringComparison.Ordinal)
            && !target.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination)),
                StringComparison.Ordinal))
        {
            throw new ManagedRunnerException(
                ManagedRunnerErrors.ArchiveInvalid,
                $"Archive entry '{name}' escapes the destination.");
        }
    }

    private static async Task<string> TarAsync(
        IReadOnlyList<string> arguments,
        CancellationToken ct)
    {
        var start = new ProcessStartInfo("tar")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)
            ?? throw new ManagedRunnerException(
                ManagedRunnerErrors.ArchiveInvalid, "tar could not be started.");
        var stdout = process.StandardOutput.ReadToEndAsync(ct);
        var stderr = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct).ConfigureAwait(false);
        var output = await stdout.ConfigureAwait(false);
        var error = await stderr.ConfigureAwait(false);
        if (process.ExitCode != 0)
        {
            throw new ManagedRunnerException(
                ManagedRunnerErrors.ArchiveInvalid,
                $"tar exited with {process.ExitCode}: {error.Trim()}");
        }

        return output;
    }
}
