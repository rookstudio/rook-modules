using System.Text.Json.Serialization;

namespace Re.Module.Library.Metadata;

/// <summary>Source-generated JSON metadata for every machine payload this module returns.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(LibraryArtworkResult))]
[JsonSerializable(typeof(LibraryArtworkEntry))]
[JsonSerializable(typeof(LibraryMetadataResult))]
internal sealed partial class MetadataLibraryJsonContext : JsonSerializerContext;
