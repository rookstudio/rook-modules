using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Re.Module.Dev;

/// <summary>A temporary module root a developer command can inspect or run. Nothing under the
/// active user module root is read or written.</summary>
internal sealed class DevWorkspace : IDisposable
{
    private DevWorkspace(string root, bool keep)
    {
        Root = root;
        Keep = keep;
        Packages = Path.Combine(root, "packages");
        Modules = Path.Combine(root, "modules");
        Empty = Path.Combine(root, "empty");
        Profile = Path.Combine(root, "profile");
        UserModules = Path.Combine(Profile, "data", "rook", "user-modules");
        Registry = Path.Combine(root, "registry");
        Directory.CreateDirectory(Packages);
        Directory.CreateDirectory(Modules);
        Directory.CreateDirectory(Empty);
        Directory.CreateDirectory(Profile);
    }

    public string Root { get; }

    public bool Keep { get; }

    public string Packages { get; }

    public string Modules { get; }

    public string Empty { get; }

    public string Profile { get; }

    public string UserModules { get; }

    public string Registry { get; }

    public static DevWorkspace Create(bool keep)
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "rook-dev",
            Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(root);
        return new DevWorkspace(root, keep);
    }

    /// <summary>Extracts the exact package archive and returns the one module id it carries.</summary>
    public string Extract(string archive)
    {
        ExtractArchive(archive, Modules);
        var roots = Directory.EnumerateDirectories(Modules)
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();
        if (roots.Length != 1)
            throw new InvalidDataException(
                $"The package contains {roots.Length} top-level directories; expected one module.");
        var id = Path.GetFileName(roots[0]);
        if (string.IsNullOrWhiteSpace(id))
            throw new InvalidDataException("The package has no module directory.");
        return id;
    }

    /// <summary>Copies the launcher's bundled modules beside the development module. A game can
    /// still use shared providers and the base plugin set without reading the user module root.</summary>
    public int CopyBundled(string launcherBaseDirectory, string excludeId)
    {
        var bundled = Path.Combine(launcherBaseDirectory, "modules");
        if (!Directory.Exists(bundled))
            return 0;
        var copied = 0;
        foreach (var directory in Directory.EnumerateDirectories(bundled))
        {
            var name = Path.GetFileName(directory);
            if (string.Equals(name, excludeId, StringComparison.Ordinal))
                continue;
            if (Directory.Exists(Path.Combine(Modules, name)))
                continue;
            CopyDirectory(directory, Path.Combine(Modules, name));
            copied++;
        }
        return copied;
    }

    /// <summary>Writes a single-entry registry around the packed archive so the native registry
    /// checker can validate the exact bytes a developer is about to run.</summary>
    public string WriteRegistry(string archive, string moduleId)
    {
        var manifestPath = Path.Combine(Modules, moduleId, "module.json");
        if (!File.Exists(manifestPath))
            throw new InvalidDataException(
                $"The package does not contain '{moduleId}/module.json'.");
        var manifest = JsonNode.Parse(File.ReadAllText(manifestPath))
            ?? throw new InvalidDataException("module.json is not an object.");
        var version = Text(manifest["version"]);
        var kind = Text(manifest["kind"]) ?? "extension";
        var minHostApi = manifest["minHostApi"]?.GetValue<int>()
            ?? throw new InvalidDataException("module.json has no integer minHostApi.");
        var dependencies = new JsonArray();
        if (manifest["after"] is JsonArray after)
        {
            foreach (var dependency in after)
            {
                var id = Text(dependency);
                if (string.IsNullOrWhiteSpace(id))
                    continue;
                dependencies.Add(new JsonObject
                {
                    ["id"] = id,
                    ["range"] = "*",
                });
            }
        }

        var packages = Path.Combine(Registry, "packages");
        var entries = Path.Combine(Registry, "modules");
        Directory.CreateDirectory(packages);
        Directory.CreateDirectory(entries);
        var archiveName = Path.GetFileName(archive);
        File.Copy(archive, Path.Combine(packages, archiveName), overwrite: true);
        var entry = new JsonObject
        {
            ["id"] = moduleId,
            ["version"] = version,
            ["kind"] = kind,
            ["displayName"] = moduleId,
            ["summary"] = "dev audit package",
            ["package"] = new JsonObject { ["url"] = $"packages/{archiveName}" },
            ["dependencies"] = dependencies,
            ["minHostApi"] = minHostApi,
        };
        var entryPath = Path.Combine(entries, moduleId + ".json");
        File.WriteAllText(
            entryPath,
            entry.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
        return entryPath;
    }

    public static string Sha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    public void Dispose()
    {
        if (Keep)
            return;
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static void ExtractArchive(string archive, string destination)
    {
        var listing = RunTar(["-tzf", archive], TimeSpan.FromMinutes(2));
        if (listing.ExitCode != 0)
            throw new InvalidDataException($"tar could not list the package: {listing.Output}");
        foreach (var raw in listing.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var member = raw.TrimEnd('/');
            if (member.Length == 0)
                continue;
            if (Path.IsPathRooted(member)
                || member.Replace('\\', '/').Split('/').Any(part => part == ".."))
            {
                throw new InvalidDataException($"package member '{member}' escapes the module root");
            }
        }
        var extract = RunTar(
            ["-xzf", archive, "-C", destination, "--no-same-owner", "--no-same-permissions"],
            TimeSpan.FromMinutes(2));
        if (extract.ExitCode != 0)
            throw new InvalidDataException($"tar could not extract the package: {extract.Output}");
    }

    private static (int ExitCode, string Output) RunTar(
        IReadOnlyList<string> arguments,
        TimeSpan timeout)
    {
        var start = new ProcessStartInfo
        {
            FileName = "tar",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        using var process = new Process { StartInfo = start };
        try
        {
            process.Start();
        }
        catch (Exception exception) when (
            exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            throw new InvalidDataException(
                "tar is required to unpack a module package on this host.", exception);
        }
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        if (!process.WaitForExit((int)timeout.TotalMilliseconds))
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            throw new InvalidDataException("tar exceeded its extraction deadline.");
        }
        return (process.ExitCode, stdout + stderr);
    }

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    public static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source))
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: true);
        foreach (var directory in Directory.EnumerateDirectories(source))
            CopyDirectory(directory, Path.Combine(destination, Path.GetFileName(directory)));
    }
}
