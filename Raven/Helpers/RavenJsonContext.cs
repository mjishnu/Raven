using System.Text.Json;
using System.Text.Json.Serialization;
using Raven.Models;

namespace Raven.Helpers;

/// <summary>
/// Source-generated System.Text.Json metadata for the app's own persisted types. Reflection-based
/// serialization is disabled once the app is trimmed/NativeAOT-compiled, so any app type passed
/// to <see cref="JsonSerializer"/> must be registered here. Setting values stored through
/// <c>ILocalSettingsService</c> are registered on Raven.Core's <c>CoreJsonContext</c> instead.
/// </summary>
[JsonSerializable(typeof(List<DownloadItem>))]
internal sealed partial class RavenJsonContext : JsonSerializerContext
{
    /// <summary>The same contracts as <see cref="Default"/>, but writing indented JSON.</summary>
    public static RavenJsonContext Indented { get; } = new(new JsonSerializerOptions { WriteIndented = true });
}
