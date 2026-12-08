using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Re.Tool.EcosystemSync;

/// <summary>A refused generation step: an input the tool will not guess around.</summary>
internal sealed class SyncException(string message, Exception? inner = null)
    : Exception(message, inner);

/// <summary>One set of JSON options for generated data and one for reading it back strictly.</summary>
internal static class Json
{
    /// <summary>Indented, camelCase, no null omission: the generated files stay diffable.</summary>
    public static readonly JsonSerializerOptions Write = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    /// <summary>Strict reading for files the generator owns; a hand-edit is an error.</summary>
    public static readonly JsonSerializerOptions Read = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
        ReadCommentHandling = JsonCommentHandling.Disallow,
        AllowTrailingCommas = false,
    };

    /// <summary>Serializes with one trailing newline and LF line endings on every platform.</summary>
    public static string Text<T>(T value) =>
        JsonSerializer.Serialize(value, Write)
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .TrimEnd('\n') + "\n";

    /// <summary>Reads a generator-owned document and names it in the failure.</summary>
    public static T Parse<T>(string json, string name)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(json, Read)
                ?? throw new SyncException($"{name}: the document is empty.");
        }
        catch (JsonException exception)
        {
            throw new SyncException($"{name}: {exception.Message}");
        }
    }

    /// <summary>The lower-case SHA-256 of UTF-8 text.</summary>
    public static string Sha256(string text) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    /// <summary>The lower-case SHA-256 of bytes.</summary>
    public static string Sha256(byte[] bytes) =>
        Convert.ToHexStringLower(SHA256.HashData(bytes));
}
