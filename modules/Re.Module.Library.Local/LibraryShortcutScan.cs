using System.Buffers.Binary;
using System.Text;

namespace Re.Module.Library.Local;

/// <summary>Reads Windows shell shortcuts (<c>.lnk</c>) without invoking the shell. The parser
/// follows the MS-SHLLINK layout only far enough to resolve the local target, arguments, working
/// directory and icon; it never executes the shortcut or starts its target.</summary>
internal static class WindowsShortcutScan
{
    private static readonly HashSet<string> SkippedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".svn", "node_modules", "redist", "_CommonRedist", "__redist", "dotnet",
    };

    internal static ScannedGameDiscovery Discover(
        IReadOnlyList<string> directories,
        int depth,
        bool requireGameTarget)
    {
        var entries = new List<ScannedGameFile>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var shadowed = 0;
        foreach (var directory in directories)
        {
            if (!Directory.Exists(directory))
                continue;
            Walk(directory, directory, depth, requireGameTarget, entries, seen, ref shadowed);
        }
        return new ScannedGameDiscovery(entries, entries.Count, shadowed);
    }

    private static void Walk(
        string root,
        string directory,
        int depth,
        bool requireGameTarget,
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
            if (IsSkipped(file) || !IsShortcut(file))
                continue;
            var sourceId = Relative(root, file);
            if (!seen.Add(sourceId))
            {
                shadowed++;
                continue;
            }
            entries.Add(new ScannedGameFile(
                file, WindowsShortcutReader.Read(file, sourceId, requireGameTarget)));
        }

        if (depth <= 0)
            return;
        foreach (var child in children.OrderBy(path => path, StringComparer.Ordinal))
        {
            if (IsSkipped(child) || IsReparsePoint(child))
                continue;
            if (SkippedDirectories.Contains(Path.GetFileName(child)))
                continue;
            Walk(root, child, depth - 1, requireGameTarget, entries, seen, ref shadowed);
        }
    }

    private static bool IsShortcut(string path) =>
        Path.GetExtension(path).Equals(".lnk", StringComparison.OrdinalIgnoreCase);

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

/// <summary>Reads one <c>.lnk</c> file. The parser reads the header, link target id list, link
/// info and the Unicode/ANSI string block; unknown extra-data blocks are ignored.</summary>
internal static class WindowsShortcutReader
{
    private const uint HeaderSize = 0x4C;
    private const uint HasLinkTargetIdList = 0x0000_0001;
    private const uint HasLinkInfo = 0x0000_0002;
    private const uint HasName = 0x0000_0004;
    private const uint HasWorkingDir = 0x0000_0010;
    private const uint HasArguments = 0x0000_0020;
    private const uint HasIconLocation = 0x0000_0040;
    private const uint IsUnicode = 0x0000_0080;

    private static readonly byte[] ShellLinkClsid =
    [
        0x01, 0x14, 0x02, 0x00, 0x00, 0x00, 0x00, 0x00,
        0xC0, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x46,
    ];

    private static readonly string[] GamePathMarkers =
    [
        "/steamapps/", "/steamlibrary/", "/steam/", "/games/", "/game/",
        "/epic games/", "/gog games/", "/gog galaxy/", "/riot games/", "/battle.net/",
        "/blizzard/", "/ubisoft/", "/ea games/", "/origin games/", "/rockstar games/",
        "/amazon games/", "/itch/", "/minecraft", "/roblox", "/xboxgames/",
        "/gameloft/", "/nexon/", "/wargaming.net/", "/square enix/", "/bethesda.net/",
    ];

