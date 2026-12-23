using System.Text.Json.Serialization;

namespace Re.Module.Library;

/// <summary>Source-generated JSON metadata for every machine payload this module returns.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(LibraryEntryList))]
[JsonSerializable(typeof(LibraryEntryDetail))]
[JsonSerializable(typeof(LibraryEntryView))]
[JsonSerializable(typeof(LibraryTargetView))]
[JsonSerializable(typeof(LibraryStepView))]
[JsonSerializable(typeof(LibrarySessionList))]
[JsonSerializable(typeof(LibrarySessionView))]
[JsonSerializable(typeof(LibrarySessionActionResult))]
[JsonSerializable(typeof(LibraryLaunchResult))]
[JsonSerializable(typeof(LibraryCollectionView))]
[JsonSerializable(typeof(LibraryCollectionList))]
internal sealed partial class LibraryJsonContext : JsonSerializerContext;
