using System.Text;

namespace Re.Steam;

/// <summary>A deliberately small reader for Valve's text KeyValues format. Steam's manifests and
/// library lists are VDF documents; a full serializer is not needed, and a permissive reader that
/// accepts quoted and unquoted tokens covers every shipping form.</summary>
internal static class ValveKeyValues
{
    /// <summary>Parses one VDF document into nested objects. Duplicate keys keep the last value,
    /// matching Valve's own readers.</summary>
    internal static IReadOnlyDictionary<string, object> Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var parser = new Parser(text);
        var value = parser.ReadRoot();
        parser.SkipTrivia();
        if (!parser.End)
            throw new FormatException($"Unexpected token at offset {parser.Position}.");
        return value;
    }

    /// <summary>Reads one string from an object, case-insensitively.</summary>
    internal static string? String(
        IReadOnlyDictionary<string, object>? value,
        string key)
    {
        if (value is null || !value.TryGetValue(key, out var raw))
            return null;
        return raw as string;
    }

    /// <summary>Reads one nested object from an object, case-insensitively.</summary>
    internal static IReadOnlyDictionary<string, object>? Object(
        IReadOnlyDictionary<string, object>? value,
        string key)
    {
        if (value is null || !value.TryGetValue(key, out var raw))
            return null;
        return raw as IReadOnlyDictionary<string, object>;
    }

    private sealed class Parser(string text)
    {
        private int _position;

        internal bool End => _position >= text.Length;

        internal int Position => _position;

        internal IReadOnlyDictionary<string, object> ReadRoot()
        {
            var values = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            while (true)
            {
                SkipTrivia();
                if (End)
                    return values;

                var key = ReadToken();
                SkipTrivia();
                if (End)
                    throw new FormatException($"Missing value for '{key}'.");

                if (TryRead('{'))
                    values[key] = ReadObjectBody();
                else
                    values[key] = ReadToken();
            }
        }

        internal IReadOnlyDictionary<string, object> ReadObject()
        {
            SkipTrivia();
            if (!TryRead('{'))
                throw new FormatException($"Expected '{{' at offset {_position}.");

            var values = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            while (true)
            {
                SkipTrivia();
                if (End)
                    throw new FormatException("Unterminated VDF object.");
                if (TryRead('}'))
                    return values;

                var key = ReadToken();
                SkipTrivia();
                if (End)
                    throw new FormatException($"Missing value for '{key}'.");

                if (TryRead('{'))
                {
                    values[key] = ReadObjectBody();
                }
                else
                {
                    values[key] = ReadToken();
                }
            }
        }

        private IReadOnlyDictionary<string, object> ReadObjectBody()
        {
            var values = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            while (true)
            {
                SkipTrivia();
                if (End)
                    throw new FormatException("Unterminated VDF object.");
                if (TryRead('}'))
                    return values;

                var key = ReadToken();
                SkipTrivia();
                if (End)
                    throw new FormatException($"Missing value for '{key}'.");

                if (TryRead('{'))
                    values[key] = ReadObjectBody();
                else
                    values[key] = ReadToken();
            }
        }

        private string ReadToken()
        {
            SkipTrivia();
            if (End)
                throw new FormatException("Unexpected end of VDF.");

            if (TryRead('"'))
                return ReadQuoted();

            var start = _position;
            while (!End && !char.IsWhiteSpace(text[_position])
                && text[_position] is not '{' and not '}')
            {
                _position++;
            }
            if (_position == start)
                throw new FormatException($"Expected a token at offset {_position}.");
            return text[start.._position];
        }

        private string ReadQuoted()
        {
            var value = new StringBuilder();
            while (!End)
            {
                var current = text[_position++];
                if (current == '"')
                    return value.ToString();
                if (current != '\\')
                {
                    value.Append(current);
                    continue;
                }

                if (End)
                    throw new FormatException("Unterminated escape in a VDF string.");
                var escaped = text[_position++];
                value.Append(escaped switch
                {
                    'n' => '\n',
                    't' => '\t',
                    'r' => '\r',
                    '\\' => '\\',
                    '"' => '"',
                    _ => escaped,
                });
            }
            throw new FormatException("Unterminated VDF string.");
        }

        internal void SkipTrivia()
        {
            while (!End)
            {
                if (char.IsWhiteSpace(text[_position]))
                {
                    _position++;
                    continue;
                }

                if (text[_position] == '/' && _position + 1 < text.Length
                    && text[_position + 1] == '/')
                {
                    _position += 2;
                    while (!End && text[_position] is not '\r' and not '\n')
                        _position++;
                    continue;
                }

                break;
            }
        }

        private bool TryRead(char expected)
        {
            if (End || text[_position] != expected)
                return false;
            _position++;
            return true;
        }
    }
}