    internal static ScannedGameReadResult Read(
        string shortcut,
        string sourceId,
        bool requireGameTarget)
    {
        var name = Path.GetFileNameWithoutExtension(shortcut);
        var baseId = LibraryScanIds.Slug(name);
        if (ExecutableScan.IsInstallerName(name))
            return Skipped(sourceId, baseId, name, "installer-or-helper");

        byte[] data;
        try
        {
            data = File.ReadAllBytes(shortcut);
        }
        catch (Exception exception) when (exception is
            IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return Skipped(sourceId, baseId, name, "shortcut-could-not-be-read");
        }

        if (!TryParse(
                data,
                out var target,
                out var arguments,
                out var workingDirectory,
                out var displayName,
                out var icon,
                out var reason))
        {
            return Skipped(sourceId, baseId, name, reason);
        }

        target = ResolveTarget(shortcut, target);
        var targetName = Path.GetFileNameWithoutExtension(target);
        if (ExecutableScan.IsInstallerName(targetName))
            return Skipped(sourceId, baseId, name, "installer-or-helper");
        if (!File.Exists(target))
            return Skipped(sourceId, baseId, name, "shortcut-target-not-found");
        if (!Path.GetExtension(target).Equals(".exe", StringComparison.OrdinalIgnoreCase))
            return Skipped(sourceId, baseId, name, "shortcut-target-is-not-an-executable");
        if (requireGameTarget
            && !LooksLikeGamePath(target)
            && !LooksLikeGameFolder(sourceId))
        {
            return new ScannedGameReadResult(
                false, null, sourceId, baseId, name, "not-a-game-shortcut");
        }

        var resolvedName = string.IsNullOrWhiteSpace(displayName)
            ? targetName
            : displayName.Trim();
        var resolvedBaseId = LibraryScanIds.Slug(resolvedName);
        return new ScannedGameReadResult(
            true,
            new ScannedGameCandidate(
                sourceId,
                "start-menu",
                shortcut,
                resolvedBaseId,
                resolvedName,
                target,
                string.IsNullOrWhiteSpace(arguments) ? null : arguments.Trim(),
                string.IsNullOrWhiteSpace(workingDirectory)
                    || !Directory.Exists(workingDirectory)
                        ? Path.GetDirectoryName(target)
                        : workingDirectory,
                IconPath(icon),
                null),
            sourceId,
            resolvedBaseId,
            resolvedName,
            null);
    }

    private static ScannedGameReadResult Skipped(
        string sourceId,
        string baseId,
        string name,
        string reason) =>
        new(true, null, sourceId, baseId, name, reason);

    private static bool TryParse(
        byte[] data,
        out string target,
        out string? arguments,
        out string? workingDirectory,
        out string? name,
        out string? icon,
        out string reason)
    {
        target = string.Empty;
        arguments = null;
        workingDirectory = null;
        name = null;
        icon = null;
        reason = "shortcut-is-not-a-shell-link";
        if (data.Length < HeaderSize
            || BinaryPrimitives.ReadUInt32LittleEndian(data) != HeaderSize
            || !data.AsSpan(4, ShellLinkClsid.Length).SequenceEqual(ShellLinkClsid))
        {
            return false;
        }

        var flags = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(20));
        var unicode = (flags & IsUnicode) != 0;
        var offset = (int)HeaderSize;
        if ((flags & HasLinkTargetIdList) != 0 && !TryReadIdList(data, ref offset))
        {
            reason = "shortcut-structure-is-invalid-or-unsupported";
            return false;
        }

        string? localBase = null;
        string? suffix = null;
        if ((flags & HasLinkInfo) != 0
            && !TryReadLinkInfo(data, ref offset, out localBase, out suffix))
        {
            reason = "shortcut-structure-is-invalid-or-unsupported";
            return false;
        }

        if (((flags & HasName) != 0
                && !TryReadString(data, ref offset, unicode, out name))
            || ((flags & HasWorkingDir) != 0
                && !TryReadString(data, ref offset, unicode, out workingDirectory))
            || ((flags & HasArguments) != 0
                && !TryReadString(data, ref offset, unicode, out arguments))
            || ((flags & HasIconLocation) != 0
                && !TryReadString(data, ref offset, unicode, out icon)))
        {
            reason = "shortcut-structure-is-invalid-or-unsupported";
            return false;
        }

        if (string.IsNullOrWhiteSpace(localBase) && string.IsNullOrWhiteSpace(suffix))
        {
            reason = "shortcut-has-no-local-target";
            return false;
        }

