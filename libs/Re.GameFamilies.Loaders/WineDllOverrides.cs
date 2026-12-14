using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Re.GameKit;

namespace Re.GameFamilies.Loaders;

/// <summary>The result of preparing a Wine/Proton prefix for one loader proxy.</summary>
internal sealed record WineDllOverrideResult(bool Succeeded, bool Changed, string Detail);

/// <summary>Owns the narrow Wine registry change a Windows loader needs under Proton: the
/// loader's proxy DLL must be resolved from the game directory before Wine's builtin copy.
/// It backs up <c>user.reg</c>, writes a receipt beside it, is idempotent, and only removes a
/// value it actually installed. Every durable write is an atomic sibling-file replacement through
/// a link-refusing root; the receipt and backup are persisted before <c>user.reg</c> changes so a
/// crash can be reconciled from either side.</summary>
internal static partial class WineDllOverrides
{
    private const string Section = "[Software\\\\Wine\\\\DllOverrides]";
    private const string ReceiptName = "rook-wine-overrides.json";
    private const string BackupPrefix = "user.reg.rook-backup-";
    private static readonly JsonSerializerOptions ReceiptJson = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>Ensures <paramref name="dll"/> resolves to <paramref name="value"/> for the
    /// prefix. A missing prefix or registry is a non-fatal refusal the caller can surface.</summary>
    public static WineDllOverrideResult Ensure(string prefixDirectory, string dll, string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prefixDirectory);
        ValidateToken(dll, nameof(dll));
        ValidateValue(value, nameof(value));

        var registry = Path.Combine(prefixDirectory, "user.reg");
        var receipt = Path.Combine(prefixDirectory, ReceiptName);
        if (IsSymlink(registry) || Directory.Exists(registry))
            return Refused($"Wine registry '{registry}' is a symbolic link or directory; refusing.");
        if (IsSymlink(receipt) || Directory.Exists(receipt))
            return Refused(
                $"Wine override receipt '{receipt}' is a symbolic link or directory; refusing.");
        if (!File.Exists(registry))
            return new(false, false, $"Wine registry '{registry}' does not exist yet.");
        if (!TryReadReceipt(prefixDirectory, out var owned, out var failure))
            return Refused(failure);

        var registryBytes = File.ReadAllBytes(registry);
        var lines = SplitLines(registryBytes);
        var index = FindOverride(lines, dll, out var current);
        var recovered = false;
        if (!owned.ContainsKey(dll)
            && TryMatchBackup(prefixDirectory, dll, lines, out var recoveredReceipt))
        {
            owned[dll] = recoveredReceipt;
            recovered = true;
        }
        if (index >= 0 && string.Equals(current, value, StringComparison.Ordinal))
        {
            if (recovered)
                WriteReceipt(prefixDirectory, owned);
            return new(true, false, $"Wine already resolves {dll} as {value}.");
        }

        var previous = index >= 0 ? lines[index] : null;
        var restorePrevious = previous;
        if (owned.TryGetValue(dll, out var existing))
        {
            if (index >= 0 && string.Equals(current, existing.Value, StringComparison.Ordinal))
            {
                // Changing our own value keeps the value the user had before launcher ownership.
                restorePrevious = existing.Previous;
            }
            else if (MatchesBackup(prefixDirectory, existing.Backup, lines))
            {
                // The previous receipt was an intent whose registry write did not land.
                restorePrevious = existing.Previous;
            }
        }

