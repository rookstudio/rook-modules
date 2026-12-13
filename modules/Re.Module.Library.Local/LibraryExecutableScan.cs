using System.Xml.Linq;

namespace Re.Module.Library.Local;

/// <summary>Discovers executable candidates under explicit roots. The scan never walks a whole
/// disk by itself, never follows a reparse point and never starts a process. Windows <c>.exe</c>
/// files, Linux executables and macOS <c>.app</c> bundles are represented as one candidate each;
/// installer and crash-helper names are reported as skipped instead of imported.</summary>
internal static class ExecutableScan
{
    private static readonly HashSet<string> SkippedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".svn", "node_modules", "redist", "_CommonRedist", "__redist", "dotnet",
    };

    private static readonly string[] InstallerMarkers =
    [
        "unins", "uninstall", "setup", "installer", "install", "update", "updater",
        "crash", "crashpad", "report", "diagnostic", "vcredist", "dxsetup", "ue4prereq",
        "prereq",
    ];

    internal static ScannedGameDiscovery Discover(IReadOnlyList<string> roots, int depth)
    {
        var entries = new List<ScannedGameFile>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var shadowed = 0;
        foreach (var root in roots)
        {
            if (!Directory.Exists(root))
                continue;
            Walk(root, root, depth, entries, seen, ref shadowed);
        }
        return new ScannedGameDiscovery(entries, entries.Count, shadowed);
    }

    private static void Walk(
        string root,
        string directory,
        int depth,
        List<ScannedGameFile> entries,
        HashSet<string> seen,
        ref int shadowed)
    {
        string[] files;
        string[] children;
        try
        {
            files = Directory.GetFiles(directory);
            children = Directory.GetDirectories(directory);
        }
        catch (Exception exception) when (exception is
            IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return;
        }

        foreach (var file in files.OrderBy(path => path, StringComparer.Ordinal))
        {
            if (IsSkipped(file) || !IsExecutable(file))
                continue;
            Add(root, file, entries, seen, ref shadowed);
        }

        if (depth <= 0)
            return;
        foreach (var child in children.OrderBy(path => path, StringComparer.Ordinal))
        {
            if (IsSkipped(child))
                continue;
            if (IsReparsePoint(child))
                continue;
            if (IsMacBundle(child))
            {
                AddBundle(root, child, entries, seen, ref shadowed);
                continue;
            }
            if (SkippedDirectories.Contains(Path.GetFileName(child)))
                continue;
            Walk(root, child, depth - 1, entries, seen, ref shadowed);
        }
    }

    private static void Add(
        string root,
        string file,
        List<ScannedGameFile> entries,
        HashSet<string> seen,
        ref int shadowed)
    {
        var sourceId = Relative(root, file);
        if (!seen.Add(sourceId))
        {
            shadowed++;
            return;
        }

        var name = Path.GetFileNameWithoutExtension(file);
        var baseId = LibraryScanIds.Slug(name);
        if (IsInstaller(name))
        {
            entries.Add(new ScannedGameFile(file, new ScannedGameReadResult(
                true, null, sourceId, baseId, name, "installer-or-helper")));
            return;
        }

        entries.Add(new ScannedGameFile(file, new ScannedGameReadResult(
            true,
            new ScannedGameCandidate(
                sourceId,
                "filesystem",
                file,
                baseId,
                name,
                file,
                null,
                Path.GetDirectoryName(file),
                null,
                null),
            sourceId,
            baseId,
            name,
            null)));
    }

    private static void AddBundle(
        string root,
        string bundle,
        List<ScannedGameFile> entries,
        HashSet<string> seen,
        ref int shadowed)
    {
        var sourceId = Relative(root, bundle);
        if (!seen.Add(sourceId))
        {
            shadowed++;
            return;
        }

        var bundleName = Path.GetFileNameWithoutExtension(bundle);
        var baseId = LibraryScanIds.Slug(bundleName);
        var plist = ReadPlist(Path.Combine(bundle, "Contents", "Info.plist"));
        var name = plist.GetValueOrDefault("CFBundleDisplayName")
            ?? plist.GetValueOrDefault("CFBundleName")
            ?? bundleName;
        var executableName = plist.GetValueOrDefault("CFBundleExecutable");
        var executable = executableName is null
            ? FindBundleExecutable(bundle)
            : Path.Combine(bundle, "Contents", "MacOS", executableName);
        if (!File.Exists(executable))
            executable = FindBundleExecutable(bundle);
        if (executable is null)
        {
            entries.Add(new ScannedGameFile(bundle, new ScannedGameReadResult(
                true, null, sourceId, baseId, name, "app-bundle-without-executable")));
            return;
        }

        var icon = FindBundleIcon(bundle, plist.GetValueOrDefault("CFBundleIconFile"));
        entries.Add(new ScannedGameFile(bundle, new ScannedGameReadResult(
            true,
            new ScannedGameCandidate(
                sourceId,
                "macos-app",
                bundle,
                baseId,
                name,
                executable,
                null,
                Path.GetDirectoryName(executable),
                icon,
                null),
            sourceId,
            baseId,
            name,
            null)));
    }

    private static string? FindBundleExecutable(string bundle)
    {
        var directory = Path.Combine(bundle, "Contents", "MacOS");
        if (!Directory.Exists(directory))
            return null;
        try
        {
            return Directory.EnumerateFiles(directory)
                .OrderBy(path => path, StringComparer.Ordinal)
                .FirstOrDefault();
        }
        catch (Exception exception) when (exception is
            IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? FindBundleIcon(string bundle, string? configured)
    {
        var resources = Path.Combine(bundle, "Contents", "Resources");
        if (!Directory.Exists(resources))
            return null;
        if (!string.IsNullOrWhiteSpace(configured))
        {
            var candidate = Path.Combine(resources, configured);
            if (File.Exists(candidate))
                return candidate;
            if (!Path.HasExtension(candidate) && File.Exists(candidate + ".icns"))
                return candidate + ".icns";
        }
        try
        {
            return Directory.EnumerateFiles(resources, "*.icns")
                .OrderBy(path => path, StringComparer.Ordinal)
                .FirstOrDefault();
        }
        catch (Exception exception) when (exception is
            IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static Dictionary<string, string> ReadPlist(string path)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!File.Exists(path))
            return values;
        try
        {
            var document = XDocument.Load(path);
            var dictionary = document.Root?.Element("dict");
            if (dictionary is null)
                return values;
            var children = dictionary.Elements().ToArray();
            for (var index = 0; index + 1 < children.Length; index++)
            {
                if (children[index].Name.LocalName != "key")
                    continue;
                var value = children[index + 1];
                if (value.Name.LocalName == "string")
                    values[children[index].Value] = value.Value;
            }
        }
        catch (Exception exception) when (exception is
            System.Xml.XmlException or IOException or UnauthorizedAccessException)
        {
            // A binary plist is legal; the bundle name and executable fallback still work.
        }
        return values;
    }

    private static bool IsExecutable(string path)
    {
        var extension = Path.GetExtension(path);
        if (extension.Equals(".exe", StringComparison.OrdinalIgnoreCase))
            return true;
        if (OperatingSystem.IsWindows())
            return false;
        if (extension is ".so" or ".dylib" or ".dll" or ".a" or ".o")
            return false;
        try
        {
            var mode = File.GetUnixFileMode(path);
            return (mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute
                | UnixFileMode.OtherExecute)) != 0;
        }
        catch (Exception exception) when (exception is
            IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    private static bool IsMacBundle(string path) =>
        Path.GetExtension(path).Equals(".app", StringComparison.OrdinalIgnoreCase)
        && Directory.Exists(path);

    private static bool IsInstaller(string name) =>
        InstallerMarkers.Any(marker =>
            name.Contains(marker, StringComparison.OrdinalIgnoreCase));

    private static bool IsSkipped(string path) =>
        Path.GetFileName(path).StartsWith(".", StringComparison.Ordinal);

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception exception) when (exception is
            IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static string Relative(string root, string path) =>
        Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');
}
