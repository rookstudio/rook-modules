using Re.Module.Library.Runtime;
using Re.Module.Sdk;
using Re.Steam;

namespace Re.Module.Proton;

/// <summary>Downloads and installs one pinned or explicitly addressed Proton archive. The archive
/// is verified before extraction, extracted into a staging directory, and only then moved into
/// Steam's compatibilitytools.d tree. A failed replacement restores the previous directory.</summary>
internal sealed class ProtonInstaller(ModuleOptions options, Func<string> toolsRootProvider)
{
    public async Task<ProtonManagedTool> InstallAsync(
        ProtonCatalogEntry entry,
        bool replace,
        CancellationToken ct)
    {
        if (!ProtonPaths.IsSafeToken(entry.Id))
            throw new InvalidOperationException("The Proton id contains unsafe path characters.");
        if (!ProtonPaths.IsSafeToken(entry.Folder))
            throw new InvalidOperationException("The Proton destination folder is unsafe.");
        var toolsRoot = toolsRootProvider();
        if (string.IsNullOrWhiteSpace(toolsRoot))
        {
            throw new InvalidOperationException(
                "Steam was not found and RL_PROTON_TOOLS is not set; no compatibilitytools.d root.");
        }

        var destination = Path.Combine(toolsRoot, entry.Folder);
        if (Directory.Exists(destination) && !replace)
        {
            throw new InvalidOperationException(
                $"'{entry.Folder}' is already installed at {destination}. Pass --replace to reinstall.");
        }

        Directory.CreateDirectory(toolsRoot);
        var cache = ProtonPaths.CacheRoot(options);
        Directory.CreateDirectory(cache);
        string archive;
        try
        {
            archive = await VerifiedArchive.DownloadAsync(
                entry.Url, cache, entry.Sha512, "sha512", ct).ConfigureAwait(false);
        }
        catch (ArchiveFailure failure)
        {
            throw new InvalidOperationException(failure.Message, failure);
        }

        var staging = Path.Combine(
            toolsRoot, ".staging-" + entry.Id + "-" + Guid.NewGuid().ToString("n"));
        var backup = destination + ".rook-old-" + Guid.NewGuid().ToString("n");
        try
        {
            Directory.CreateDirectory(staging);
            await ArchiveExtractor.ExtractAsync(archive, staging, ct).ConfigureAwait(false);
            var root = FindRoot(staging);
            var proton = Path.Combine(root, "proton");
            if (!File.Exists(proton))
            {
                throw new InvalidOperationException(
                    $"The archive for '{entry.Id}' has no proton executable.");
            }
            MakeExecutable(proton);

            if (Directory.Exists(destination))
                Directory.Move(destination, backup);
            try
            {
                Directory.Move(root, destination);
            }
            catch
            {
                if (Directory.Exists(backup) && !Directory.Exists(destination))
                    Directory.Move(backup, destination);
                throw;
            }
            TryDelete(backup);
            TryDelete(staging);

            return new ProtonManagedTool(
                entry.Id,
                entry.Folder,
                entry.Version,
                entry.Url,
                entry.Sha512,
                new FileInfo(archive).Length,
                DateTimeOffset.UtcNow,
                destination,
                entry.Provider,
                entry.Channel,
                entry.Architecture);
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException
            or InvalidDataException
            or NotSupportedException
            or System.ComponentModel.Win32Exception
            or ArchiveFailure)
        {
            TryDelete(staging);
            if (Directory.Exists(backup) && !Directory.Exists(destination))
                Directory.Move(backup, destination);
            throw new InvalidOperationException(
                $"Could not install Proton '{entry.Id}': {exception.Message}", exception);
        }
    }

    public void Remove(ProtonManagedTool tool, string toolsRoot)
    {
        var root = Path.GetFullPath(tool.Path);
        var managed = Path.TrimEndingDirectorySeparator(Path.GetFullPath(toolsRoot))
            + Path.DirectorySeparatorChar;
        if (!root.StartsWith(managed, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "The managed Proton path is outside compatibilitytools.d; refusing to delete it.");
        }
        if (!Directory.Exists(root))
            return;
        try
        {
            Directory.Delete(root, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException(
                $"Could not remove '{root}': {exception.Message}", exception);
        }
    }

    private static string FindRoot(string staging)
    {
        var entries = Directory.GetFileSystemEntries(staging);
        var root = entries.Length == 1 && Directory.Exists(entries[0]) ? entries[0] : staging;
        if (File.Exists(Path.Combine(root, "proton")))
            return root;
        var found = Directory.EnumerateFiles(root, "proton", SearchOption.AllDirectories)
            .FirstOrDefault();
        if (found is null)
            throw new InvalidOperationException("The archive has no proton executable.");
        return Path.GetDirectoryName(found)!;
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
            // The install can still be inspected; Steam will report a launch failure if needed.
        }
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
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The original error is the useful diagnostic.
        }
    }
}

/// <summary>Resolves the Steam environment once for this module. Keeping it in one place means
/// discovery and installs cannot disagree about which root is active.</summary>
internal static class ModuleEnvironment
{
    internal static SteamEnvironment? Steam(ModuleOptions options)
    {
        var root = options.Setting("RELIB_STEAM_ROOT")
            ?? options.Setting("RL_STEAM_ROOT");
        var home = options.Setting("RL_STEAM_HOME");
        return SteamEnvironment.DiscoverAll(
            new SteamDiscoveryOptions(Root: root, Home: home));
    }
}
