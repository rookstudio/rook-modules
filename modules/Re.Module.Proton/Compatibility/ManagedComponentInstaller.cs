using System.IO.Compression;
using System.Security.Cryptography;
using Re.Module.Sdk;

namespace Re.Module.Proton.Compatibility;

/// <summary>Where managed DXVK/VKD3D archives and extracted files live.</summary>
internal static class ManagedComponentPaths
{
    internal static string Root(ModuleOptions options) =>
        Path.GetFullPath(options.Setting("RL_COMPONENTS_ROOT")
            ?? Path.Combine(Xdg("XDG_DATA_HOME", ".local/share"), "rook", "components"));

    internal static string Cache(ModuleOptions options) =>
        Path.GetFullPath(options.Setting("RL_COMPONENTS_CACHE")
            ?? Path.Combine(Xdg("XDG_CACHE_HOME", ".cache"), "rook", "components"));

    private static string Xdg(string name, string fallback)
    {
        var value = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(value)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), fallback)
            : value;
    }
}

/// <summary>Downloads and extracts a pinned DXVK or VKD3D-Proton archive, verifies every DLL and
/// writes only the files the archive actually contains. Prefix copies happen separately and are
/// reversible; this type owns the shared component store.</summary>
internal static class ManagedComponentInstaller
{
    private static readonly string[] DxvkFiles =
        ["d3d8.dll", "d3d9.dll", "d3d10core.dll", "d3d11.dll", "dxgi.dll"];

    private static readonly string[] DxvkRequired =
        ["d3d9.dll", "d3d10core.dll", "d3d11.dll", "dxgi.dll"];

    private static readonly string[] Vkd3dFiles = ["d3d12.dll", "d3d12core.dll"];

