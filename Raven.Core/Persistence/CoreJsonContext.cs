using System.Text.Json.Serialization;

namespace Raven.Core.Persistence;

/// <summary>
/// Source-generated System.Text.Json metadata for what Raven.Core persists. Reflection-based
/// serialization is disabled once the app is trimmed/NativeAOT-compiled, so the type of every
/// setting in <see cref="Settings.RavenSettings"/> must be registered here.
/// </summary>
[JsonSerializable(typeof(List<Raven.Core.Downloads.DownloadRecord>))]
[JsonSerializable(typeof(Dictionary<string, string>))]
// Automatic updates
[JsonSerializable(typeof(Raven.Core.AutoUpdate.AutoUpdateSettings))]
[JsonSerializable(typeof(List<Raven.Core.AutoUpdate.AutoUpdateRunSummary>))]
[JsonSerializable(typeof(Raven.Core.AutoUpdate.AutoUpdateHandover))]
[JsonSerializable(typeof(Raven.Core.Updates.AvailableUpdate))]
// Setting values
[JsonSerializable(typeof(Raven.Core.Settings.SavedProxySettings))]
[JsonSerializable(typeof(Raven.Core.Settings.NotificationSettings))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(DateTimeOffset?))]
internal sealed partial class CoreJsonContext : JsonSerializerContext;
