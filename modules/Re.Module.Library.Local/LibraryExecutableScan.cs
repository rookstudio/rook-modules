using System.Text;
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

    internal static ScannedGameDiscovery Discover(
        IReadOnlyList<string> roots,
        int depth,
        bool bundlesOnly = false,
        bool requireGameCategory = false)
    {
        var entries = new List<ScannedGameFile>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var shadowed = 0;
        foreach (var root in roots)
        {
            if (!Directory.Exists(root))
                continue;
            Walk(root, root, depth, bundlesOnly, requireGameCategory, entries, seen, ref shadowed);
        }
        return new ScannedGameDiscovery(entries, entries.Count, shadowed);
    }

    private static void Walk(
        string root,
        string directory,
        int depth,
        bool bundlesOnly,
        bool requireGameCategory,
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

        if (!bundlesOnly)
        {
            foreach (var file in files.OrderBy(path => path, StringComparer.Ordinal))
            {
                if (IsSkipped(file) || !IsExecutable(file))
                    continue;
                Add(root, file, entries, seen, ref shadowed);
            }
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
                AddBundle(root, child, requireGameCategory, entries, seen, ref shadowed);
                continue;
            }
            if (SkippedDirectories.Contains(Path.GetFileName(child)))
                continue;
            Walk(
                root, child, depth - 1, bundlesOnly, requireGameCategory, entries, seen, ref shadowed);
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
        if (IsInstallerName(name))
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
        bool requireGameCategory,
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
        var category = plist.GetValueOrDefault("LSApplicationCategoryType");
        if (requireGameCategory && !IsGameCategory(category))
        {
            entries.Add(new ScannedGameFile(bundle, new ScannedGameReadResult(
                false,
                null,
                sourceId,
                baseId,
                name,
                category is null ? "application-category-missing"
                    : "not-a-game-application")));
            return;
        }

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
            var data = File.ReadAllBytes(path);
            if (data.AsSpan().StartsWith("bplist00"u8))
                return ReadBinaryPlist(data);
            using var stream = new MemoryStream(data, writable: false);
            var document = XDocument.Load(stream);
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
            System.Xml.XmlException or IOException or UnauthorizedAccessException
            or ArgumentException)
        {
            // A malformed plist is legal input for a scan; the bundle-name fallback still works.
        }
        return values;
    }

    private static Dictionary<string, string> ReadBinaryPlist(byte[] data)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        if (data.Length < 40)
            return values;
        var trailer = data.Length - 32;
        var offsetSize = data[trailer + 6];
        var refSize = data[trailer + 7];
        if (offsetSize is 0 or > 8 || refSize is 0 or > 8)
            return values;
        var count = ReadBigEndian(data, trailer + 8, 8);
        var top = ReadBigEndian(data, trailer + 16, 8);
        var table = ReadBigEndian(data, trailer + 24, 8);
        if (count == 0 || count > int.MaxValue || top >= count || table >= (ulong)data.Length)
            return values;

        var offsets = new ulong[count];
        for (ulong index = 0; index < count; index++)
        {
            var position = table + index * offsetSize;
            if (position + offsetSize > (ulong)data.Length)
                return values;
            offsets[index] = ReadBigEndian(data, (int)position, offsetSize);
        }

        var root = offsets[top];
        if (root >= (ulong)data.Length || (data[root] >> 4) != 0xD)
            return values;
        var objectPosition = (int)root + 1;
        if (!TryReadBinaryCount(data, ref objectPosition, data[root] & 0xF, out var entries)
            || entries < 0
            || (ulong)objectPosition + (ulong)entries * refSize * 2 > (ulong)data.Length)
        {
            return values;
        }

        for (var index = 0; index < entries; index++)
        {
            var keyRef = ReadBigEndian(data, objectPosition + index * refSize, refSize);
            var valueRef = ReadBigEndian(
                data, objectPosition + entries * refSize + index * refSize, refSize);
            if (keyRef >= count || valueRef >= count)
                continue;
            var key = ReadBinaryString(data, offsets[keyRef]);
            var value = ReadBinaryString(data, offsets[valueRef]);
            if (key is not null && value is not null)
                values[key] = value;
        }
        return values;
    }

    private static string? ReadBinaryString(byte[] data, ulong offset)
    {
        if (offset >= (ulong)data.Length)
            return null;
        var marker = data[offset];
        var type = marker >> 4;
        if (type is not (0x5 or 0x6))
            return null;
        var position = (int)offset + 1;
        if (!TryReadBinaryCount(data, ref position, marker & 0xF, out var length)
            || length < 0)
        {
            return null;
        }

        var bytes = type == 0x6 ? length * 2 : length;
        if (bytes < 0 || (ulong)position + (ulong)bytes > (ulong)data.Length)
            return null;
        return type == 0x6
            ? Encoding.BigEndianUnicode.GetString(data, position, bytes)
            : Encoding.UTF8.GetString(data, position, bytes);
    }

    private static bool TryReadBinaryCount(
        byte[] data,
        ref int position,
        int low,
        out int count)
    {
        count = 0;
        if (low != 0xF)
        {
            count = low;
            return true;
        }

        if (position >= data.Length || (data[position] >> 4) != 0x1)
            return false;
        var exponent = data[position] & 0xF;
        if (exponent > 3)
            return false;
        var width = 1 << exponent;
        if ((ulong)position + 1 + (ulong)width > (ulong)data.Length)
            return false;
        var value = ReadBigEndian(data, position + 1, width);
        if (value > int.MaxValue)
            return false;
        count = (int)value;
        position += 1 + width;
        return true;
    }

    private static ulong ReadBigEndian(byte[] data, int offset, int width)
    {
        ulong value = 0;
        for (var index = 0; index < width; index++)
            value = (value << 8) | data[offset + index];
        return value;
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

    internal static bool IsInstallerName(string name) =>
        InstallerMarkers.Any(marker =>
            name.Contains(marker, StringComparison.OrdinalIgnoreCase));

    private static bool IsGameCategory(string? category) =>
        !string.IsNullOrWhiteSpace(category)
        && category.Contains("games", StringComparison.OrdinalIgnoreCase);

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
