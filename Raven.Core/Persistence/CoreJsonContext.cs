using System.Text.Json.Serialization;

namespace Raven.Core.Persistence;

/// <summary>
/// Source-generated System.Text.Json metadata for what Raven.Core persists. Reflection-based
/// serialization is disabled once the app is trimmed/NativeAOT-compiled, so the type of every
/// setting in <see cref="Settings.RavenSettings"/> must be registered here.
/// </summary>
[JsonSerializable(typeof(List<Raven.Core.Downloads.DownloadRecord>))]
[JsonSerializable(typeof(Dictionary<string, string>))]
// Setting values
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(bool?))]
[JsonSerializable(typeof(DateTimeOffset))]
[JsonSerializable(typeof(DateTimeOffset?))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(HashSet<string>))]
internal sealed partial class CoreJsonContext : JsonSerializerContext;
