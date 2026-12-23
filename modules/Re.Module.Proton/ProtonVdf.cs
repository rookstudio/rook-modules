using System.Text;

namespace Re.Module.Proton;

/// <summary>A small read-only reader for Steam's text KeyValues documents. The shared Steam
/// assembly keeps its richer reader internal, so the Proton module owns the minimal parser it
/// needs for compatibilitytool.vdf and toolmanifest.vdf without exposing or altering Steam's
/// configuration writer.</summary>
internal static class ProtonVdf
{
    internal static IReadOnlyDictionary<string, object> Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var parser = new Parser(text);
        var root = ReadObject(ref parser, expectClosingBrace: false);
        parser.SkipTrivia();
        if (!parser.End)
            throw new FormatException("Unexpected token in a Valve KeyValues document.");
        return root;
    }

    internal static IReadOnlyDictionary<string, object>? Object(
        IReadOnlyDictionary<string, object>? value,
        string key) =>
        value is not null && value.TryGetValue(key, out var raw)
            ? raw as IReadOnlyDictionary<string, object>
            : null;

    internal static string? String(IReadOnlyDictionary<string, object>? value, string key) =>
        value is not null && value.TryGetValue(key, out var raw)
            ? raw as string
            : null;

    private static Dictionary<string, object> ReadObject(ref Parser parser, bool expectClosingBrace)
    {
        var values = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        while (true)
        {
            parser.SkipTrivia();
            if (parser.End)
            {
                if (expectClosingBrace)
                    throw new FormatException("A Valve KeyValues block is missing its closing brace.");
                return values;
            }
            if (parser.Peek() == '}')
            {
                if (!expectClosingBrace)
                    throw new FormatException("Unexpected closing brace in a Valve KeyValues document.");
                parser.Advance();
                return values;
            }

            var key = parser.ReadToken();
            if (key.Length == 0)
                throw new FormatException("A Valve KeyValues key must not be empty.");
            parser.SkipTrivia();
            if (parser.End)
                throw new FormatException("A Valve KeyValues key has no value.");
            object value;
            if (parser.Peek() == '{')
            {
                parser.Advance();
                value = ReadObject(ref parser, expectClosingBrace: true);
            }
            else
            {
                value = parser.ReadToken();
            }
            values[key] = value;
            parser.SkipConditionals();
        }
    }

    private ref struct Parser
    {
        private readonly string _text;
        private int _position;

        internal Parser(string text)
        {
            _text = text;
            _position = 0;
        }

        internal bool End => _position >= _text.Length;

        internal char Peek() => _text[_position];

        internal void Advance() => _position++;

        internal void SkipTrivia()
        {
            while (!End)
            {
                var character = _text[_position];
                if (char.IsWhiteSpace(character))
                {
                    _position++;
                    continue;
                }
                if (character == '/' && _position + 1 < _text.Length)
                {
                    if (_text[_position + 1] == '/')
                    {
                        _position += 2;
                        while (!End && _text[_position] is not ('\r' or '\n'))
                            _position++;
                        continue;
                    }
                    if (_text[_position + 1] == '*')
                    {
                        _position += 2;
                        while (_position + 1 < _text.Length
                            && !(_text[_position] == '*' && _text[_position + 1] == '/'))
                        {
                            _position++;
                        }
                        _position = Math.Min(_text.Length, _position + 2);
                        continue;
                    }
                }
                break;
            }
        }

        internal void SkipConditionals()
        {
            while (true)
            {
                SkipTrivia();
                if (End || Peek() != '[')
                    return;
                while (!End && _text[_position] != ']')
                    _position++;
                if (!End)
                    _position++;
            }
        }

        internal string ReadToken()
        {
            SkipTrivia();
            if (End)
                return string.Empty;
            if (Peek() == '"')
                return ReadQuoted();
            var start = _position;
            while (!End)
            {
                var character = _text[_position];
                if (char.IsWhiteSpace(character) || character is '{' or '}')
                    break;
                _position++;
            }
            return _text[start.._position];
        }

        private string ReadQuoted()
        {
            _position++;
            var builder = new StringBuilder();
            while (!End)
            {
                var character = _text[_position++];
                if (character == '"')
                    return builder.ToString();
                if (character == '\\' && !End)
                {
                    var escaped = _text[_position++];
                    builder.Append(escaped switch
                    {
                        'n' => '\n',
                        'r' => '\r',
                        't' => '\t',
                        _ => escaped,
                    });
                    continue;
                }
                builder.Append(character);
            }
            throw new FormatException("A quoted Valve KeyValues string is unterminated.");
        }
    }
}
