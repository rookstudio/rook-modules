using System.Text.Json;
using Re.GameKit;

namespace Re.GameFamilies.BepInEx;

/// <summary>Durable file primitives shared by the loader and the profile store. Every write goes
/// through <see cref="AtomicFile"/>; every path is confined with <see cref="PathSafety"/>.</summary>
internal static class BepInExFiles
{
    internal static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web) { WriteIndented = true };

    internal static string Sha256(string path) => AtomicFile.Sha256File(path);

    internal static string Sha256(ReadOnlySpan<byte> bytes) => AtomicFile.Sha256(bytes);

    internal static void WriteAtomic(string path, ReadOnlySpan<byte> bytes) =>
        AtomicFile.Write(path, bytes);

    internal static Task WriteAtomicAsync(
        string path,
        ReadOnlyMemory<byte> bytes,
        CancellationToken ct) => AtomicFile.WriteAsync(path, bytes, ct: ct);

    internal static Task WriteJsonAtomicAsync<T>(
        string path,
        T value,
        CancellationToken ct) =>
        AtomicFile.WriteJsonAsync(path, value, JsonOptions, ct: ct);

    internal static T? ReadJson<T>(string path) => AtomicFile.ReadJson<T>(path, JsonOptions);

    internal static bool IsSafeRelative(string path) => PathSafety.TryRelative(path, out _);

    internal static string CombineChecked(string root, string relative)
    {
        try
        {
            return PathSafety.CombineWithin(root, relative);
        }
        catch (PathSafetyException exception)
        {
            throw new InvalidDataException(exception.Message, exception);
        }
    }
}
