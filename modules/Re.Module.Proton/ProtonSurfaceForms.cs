using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Re.Module.Proton;

/// <summary>One closed form choice with its provider-owned value and digest fingerprint. Labels
/// are display text only; the provider never treats a submitted label as a path, command or
/// free-form token.</summary>
internal sealed record ProtonFormChoice(
    string Label,
    string? Value,
    bool UnavailableCurrent,
    string Fingerprint);

/// <summary>Shared text, choice and revision helpers for Proton's reviewed surface forms.</summary>
internal static class ProtonSurfaceForm
{
    internal const int MaxFieldLength = 512;
    internal const int MaxChoiceLength = 256;

    internal static ProtonFormChoice? Find(
        IReadOnlyList<ProtonFormChoice> choices,
        string? value)
    {
        if (string.IsNullOrEmpty(value))
            return null;
        foreach (var choice in choices)
        {
            if (string.Equals(choice.Label, value, StringComparison.Ordinal))
                return choice;
        }

        return null;
    }

    internal static bool TryReadSingleChoice(
        IReadOnlyDictionary<string, string>? values,
        string fieldName,
        IReadOnlyList<ProtonFormChoice> choices,
        string invalidMessage,
        out string value,
        out string? error)
    {
        value = string.Empty;
        error = null;
        if (values is null
            || values.Count != 1
            || !values.TryGetValue(fieldName, out var selected))
        {
            error = "Submit only the reviewed field.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(selected)
            || selected.Length > MaxFieldLength
            || selected.Any(char.IsControl)
            || selected.Contains('/')
            || selected.Contains('\\'))
        {
            error = invalidMessage;
            return false;
        }

        if (Find(choices, selected) is null)
        {
            error = invalidMessage;
            return false;
        }

        value = selected;
        return true;
    }

    internal static string UniqueToolLabel(
        string? title,
        string value,
        HashSet<string> used)
    {
        var fallback = CleanChoiceText(value, "Compatibility tool", 128);
        var baseLabel = CleanChoiceText(title, fallback, 200);
        if (used.Add(baseLabel))
            return baseLabel;
        var withValue = CleanChoiceText(
            $"{baseLabel} ({value})",
            baseLabel,
            MaxChoiceLength);
        if (used.Add(withValue))
            return withValue;
        for (var suffix = 2; ; suffix++)
        {
            var label = WithSuffix(
                baseLabel,
                $" ({suffix.ToString(CultureInfo.InvariantCulture)})",
                MaxChoiceLength);
            if (used.Add(label))
                return label;
        }
    }

    internal static string UniqueCurrentLabel(
        string current,
        string fallbackLabel,
        HashSet<string> used)
    {
        var token = CleanChoiceText(current, "Current selection", 128);
        var baseLabel = CleanChoiceText(
            $"{token} (not installed)",
            fallbackLabel,
            MaxChoiceLength);
        if (used.Add(baseLabel))
            return baseLabel;
        for (var suffix = 2; ; suffix++)
        {
            var label = WithSuffix(
                baseLabel,
                $" ({suffix.ToString(CultureInfo.InvariantCulture)})",
                MaxChoiceLength);
            if (used.Add(label))
                return label;
        }
    }

    internal static string CleanChoiceText(string? value, string fallback, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Contains('/') || value.Contains('\\'))
            return fallback;
        var cleaned = value.Any(char.IsControl)
            ? new string(value.Where(character => !char.IsControl(character)).ToArray()).Trim()
            : value.Trim();
        if (cleaned.Length == 0)
            return fallback;
        if (cleaned.Length <= maxLength)
            return cleaned;
        var truncated = cleaned[..maxLength].TrimEnd();
        return truncated.Length == 0 ? fallback : truncated;
    }

    internal static void Append(StringBuilder builder, string? value)
    {
        var text = value ?? string.Empty;
        builder.Append(text.Length.ToString(CultureInfo.InvariantCulture))
            .Append(':')
            .Append(text)
            .Append('\n');
    }

    internal static string Digest(StringBuilder builder) =>
        Convert.ToHexString(SHA512.HashData(Encoding.UTF8.GetBytes(builder.ToString())))
            .ToLowerInvariant();

    private static string WithSuffix(string baseLabel, string suffix, int maxLength)
    {
        var room = maxLength - suffix.Length;
        if (room <= 0)
            return suffix.TrimStart();
        var head = baseLabel.Length <= room ? baseLabel : baseLabel[..room].TrimEnd();
        return head.Length == 0 ? suffix.TrimStart() : head + suffix;
    }
}
