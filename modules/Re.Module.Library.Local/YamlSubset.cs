using System.Globalization;
using System.Text.Json;

namespace Re.Module.Library.Local;

/// <summary>A deliberately small YAML reader for installer recipes. It supports the subset the
/// schema uses: indentation maps, block lists, quoted/plain scalars, inline JSON values and
/// literal/folded block scalars. Anchors, aliases, tags, multi-document streams and flow mappings
/// are refused rather than guessed at.</summary>
internal static class YamlSubset
{
    public static object? Parse(string text)
    {
        var lines = Prepare(text);
        if (lines.Count == 0)
            return null;
        var index = 0;
        var value = ParseBlock(lines, ref index, lines[0].Indent);
        if (index != lines.Count)
            throw Invalid(lines[index], "Unexpected indentation after the document.");
        return value;
    }

    private static List<Line> Prepare(string text)
    {
        var lines = new List<Line>();
        var number = 0;
        foreach (var raw in text.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n').Split('\n'))
        {
            number++;
            if (raw.Length == 0)
                continue;
            var indent = 0;
            while (indent < raw.Length && raw[indent] == ' ')
                indent++;
            if (indent < raw.Length && raw[indent] == '\t')
                throw new InstallerException(
                    InstallerErrors.RecipeInvalid,
                    $"YAML line {number} starts with a tab; use spaces.");
            var content = raw[indent..].TrimEnd();
            if (content.Length == 0 || content.StartsWith('#') || content == "---")
                continue;
            lines.Add(new Line(indent, content, number));
        }

        return lines;
    }

    private static object? ParseBlock(List<Line> lines, ref int index, int indent)
    {
        if (index >= lines.Count || lines[index].Indent < indent)
            return null;
        return IsList(lines[index].Text)
            ? ParseList(lines, ref index, indent)
            : ParseMap(lines, ref index, indent);
    }

    private static Dictionary<string, object?> ParseMap(
        List<Line> lines,
        ref int index,
        int indent)
    {
        var map = new Dictionary<string, object?>(StringComparer.Ordinal);
        while (index < lines.Count
            && lines[index].Indent == indent
            && !IsList(lines[index].Text))
        {
            var line = lines[index++];
            if (!TryKey(line.Text, out var key, out var rest))
                throw Invalid(line, "Expected 'key: value'.");
            if (map.ContainsKey(key))
                throw Invalid(line, $"Duplicate key '{key}'.");

            if (rest.Length == 0)
            {
                // YAML permits a block sequence to share the key's indentation. Treat it as the
                // key's child when the next significant line is a list item.
                map[key] = index < lines.Count
                    && (lines[index].Indent > indent
                        || lines[index].Indent == indent && IsList(lines[index].Text))
                    ? ParseBlock(lines, ref index, lines[index].Indent)
                    : null;
            }
            else if (IsBlockScalar(rest))
            {
                map[key] = ParseBlockScalar(lines, ref index, indent, rest, line);
            }
            else
            {
                map[key] = ParseScalar(rest, line);
            }
        }

        return map;
    }

    private static List<object?> ParseList(List<Line> lines, ref int index, int indent)
    {
        var list = new List<object?>();
        while (index < lines.Count
            && lines[index].Indent == indent
            && IsList(lines[index].Text))
        {
            var line = lines[index++];
            var rest = line.Text[1..].TrimStart();
            if (rest.Length == 0)
            {
                list.Add(index < lines.Count && lines[index].Indent > indent
                    ? ParseBlock(lines, ref index, lines[index].Indent)
                    : null);
                continue;
            }

            if (!TryKey(rest, out var key, out var value))
            {
                list.Add(ParseScalar(rest, line));
                continue;
            }

            var map = new Dictionary<string, object?>(StringComparer.Ordinal);
            if (value.Length == 0)
            {
                map[key] = index < lines.Count && lines[index].Indent > indent
                    ? ParseBlock(lines, ref index, lines[index].Indent)
                    : null;
            }
            else if (IsBlockScalar(value))
            {
                map[key] = ParseBlockScalar(lines, ref index, indent + 2, value, line);
            }
            else
            {
                map[key] = ParseScalar(value, line);
            }

            if (index < lines.Count && lines[index].Indent > indent)
            {
                var childIndent = lines[index].Indent;
                if (IsList(lines[index].Text))
                    throw Invalid(lines[index], "A list item cannot also be a map.");
                var more = ParseMap(lines, ref index, childIndent);
                foreach (var (moreKey, moreValue) in more)
                    map[moreKey] = moreValue;
            }

            list.Add(map);
        }

        return list;
    }

    private static string ParseBlockScalar(
        List<Line> lines,
        ref int index,
        int parentIndent,
        string marker,
        Line line)
    {
        if (marker is not ("|" or ">" or "|-" or ">-"))
            throw Invalid(line, $"Unsupported block scalar '{marker}'.");

        var content = new List<string>();
        while (index < lines.Count && lines[index].Indent > parentIndent)
            content.Add(lines[index++].Text);
        var folded = marker[0] == '>';
        var text = folded
            ? string.Join(' ', content)
            : string.Join('\n', content);
        if (!marker.EndsWith("-", StringComparison.Ordinal))
            text += "\n";
        return text;
    }

    private static object? ParseScalar(string value, Line line)
    {
        var text = StripComment(value).Trim();
        if (text.Length == 0)
            return null;
        if (text.StartsWith("\"", StringComparison.Ordinal))
        {
            try
            {
                return JsonSerializer.Deserialize<string>(text);
            }
            catch (JsonException)
            {
                throw Invalid(line, "Invalid double-quoted scalar.");
            }
        }

        if (text.StartsWith("'", StringComparison.Ordinal))
        {
            if (text.Length < 2 || !text.EndsWith("'", StringComparison.Ordinal))
                throw Invalid(line, "Unterminated single-quoted scalar.");
            return text[1..^1].Replace("''", "'", StringComparison.Ordinal);
        }

        if (text is "true" or "True" or "TRUE")
            return true;
        if (text is "false" or "False" or "FALSE")
            return false;
        if (text is "null" or "Null" or "NULL" or "~")
            return null;
        if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var integer))
            return integer;
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
            return number;
        if (text.StartsWith("[", StringComparison.Ordinal) || text.StartsWith("{", StringComparison.Ordinal))
        {
            try
            {
                using var document = JsonDocument.Parse(text);
                return document.RootElement.Clone();
            }
            catch (JsonException)
            {
                // A flow collection is only accepted as JSON; plain YAML is not guessed at.
                throw Invalid(line, "Only JSON flow collections are supported.");
            }
        }