        target = string.IsNullOrWhiteSpace(localBase)
            ? suffix!
            : string.IsNullOrWhiteSpace(suffix)
                ? localBase
                : Path.Combine(localBase, suffix);
        return true;
    }

    private static bool TryReadIdList(byte[] data, ref int offset)
    {
        if (offset + sizeof(ushort) > data.Length)
            return false;
        var size = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset));
        offset += sizeof(ushort);
        if (size > data.Length - offset)
            return false;
        offset += size;
        return true;
    }

    private static bool TryReadLinkInfo(
        byte[] data,
        ref int offset,
        out string? localBase,
        out string? suffix)
    {
        localBase = null;
        suffix = null;
        if (offset + 0x1C > data.Length)
            return false;
        var start = offset;
        var size = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(start));
        var header = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(start + 4));
        if (size < 0x1C || size > data.Length - start || header < 0x1C || header > size)
            return false;
        offset += (int)size;

        var localAnsi = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(start + 16));
        var suffixAnsi = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(start + 24));
        var localUnicode = header >= 0x24 && start + 36 <= data.Length
            ? BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(start + 28))
            : 0;
        var suffixUnicode = header >= 0x24 && start + 36 <= data.Length
            ? BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(start + 32))
            : 0;

        localBase = ReadLinkString(data, start, start + (int)size, localUnicode, localAnsi);
        suffix = ReadLinkString(data, start, start + (int)size, suffixUnicode, suffixAnsi);
        return true;
    }

    private static string? ReadLinkString(
        byte[] data,
        int start,
        int end,
        uint unicodeOffset,
        uint ansiOffset)
    {
        if (unicodeOffset != 0)
        {
            var unicode = start + (int)unicodeOffset;
            if (unicode >= start && unicode < end)
            {
                var value = ReadZeroTerminated(data, unicode, end, unicode: true);
                if (value is not null)
                    return value;
            }
        }

        if (ansiOffset == 0)
            return null;
        var offset = start + (int)ansiOffset;
        return offset < start || offset >= end
            ? null
            : ReadZeroTerminated(data, offset, end, unicode: false);
    }

    private static string? ReadZeroTerminated(byte[] data, int offset, int end, bool unicode)
    {
        if (unicode)
        {
            var length = 0;
            while (offset + length + 1 < end
                && (data[offset + length] != 0 || data[offset + length + 1] != 0))
            {
                length += 2;
            }
            return length == 0
                ? null
                : Encoding.Unicode.GetString(data, offset, length);
        }

        var count = 0;
        while (offset + count < end && data[offset + count] != 0)
            count++;
        return count == 0 ? null : Encoding.UTF8.GetString(data, offset, count);
    }

    private static bool TryReadString(
        byte[] data,
        ref int offset,
        bool unicode,
        out string? value)
    {
        value = null;
        if (offset + sizeof(ushort) > data.Length)
            return false;
        var count = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset));
        offset += sizeof(ushort);
        var bytes = unicode ? count * 2 : count;
        if (bytes > data.Length - offset)
            return false;
        value = count == 0
            ? null
            : unicode
                ? Encoding.Unicode.GetString(data, offset, bytes)
                : Encoding.UTF8.GetString(data, offset, bytes);
        offset += bytes;
        return true;
    }

    private static string ResolveTarget(string shortcut, string target)
    {
        try
        {
            if (Path.IsPathRooted(target))
                return Path.GetFullPath(target);
            var directory = Path.GetDirectoryName(shortcut);
            return string.IsNullOrWhiteSpace(directory)
                ? target
                : Path.GetFullPath(Path.Combine(directory, target));
        }
        catch (Exception exception) when (exception is
            ArgumentException or NotSupportedException or PathTooLongException)
        {
            return target;
        }
    }

    private static bool LooksLikeGamePath(string target)
    {
        var path = target.Replace('\\', '/');
        return GamePathMarkers.Any(marker =>
            path.Contains(marker, StringComparison.OrdinalIgnoreCase));
    }

    private static bool LooksLikeGameFolder(string sourceId) =>
        sourceId
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Any(part => part.Equals("Games", StringComparison.OrdinalIgnoreCase)
                || part.Equals("Game", StringComparison.OrdinalIgnoreCase));

    private static string? IconPath(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var icon = value.Trim();
        var comma = icon.LastIndexOf(',');
        if (comma > 0)
            icon = icon[..comma];
        try
        {
            var path = Path.GetFullPath(icon);
            return File.Exists(path) ? path : null;
        }
        catch (Exception exception) when (exception is
            ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }
}
