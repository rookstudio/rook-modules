using System.Text.Json.Serialization;

namespace Re.Module.Library.Local;

/// <summary>Source-generated JSON metadata for every machine payload this module returns.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(LibraryScanResult))]
[JsonSerializable(typeof(LibraryScanEntry))]
internal sealed partial class LocalLibraryJsonContext : JsonSerializerContext;
