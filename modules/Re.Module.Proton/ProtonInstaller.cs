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
        CancellationToken ct,
        Action<string>? report = null)
    {
        report?.Invoke("Validating destination");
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
            report?.Invoke("Downloading and verifying archive");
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
            report?.Invoke("Extracting archive");
            await ArchiveExtractor.ExtractAsync(archive, staging, ct).ConfigureAwait(false);
            var root = FindRoot(staging);
            var proton = Path.Combine(root, "proton");
            if (File.Exists(proton))
            {
                MakeExecutable(proton);
            }
            else
            {
                EnsureNativeCompatibilityTool(root, entry.Id);
            }

            report?.Invoke("Installing build");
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
                DownloadedArchive.Complete(archive),
                DateTimeOffset.UtcNow,
                destination,
                entry.Provider,
                entry.Channel,
                entry.Architecture);
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException
            or InvalidDataException
            or InvalidOperationException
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
        if (HasToolFiles(root))
            return root;
        var proton = Directory.EnumerateFiles(root, "proton", SearchOption.AllDirectories)
            .FirstOrDefault();
        if (proton is not null)
            return Path.GetDirectoryName(proton)!;
        var manifest = Directory.EnumerateFiles(
                root, "compatibilitytool.vdf", SearchOption.AllDirectories)
            .FirstOrDefault(file => File.Exists(Path.Combine(
                Path.GetDirectoryName(file)!, "toolmanifest.vdf")))
            ?? Directory.EnumerateFiles(
                root, "compatibilitytool.vdf", SearchOption.AllDirectories).FirstOrDefault();
        if (manifest is not null)
            return Path.GetDirectoryName(manifest)!;
        throw new InvalidOperationException(
            "The archive has no proton executable or Steam compatibility tool manifest.");
    }

    private static bool HasToolFiles(string directory) =>
        File.Exists(Path.Combine(directory, "proton"))
        || File.Exists(Path.Combine(directory, "compatibilitytool.vdf"))
        || File.Exists(Path.Combine(directory, "toolmanifest.vdf"));

    /// <summary>A native Steam compatibility tool (for example Luxtorpeda) has no
    /// <c>proton</c> script: it registers itself through <c>compatibilitytool.vdf</c> and runs the
    /// command from <c>toolmanifest.vdf</c>. Validate that the extracted archive really carries
    /// both and that the declared executable exists before moving it into place.</summary>
    private static void EnsureNativeCompatibilityTool(string root, string id)
    {
        var compatibility = Path.Combine(root, "compatibilitytool.vdf");
        var toolManifest = Path.Combine(root, "toolmanifest.vdf");
        if (!File.Exists(compatibility) || !File.Exists(toolManifest))
        {
            throw new InvalidOperationException(
                $"The archive for '{id}' has no proton executable or Steam compatibility tool manifest.");
        }
        var declared = ProtonDiscovery.ReadCompatibilityManifest(compatibility);
        if (declared.InternalName is null && declared.DisplayName is null)
        {
            throw new InvalidOperationException(
                $"The archive for '{id}' has an unreadable compatibilitytool.vdf.");
        }
        string commandline;
        try
        {
            var info = new FileInfo(toolManifest);
            if (info.Length <= 0 || info.Length > 64 * 1024)
                throw new InvalidOperationException(
                    $"The archive for '{id}' has an unreadable toolmanifest.vdf.");
            var document = ProtonVdf.Parse(File.ReadAllText(toolManifest));
            var manifest = ProtonVdf.Object(document, "manifest");
            commandline = manifest is null
                ? string.Empty
                : ProtonVdf.String(manifest, "commandline")?.Trim() ?? string.Empty;
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException or FormatException or ArgumentException)
        {
            throw new InvalidOperationException(
                $"The archive for '{id}' has an unreadable toolmanifest.vdf: {exception.Message}",
                exception);
        }
        var executable = FirstCommandToken(commandline);
        if (string.IsNullOrWhiteSpace(executable))
        {
            throw new InvalidOperationException(
                $"The archive for '{id}' has a toolmanifest.vdf without a commandline.");
        }
        executable = executable.TrimStart('/');
        if (executable.Length == 0
            || executable.Contains('\0')
            || executable.Split(Path.DirectorySeparatorChar).Any(part => part is ".."))
        {
            throw new InvalidOperationException(
                $"The archive for '{id}' declares an unsafe tool command.");
        }
        var commandPath = Path.GetFullPath(Path.Combine(root, executable));
        var rootPrefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root))
            + Path.DirectorySeparatorChar;
        if (!commandPath.StartsWith(rootPrefix, StringComparison.Ordinal)
            || !File.Exists(commandPath))
        {
            throw new InvalidOperationException(
                $"The archive for '{id}' declares a command that is missing from the archive.");
        }
        MakeExecutable(commandPath);
    }

    private static string FirstCommandToken(string commandline)
    {
        var text = commandline.Trim();
        if (text.Length == 0)
            return string.Empty;
        if (text[0] == '"')
        {
            var end = text.IndexOf('"', 1);
            return end > 1 ? text[1..end] : string.Empty;
        }
        var space = text.IndexOfAny([' ', '\t', '\r', '\n']);
        return space < 0 ? text : text[..space];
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