    internal static async Task<ManagedComponent> InstallAsync(
        string id,
        string kind,
        string version,
        string url,
        string checksum,
        string checksumAlgorithm,
        string componentsRoot,
        string cacheRoot,
        bool replace,
        CancellationToken ct,
        string channel = "stable")
    {
        if (!IsValidId(id))
            throw new ComponentException(
                ComponentErrors.Invalid,
                "Use a component id of 1-64 characters: ASCII letters, digits, '.', '_' or '-'.");
        kind = ComponentKinds.Normalize(kind);
        if (!ComponentKinds.IsKnown(kind))
        {
            throw new ComponentException(
                ComponentErrors.Invalid, "Component kind must be dxvk or vkd3d.");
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
            throw new ComponentException(ComponentErrors.Invalid, failure.Message);
        }

        var destination = Path.Combine(componentsRoot, id);
        if (Directory.Exists(destination) && !replace)
        {
            throw new ComponentException(
                ComponentErrors.Duplicate,
                $"Component '{id}' is already installed at {destination}. Pass --replace.");
        }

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
                ArchiveFailureCodes.DownloadFailed => ComponentErrors.DownloadFailed,
                ArchiveFailureCodes.ChecksumMismatch => ComponentErrors.ChecksumMismatch,
                _ => ComponentErrors.Invalid,
            };
            throw new ComponentException(code, failure.Message);
        }

        Directory.CreateDirectory(componentsRoot);
        var staging = Path.Combine(
            componentsRoot, ".staging-" + id + "-" + Guid.NewGuid().ToString("n"));
        var moved = false;
        try
        {
            Directory.CreateDirectory(staging);
            try
            {
                await ArchiveExtractor.ExtractAsync(archive, staging, ct).ConfigureAwait(false);
            }
            catch (ArchiveFailure exception)
            {
                throw new ComponentException(ComponentErrors.ArchiveInvalid, exception.Message);
            }
            catch (InvalidDataException exception)
            {
                throw new ComponentException(ComponentErrors.ArchiveInvalid, exception.Message);
            }

            var extracted = FindComponentRoot(staging, kind);
            var files = await CollectFilesAsync(extracted.Root, kind, ct).ConfigureAwait(false);
            if (Directory.Exists(destination))
                Directory.Delete(destination, recursive: true);
            Directory.Move(extracted.Root, destination);
            moved = true;
            if (!extracted.Root.Equals(staging, StringComparison.Ordinal)
                && Directory.Exists(staging))
            {
                Directory.Delete(staging, recursive: true);
            }

            return new ManagedComponent(
                id,
                kind,
                version,
                destination,
                url,
                expected,
                algorithm,
                DownloadedArchive.Complete(archive),
                files,
                DateTimeOffset.UtcNow,
                channel);
        }
        catch (ComponentException)
        {
            TryDelete(staging);
            if (moved)
                TryDelete(destination);
            throw;
        }
        catch (Exception exception) when (exception is
            IOException or UnauthorizedAccessException or InvalidDataException
            or NotSupportedException or System.ComponentModel.Win32Exception)
        {
            TryDelete(staging);
            if (moved)
                TryDelete(destination);
            throw new ComponentException(
                ComponentErrors.InstallFailed,
                $"Could not install component '{id}': {exception.Message}");
        }
    }

    internal static void Remove(ManagedComponent component, string componentsRoot)
    {
        var root = Path.GetFullPath(component.Root);
        var managed = Path.TrimEndingDirectorySeparator(Path.GetFullPath(componentsRoot))
            + Path.DirectorySeparatorChar;
        if (!root.StartsWith(managed, StringComparison.Ordinal))
        {
            throw new ComponentException(
                ComponentErrors.RemoveFailed,
                "The component root is outside the managed component directory; refusing to delete it.");
        }

        try
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
        catch (Exception exception) when (exception is
            IOException or UnauthorizedAccessException)
        {
            throw new ComponentException(
                ComponentErrors.RemoveFailed,
                $"Could not remove '{root}': {exception.Message}");
        }
    }

    private static ExtractedComponent FindComponentRoot(string staging, string kind)
    {
        var candidates = Directory.EnumerateDirectories(staging, "x64", SearchOption.AllDirectories)
            .Select(path => Path.GetDirectoryName(path)!)
            .Where(root => ResolveArchDirectory(root, "x86") is not null
                || ResolveArchDirectory(root, "x32") is not null)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (candidates.Length == 0)
        {
            throw new ComponentException(
                ComponentErrors.FilesMissing,
                $"The {kind} archive does not contain x64 and x86 (or x32) directories.");
        }

        return new ExtractedComponent(candidates[0]);
    }

    private static async Task<IReadOnlyList<ManagedComponentFile>> CollectFilesAsync(
        string root,
        string kind,
        CancellationToken ct)
    {
        var files = new List<ManagedComponentFile>();
        foreach (var arch in new[] { "x64", "x86" })
        {
            var directory = ResolveArchDirectory(root, arch);
            if (directory is null)
            {
                throw new ComponentException(
                    ComponentErrors.FilesMissing,
                    $"The {kind} archive is missing the {arch} directory.");
            }

            var names = kind == ComponentKinds.Dxvk ? DxvkFiles : Vkd3dFiles;
            var required = kind == ComponentKinds.Dxvk ? DxvkRequired : Vkd3dFiles;
            foreach (var name in names)
            {
                var path = Path.Combine(directory, name);
                if (!File.Exists(path))
                {
                    if (required.Contains(name, StringComparer.Ordinal))
                    {
                        throw new ComponentException(
                            ComponentErrors.FilesMissing,
                            $"The {kind} archive is missing {arch}/{name}.");
                    }

                    continue;
                }

                await using var stream = File.OpenRead(path);
                var hash = await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
                files.Add(new ManagedComponentFile(
                    arch,
                    name,
                    Path.GetRelativePath(root, path).Replace('\\', '/'),
                    Convert.ToHexStringLower(hash),
                    new FileInfo(path).Length));
            }
        }

        return files;
    }

    private static string? ResolveArchDirectory(string root, string arch)
    {
        if (arch == "x86")
        {
            var x86 = Path.Combine(root, "x86");
            if (Directory.Exists(x86))
                return x86;
            var x32 = Path.Combine(root, "x32");
            if (Directory.Exists(x32))
                return x32;
            return null;
        }

        var directory = Path.Combine(root, arch);
        return Directory.Exists(directory) ? directory : null;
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
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch (Exception exception) when (exception is
            IOException or UnauthorizedAccessException)
        {
            // Cleanup is best effort; the original failure is the useful diagnostic.
        }
    }

    private sealed record ExtractedComponent(string Root);
}
