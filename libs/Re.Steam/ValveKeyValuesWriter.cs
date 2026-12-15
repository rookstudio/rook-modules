using System.Text;

namespace Re.Steam;

/// <summary>Renders the parsed Valve KeyValues tree in one canonical form. Both Steam config
/// writers use the same renderer so a mapping and a launch-option edit cannot disagree about
/// quoting or indentation.</summary>
internal static class ValveKeyValuesWriter
{
    internal static string Write(IReadOnlyDictionary<string, object> root, int estimatedLength = 0)
    {
        var output = new StringBuilder(estimatedLength + 256);
        WriteObject(output, root, 0);
        return output.ToString();
    }

    private static void WriteObject(
        StringBuilder output,
        IReadOnlyDictionary<string, object> value,
        int depth)
    {
        foreach (var (key, raw) in value)
        {
            var indent = new string('\t', depth);
            output.Append(indent).Append('"').Append(Escape(key)).Append('"');
            if (raw is IReadOnlyDictionary<string, object> child)
            {
                output.Append('\n').Append(indent).Append("{\n");
                WriteObject(output, child, depth + 1);
                output.Append(indent).Append("}\n");
            }
            else
            {
                output.Append(' ').Append('"').Append(Escape(raw as string ?? string.Empty))
                    .Append('"').Append('\n');
            }
        }
    }

    private static string Escape(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal);
}
