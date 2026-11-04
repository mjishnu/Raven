namespace Raven.Core.AutoUpdate;

/// <summary>schtasks.exe failed to change the background update task. The message carries its exit code and output.</summary>
public sealed class AutoUpdateScheduleException(string message) : Exception(message);
