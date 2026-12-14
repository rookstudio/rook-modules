using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Re.GameFamilies.Loaders;

/// <summary>The result of preparing a Wine/Proton prefix for one loader proxy.</summary>
internal sealed record WineDllOverrideResult(bool Succeeded, bool Changed, string Detail);

/// <summary>Owns the narrow Wine registry change a Windows loader needs under Proton: the
/// loader's proxy DLL must be resolved from the game directory before Wine's builtin copy.
/// It backs up <c>user.reg</c>, writes a receipt beside it, is idempotent, and only removes a
/// value it actually installed.</summary>
internal static partial class WineDllOverrides
{
    private const string Section = "[Software\\\\Wine\\\\DllOverrides]";
    private const string ReceiptName = "rook-wine-overrides.json";

    /// <summary>Ensures <paramref name="dll"/> resolves to <paramref name="value"/> for the
    /// prefix. A missing prefix or registry is a non-fatal refusal the caller can surface.</summary>
    public static WineDllOverrideResult Ensure(string prefixDirectory, string dll, string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prefixDirectory);
        ValidateToken(dll, nameof(dll));
        ValidateValue(value, nameof(value));

        var registry = Path.Combine(prefixDirectory, "user.reg");
        if (!File.Exists(registry))
            return new(false, false, $"Wine registry '{registry}' does not exist yet.");

        var lines = File.ReadAllLines(registry).ToList();
        var index = FindOverride(lines, dll, out var current);
        if (index >= 0 && string.Equals(current, value, StringComparison.Ordinal))
            return new(true, false, $"Wine already resolves {dll} as {value}.");

        var previous = index >= 0 ? lines[index] : null;
        var receipt = ReadReceipt(prefixDirectory);
        if (!receipt.TryGetValue(dll, out var owned))
            owned = new Receipt(dll, value, previous, null, DateTimeOffset.UtcNow);

        var backup = Backup(registry);
        var updated = index >= 0
            ? Replace(lines, index, Entry(dll, value))
            : Insert(lines, Section, Entry(dll, value));
        File.WriteAllLines(registry, updated);
        receipt[dll] = owned with
        {
            Value = value,
            Previous = previous,
            Backup = backup,
            ChangedAt = DateTimeOffset.UtcNow,
        };
        WriteReceipt(prefixDirectory, receipt);
        return new(true, true, $"Set Wine override {dll}={value} (previous: {(previous ?? "none")}).");
    }

    /// <summary>Removes the override only when the receipt proves this launcher installed it and
    /// the value is still the one it wrote.</summary>
    public static WineDllOverrideResult Remove(string prefixDirectory, string dll)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prefixDirectory);
        ValidateToken(dll, nameof(dll));

        var registry = Path.Combine(prefixDirectory, "user.reg");
        if (!File.Exists(registry))
            return new(true, false, $"Wine registry '{registry}' does not exist.");

        var receipt = ReadReceipt(prefixDirectory);
        if (!receipt.TryGetValue(dll, out var owned))
            return new(true, false, $"No launcher-owned Wine override for {dll}.");

        var lines = File.ReadAllLines(registry).ToList();
        var index = FindOverride(lines, dll, out var current);
        if (index < 0 || !string.Equals(current, owned.Value, StringComparison.Ordinal))
            return new(false, false, $"Wine override {dll} changed outside the launcher; left untouched.");

        var backup = Backup(registry);
        var updated = owned.Previous is { } previous
            ? Replace(lines, index, previous)
            : lines.Where((_, position) => position != index).ToList();
        File.WriteAllLines(registry, updated);
        receipt.Remove(dll);
        if (receipt.Count == 0)
            File.Delete(Path.Combine(prefixDirectory, ReceiptName));
        else
            WriteReceipt(prefixDirectory, receipt);
        return new(true, true, $"Removed Wine override {dll}; backup: {backup}.");
    }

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

    private static string Entry(string dll, string value) => $"\"{dll}\"=\"{value}\"";

    private static string Backup(string registry)
    {
        var stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture);
        // Ensure followed immediately by Remove can land in the same millisecond; a unique suffix
        // keeps every operation's backup separate instead of failing the second write.
        var path = $"{registry}.rook-backup-{stamp}-{Guid.NewGuid():n}";
        File.Copy(registry, path, overwrite: false);
        return path;
    }

    private static Dictionary<string, Receipt> ReadReceipt(string prefixDirectory)
    {
        var path = Path.Combine(prefixDirectory, ReceiptName);
        if (!File.Exists(path))
            return new Dictionary<string, Receipt>(StringComparer.OrdinalIgnoreCase);
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, Receipt>>(
                File.ReadAllText(path),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                ?? new Dictionary<string, Receipt>(StringComparer.OrdinalIgnoreCase);
        }
        catch (JsonException)
        {
            return new Dictionary<string, Receipt>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private static void WriteReceipt(string prefixDirectory, Dictionary<string, Receipt> receipt) =>
        File.WriteAllText(
            Path.Combine(prefixDirectory, ReceiptName),
            JsonSerializer.Serialize(receipt, new JsonSerializerOptions { WriteIndented = true }));

    private static void ValidateToken(string value, string name)
    {
        if (!Regex.IsMatch(value, "^[A-Za-z0-9_.-]{1,64}$"))
            throw new ArgumentException($"'{value}' is not a safe DLL name.", name);
    }

    private static void ValidateValue(string value, string name)
    {
        if (value.Length == 0 || value.Length > 64
            || value.Any(ch => ch is '"' or '\r' or '\n'))
            throw new ArgumentException("Wine DLL override value is not a single safe token.", name);
    }

    private sealed record Receipt(
        string Dll,
        string Value,
        string? Previous,
        string? Backup,
        DateTimeOffset ChangedAt);
}