        var mode = ExistingMode(registry);
        var backup = Backup(registry, registryBytes, mode);
        var updated = index >= 0
            ? Replace(lines, index, Entry(dll, value))
            : Insert(lines, Section, Entry(dll, value));
        owned[dll] = new Receipt(
            dll,
            value,
            restorePrevious,
            backup,
            DateTimeOffset.UtcNow);
        // The receipt and backup are durable before user.reg is replaced, so either crash point
        // can be reconciled: the receipt records what to restore and the backup proves the prior
        // bytes.
        WriteReceipt(prefixDirectory, owned);
        WriteRegistry(registry, updated, mode);
        return new(true, true, $"Set Wine override {dll}={value} (previous: {(previous ?? "none")}).");
    }

    /// <summary>Removes the override only when the receipt proves this launcher installed it and
    /// the value is still the one it wrote. A crash between the registry change and its receipt,
    /// or between restoring the registry and deleting the receipt, is reconciled from the recorded
    /// backup or the recorded previous line.</summary>
    public static WineDllOverrideResult Remove(string prefixDirectory, string dll)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prefixDirectory);
        ValidateToken(dll, nameof(dll));

        var registry = Path.Combine(prefixDirectory, "user.reg");
        var receiptPath = Path.Combine(prefixDirectory, ReceiptName);
        if (IsSymlink(registry) || Directory.Exists(registry))
            return Refused($"Wine registry '{registry}' is a symbolic link or directory; refusing.");
        if (IsSymlink(receiptPath) || Directory.Exists(receiptPath))
            return Refused(
                $"Wine override receipt '{receiptPath}' is a symbolic link or directory; refusing.");
        if (!TryReadReceipt(prefixDirectory, out var receipt, out var failure))
            return Refused(failure);

        if (!File.Exists(registry))
        {
            if (receipt.Remove(dll))
            {
                PersistReceiptRemoval(prefixDirectory, receipt);
                return new(
                    true,
                    false,
                    $"Wine registry '{registry}' does not exist; removed stale override receipt "
                    + $"for {dll}.");
            }
            return new(true, false, $"Wine registry '{registry}' does not exist.");
        }

        var registryBytes = File.ReadAllBytes(registry);
        var lines = SplitLines(registryBytes);
        var index = FindOverride(lines, dll, out var current);
        if (!receipt.TryGetValue(dll, out var owned))
        {
            if (!TryMatchBackup(prefixDirectory, dll, lines, out var recovered))
                return new(true, false, $"No launcher-owned Wine override for {dll}.");
            owned = recovered;
        }

        var mode = ExistingMode(registry);
        if (index >= 0 && string.Equals(current, owned.Value, StringComparison.Ordinal))
        {
            var backup = Backup(registry, registryBytes, mode);
            var updated = owned.Previous is { } previous
                ? Replace(lines, index, previous)
                : lines.Where((_, position) => position != index).ToList();
            WriteRegistry(registry, updated, mode);
            receipt.Remove(dll);
            PersistReceiptRemoval(prefixDirectory, receipt);
            return new(true, true, $"Removed Wine override {dll}; backup: {backup}.");
        }

        if (IsRestoredState(owned, index, lines))
        {
            receipt.Remove(dll);
            PersistReceiptRemoval(prefixDirectory, receipt);
            return new(
                true,
                false,
                $"Wine override {dll} was already restored; cleaned the stale receipt.");
        }

        if (MatchesBackup(prefixDirectory, owned.Backup, lines))
        {
            var updated = RestorePrevious(lines, index, owned.Previous);
            var changed = !updated.SequenceEqual(lines, StringComparer.Ordinal);
            if (changed)
            {
                _ = Backup(registry, registryBytes, mode);
                WriteRegistry(registry, updated, mode);
            }
            receipt.Remove(dll);
            PersistReceiptRemoval(prefixDirectory, receipt);
            return changed
                ? new(true, true, $"Recovered stale Wine override {dll} from its recorded backup.")
                : new(
                    true,
                    false,
                    $"Wine override {dll} was not applied; cleaned the stale receipt.");
        }

        return new(
            false,
            false,
            $"Wine override {dll} changed outside the launcher; left untouched.");
    }

    private static WineDllOverrideResult Refused(string detail) => new(false, false, detail);

    private static int FindOverride(List<string> lines, string dll, out string? value)
    {
        value = null;
        var key = $"\"{dll}\"=";
        var entered = false;
        for (var i = 0; i < lines.Count; i++)
        {
            var trimmed = lines[i].TrimStart();
            if (trimmed.StartsWith('['))
            {
                if (entered)
                    break;
                entered = IsTargetSection(trimmed, Section);
                continue;
            }
            if (!entered || !trimmed.StartsWith(key, StringComparison.OrdinalIgnoreCase))
                continue;
            var raw = trimmed[key.Length..].Trim();
            if (raw.Length >= 2 && raw[0] == '"' && raw[^1] == '"')
                raw = raw[1..^1];
            value = raw;
            return i;
        }
        return -1;
    }

    private static bool IsTargetSection(string line, string section)
    {
        var trimmed = line.TrimStart();
        return trimmed.StartsWith(section, StringComparison.Ordinal)
            && (trimmed.Length == section.Length || char.IsWhiteSpace(trimmed[section.Length]));
    }

    private static List<string> Insert(List<string> lines, string section, string entry)
    {
        var sectionIndex = lines.FindIndex(line => IsTargetSection(line, section));
        if (sectionIndex >= 0)
        {
            lines.Insert(sectionIndex + 1, entry);
            return lines;
        }
        if (lines.Count > 0 && lines[^1].Length > 0)
            lines.Add(string.Empty);
        lines.Add(section);
        lines.Add(entry);
        return lines;
    }

    private static List<string> Replace(List<string> lines, int index, string entry)
    {
        lines[index] = entry;
        return lines;
    }

    private static List<string> RestorePrevious(
        List<string> lines,
        int index,
        string? previous)
    {
        if (previous is not null)
            return index >= 0 ? Replace(lines, index, previous) : Insert(lines, Section, previous);
        return index >= 0
            ? lines.Where((_, position) => position != index).ToList()
            : lines;
    }

    private static bool IsRestoredState(Receipt owned, int index, List<string> lines)
    {
        if (owned.Previous is null)
            return index < 0;
        if (index < 0)
            return false;
        return string.Equals(
            lines[index].Trim(),
            owned.Previous.Trim(),
            StringComparison.Ordinal);
    }

    private static string Entry(string dll, string value) => $"\"{dll}\"=\"{value}\"";

    private static string Backup(string registry, byte[] bytes, UnixFileMode? mode)
    {
        var stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture);
        // Ensure followed immediately by Remove can land in the same millisecond; a unique suffix
        // keeps every operation's backup separate instead of failing the second write.
        var path = $"{registry}.rook-backup-{stamp}-{Guid.NewGuid():n}";
        if (IsSymlink(path))
            throw new IOException($"Wine registry backup '{path}' is a symbolic link.");
        AtomicFile.Write(path, bytes, mode);
        return path;
    }

    private static void WriteRegistry(string registry, List<string> lines, UnixFileMode? mode)
    {
        var text = lines.Count == 0
            ? string.Empty
            : string.Join(Environment.NewLine, lines) + Environment.NewLine;
        AtomicFile.Write(registry, Encoding.UTF8.GetBytes(text), mode);
    }

    private static List<string> SplitLines(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        using var reader = new StreamReader(
            stream,
            Encoding.UTF8,
            detectEncodingFromByteOrderMarks: true);
        var lines = new List<string>();
        while (reader.ReadLine() is { } line)
            lines.Add(line);
        return lines;
    }

    private static bool TryReadReceipt(
        string prefixDirectory,
        out Dictionary<string, Receipt> receipt,
        out string failure)
    {
        receipt = new Dictionary<string, Receipt>(StringComparer.OrdinalIgnoreCase);
        failure = string.Empty;
        var path = Path.Combine(prefixDirectory, ReceiptName);
        if (!File.Exists(path))
            return true;
        try
        {
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read);
            using var reader = new StreamReader(
                stream,
                Encoding.UTF8,
                detectEncodingFromByteOrderMarks: true);
            var parsed = JsonSerializer.Deserialize<Dictionary<string, Receipt>>(
                reader.ReadToEnd(),
                ReceiptJson);
            if (parsed is null)
            {
                failure =
                    $"Wine override receipt '{path}' is empty or not an object; refusing to "
                    + "continue.";
                return false;
            }
            foreach (var (key, value) in parsed)
            {
                if (string.IsNullOrEmpty(key)
                    || !IsSafeToken(key)
                    || value is null
                    || !string.Equals(key, value.Dll, StringComparison.OrdinalIgnoreCase)
                    || !IsSafeValue(value.Value)
                    || (value.Previous is not null && !IsValidPrevious(value.Previous, key)))
                {
                    failure =
                        $"Wine override receipt '{path}' is malformed; refusing to continue.";
                    return false;
                }
                receipt[key] = value;
            }
            return true;
        }
        catch (JsonException exception)
        {
            failure =
                $"Wine override receipt '{path}' cannot be read ({exception.Message}); refusing "
                + "to continue.";
            return false;
        }
        catch (NotSupportedException exception)
        {
            failure =
                $"Wine override receipt '{path}' cannot be read ({exception.Message}); refusing "
                + "to continue.";
            return false;
        }
    }

    private static void WriteReceipt(
        string prefixDirectory,
        Dictionary<string, Receipt> receipt)
    {
        var path = Path.Combine(prefixDirectory, ReceiptName);
        if (IsSymlink(path) || Directory.Exists(path))
            throw new IOException(
                $"Wine override receipt '{path}' is a symbolic link or directory.");
        AtomicFile.Write(
            path,
            JsonSerializer.SerializeToUtf8Bytes(receipt, ReceiptJson),
            ExistingMode(path));
    }

    private static void PersistReceiptRemoval(
        string prefixDirectory,
        Dictionary<string, Receipt> receipt)
    {
        var path = Path.Combine(prefixDirectory, ReceiptName);
        if (receipt.Count == 0)
        {
            if (File.Exists(path))
                File.Delete(path);
            return;
        }
        WriteReceipt(prefixDirectory, receipt);
    }

    private static bool TryMatchBackup(
        string prefixDirectory,
        string dll,
        List<string> lines,
        out Receipt recovered)
    {
        recovered = null!;
        if (FindOverride(lines, dll, out var value) < 0
            || value is null
            || !IsSafeValue(value))
        {
            return false;
        }

        string[] backups;
        try
        {
            backups = Directory.GetFiles(prefixDirectory, BackupPrefix + "*");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        Array.Sort(backups, StringComparer.Ordinal);
        for (var position = backups.Length - 1; position >= 0; position--)
        {
            var path = backups[position];
            if (IsSymlink(path) || !File.Exists(path))
                continue;
            List<string> backupLines;
            try
            {
                backupLines = SplitLines(File.ReadAllBytes(path));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            if (backupLines.SequenceEqual(lines, StringComparer.Ordinal))
                continue;
            var backupIndex = FindOverride(backupLines, dll, out _);
            var expected = backupLines.ToList();
            if (backupIndex >= 0)
                expected[backupIndex] = Entry(dll, value);
            else
                Insert(expected, Section, Entry(dll, value));
            if (!expected.SequenceEqual(lines, StringComparer.Ordinal))
                continue;
            var previous = backupIndex >= 0 ? backupLines[backupIndex] : null;
            recovered = new Receipt(dll, value, previous, path, DateTimeOffset.UtcNow);
            return true;
        }
        return false;
    }

    private static bool MatchesBackup(
        string prefixDirectory,
        string? backupPath,
        List<string> lines)
    {
        if (string.IsNullOrWhiteSpace(backupPath))
            return false;
        string full;
        try
        {
            full = Path.GetFullPath(backupPath);
            var prefix = Path.TrimEndingDirectorySeparator(
                Path.GetFullPath(prefixDirectory));
            if (!PathSafety.IsWithin(prefix, full)
                || string.Equals(prefix, full, StringComparison.Ordinal)
                || !Path.GetFileName(full).StartsWith(BackupPrefix, StringComparison.Ordinal))
            {
                return false;
            }
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException
            or ArgumentException
            or NotSupportedException
            or PathSafetyException)
        {
            return false;
        }
        if (IsSymlink(full) || !File.Exists(full))
            return false;
        try
        {
            return SplitLines(File.ReadAllBytes(full))
                .SequenceEqual(lines, StringComparer.Ordinal);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static UnixFileMode? ExistingMode(string path)
    {
        if (OperatingSystem.IsWindows() || !File.Exists(path))
            return null;
        try
        {
            return File.GetUnixFileMode(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool IsSymlink(string path)
    {
        try
        {
            if (new FileInfo(path).LinkTarget is not null
                || new DirectoryInfo(path).LinkTarget is not null)
            {
                return true;
            }
            if (!File.Exists(path) && !Directory.Exists(path))
                return false;
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static void ValidateToken(string value, string name)
    {
        if (!IsSafeToken(value))
            throw new ArgumentException($"'{value}' is not a safe DLL name.", name);
    }

    private static bool IsSafeToken(string value) =>
        Regex.IsMatch(value, "^[A-Za-z0-9_.-]{1,64}$");

    private static void ValidateValue(string value, string name)
    {
        if (!IsSafeValue(value))
            throw new ArgumentException("Wine DLL override value is not a single safe token.", name);
    }

    private static bool IsSafeValue(string? value) =>
        !string.IsNullOrEmpty(value)
        && value.Length <= 64
        && !value.Any(ch => ch is '"' or '\r' or '\n');

    private static bool IsValidPrevious(string previous, string dll)
    {
        if (string.IsNullOrEmpty(previous)
            || previous.Length > 1024
            || previous.Contains('\r')
            || previous.Contains('\n'))
        {
            return false;
        }
        return previous.TrimStart().StartsWith(
            $"\"{dll}\"=",
            StringComparison.OrdinalIgnoreCase);
    }

    private sealed record Receipt(
        string Dll,
        string Value,
        string? Previous,
        string? Backup,
        DateTimeOffset ChangedAt);
}