        return text;
    }

    private static string StripComment(string value)
    {
        var quote = '\0';
        for (var index = 0; index < value.Length; index++)
        {
            var character = value[index];
            if (quote != '\0')
            {
                if (character == quote && (index == 0 || value[index - 1] != '\\'))
                    quote = '\0';
                continue;
            }

            if (character is '"' or '\'')
            {
                quote = character;
                continue;
            }

            if (character == '#' && index > 0 && char.IsWhiteSpace(value[index - 1]))
                return value[..index];
        }

        return value;
    }

    private static bool TryKey(string text, out string key, out string value)
    {
        key = string.Empty;
        value = string.Empty;
        var quote = '\0';
        for (var index = 0; index < text.Length; index++)
        {
            var character = text[index];
            if (quote != '\0')
            {
                if (character == quote && index > 0 && text[index - 1] != '\\')
                    quote = '\0';
                continue;
            }

            if (character is '"' or '\'')
            {
                quote = character;
                continue;
            }

            if (character != ':')
                continue;
            key = text[..index].Trim().Trim('"', '\'');
            value = text[(index + 1)..].Trim();
            return key.Length > 0;
        }

        return false;
    }

    private static bool IsList(string text) =>
        text == "-" || text.StartsWith("- ", StringComparison.Ordinal);

    private static bool IsBlockScalar(string text) =>
        text is "|" or ">" or "|-" or ">-";

    private static InstallerException Invalid(Line line, string message) =>
        new(InstallerErrors.RecipeInvalid, $"YAML line {line.Number}: {message}");

    private sealed record Line(int Indent, string Text, int Number);
}
