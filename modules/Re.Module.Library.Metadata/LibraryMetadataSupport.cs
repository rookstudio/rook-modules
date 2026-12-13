using Re.Module.Sdk;
using Re.Product;

namespace Re.Module.Library.Metadata;

/// <summary>The small path helpers the artwork cache needs. They are deliberately separate from
/// the import scanners so the metadata module does not reference the import module.</summary>
internal static class LibraryMetadataSupport
{
    internal static string? Setting(ModuleOptions options, params string[] names)
    {
        foreach (var name in names)
        {
            if (options.Setting(name) is { Length: > 0 } value)
                return value;
        }

        return null;
    }

    internal static string? ExistingFile(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        try
        {
            var path = Path.GetFullPath(LibraryText.ExpandPath(value));
            return File.Exists(path) ? path : null;
        }
        catch (Exception exception) when (exception is
            ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    internal static string Slug(string? value, string fallback = "game")
    {
        var raw = string.IsNullOrWhiteSpace(value) ? fallback : value.Trim().ToLowerInvariant();
        var slug = new string(raw
            .Select(character => char.IsAsciiLetterOrDigit(character)
                || character is '.' or '_' or '-'
                ? character
                : '-')
            .ToArray()).Trim('-');
        return slug.Length == 0 ? fallback : slug;
    }
}
