using System.Runtime.InteropServices;

namespace Raven.Core.Updates;

public sealed class SelfUpdateOptions
{
    public string ApplicationDirectory { get; init; } = AppContext.BaseDirectory;
    public string WorkspaceRoot { get; init; } = Path.Combine(Path.GetTempPath(), "RavenUpdater");
    public string FailureMarkerPath => Path.Combine(WorkspaceRoot, SelfUpdateFiles.FailureMarker);
    public Version? CurrentVersion { get; init; }
    public string InformationalVersion { get; init; } = string.Empty;
    public Architecture Architecture { get; init; } = RuntimeInformation.ProcessArchitecture;
    public bool IsSelfContained { get; init; } = File.Exists(Path.Combine(AppContext.BaseDirectory, "Microsoft.UI.Xaml.dll"));
}
