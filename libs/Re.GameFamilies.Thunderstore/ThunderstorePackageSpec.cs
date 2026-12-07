namespace Re.GameFamilies.Thunderstore;

/// <summary>Parses the package spellings a person types: <c>Namespace/Name</c>,
/// <c>Namespace/Name@version</c>, <c>Namespace-Name</c>, and <c>Namespace-Name-Version</c>.
/// A bare display-name search is resolved by the resolver, not here.</summary>
public sealed record ThunderstorePackageSpec(
    string Namespace,
    string Name,
    string? Version,
    string Raw)
{
    /// <summary>The canonical <c>Namespace/Name</c> key.</summary>
    public string Key => $"{Namespace}/{Name}";

    /// <summary>The canonical <c>Namespace-Name</c> full name.</summary>
    public string FullName => $"{Namespace}-{Name}";

    /// <summary>Parses one package spelling, or throws with an actionable diagnostic.</summary>
    public static ThunderstorePackageSpec Parse(string? text)
    {
        if (TryParse(text, out var spec))
            return spec;
        throw new FormatException(
            $"'{text}' is not a Thunderstore package. Use Namespace/Name, Namespace-Name, "
            + "or Namespace/Name@version.");
    }

    /// <summary>Tries to parse one package spelling without a search fallback.</summary>
    public static bool TryParse(string? text, out ThunderstorePackageSpec spec)
    {
        spec = null!;
        if (string.IsNullOrWhiteSpace(text))
            return false;
        var raw = text.Trim();
        if (raw.Contains('\\') || raw.Contains('\0'))
            return false;
        if (raw.Contains("..", StringComparison.Ordinal) || raw.StartsWith('/'))
            return false;

        var at = raw.IndexOf('@', StringComparison.Ordinal);
        if (at >= 0)
        {
            if (raw.IndexOf('@', at + 1) >= 0)
                return false;
            var version = raw[(at + 1)..];
            var left = raw[..at];
            var parts = left.Split('/');
            if (parts.Length != 2
                || !IsToken(parts[0])
                || !IsName(parts[1])
                || !IsVersion(version))
            {
                return false;
            }
            spec = new ThunderstorePackageSpec(parts[0], parts[1], version, raw);
            return true;
        }

        if (raw.Contains('/', StringComparison.Ordinal))
        {
            var parts = raw.Split('/');
            if (parts.Length != 2 || !IsToken(parts[0]) || !IsName(parts[1]))
                return false;
            spec = new ThunderstorePackageSpec(parts[0], parts[1], null, raw);
            return true;
        }

        var chunks = raw.Split('-');
        if (chunks.Length < 2 || !IsToken(chunks[0]))
            return false;

        string? packageVersion = null;
        var nameEnd = chunks.Length;
        if (chunks.Length >= 3 && IsVersion(chunks[^1]))
        {
            packageVersion = chunks[^1];
            nameEnd = chunks.Length - 1;
        }
        var name = string.Join('-', chunks[1..nameEnd]);
        if (!IsName(name))
            return false;
        spec = new ThunderstorePackageSpec(chunks[0], name, packageVersion, raw);
        return true;
    }

    private static bool IsToken(string value) =>
        value.Length > 0
        && value.All(character =>
            char.IsAsciiLetterOrDigit(character) || character is '_' or '.');

    private static bool IsName(string value) =>
        value.Length > 0
        && value.All(character =>
            char.IsAsciiLetterOrDigit(character) || character is '_' or '.' or '-');

    private static bool IsVersion(string value)
    {
        if (value.Length == 0)
            return false;
        var dot = false;
        foreach (var character in value)
        {
            if (character == '.')
            {
                if (dot)
                    return false;
                dot = true;
                continue;
            }
            if (!char.IsAsciiDigit(character))
                return false;
            dot = false;
        }
        return !dot;
    }
}
