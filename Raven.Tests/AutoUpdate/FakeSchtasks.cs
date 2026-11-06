using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Raven.Core.AutoUpdate;
using Raven.Tests.Settings;

namespace Raven.Tests.AutoUpdate;

/// <summary>An in-memory Task Scheduler boundary; tests never invoke schtasks.exe.</summary>
internal sealed class FakeSchtasks
{
    public const string UserSid = "S-1-5-21-1000";
    private readonly List<IReadOnlyList<string>> _calls = [];

    public Dictionary<string, int> ExitCodes { get; } = [];
    public Dictionary<string, string> Tasks { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Queue<int> CreateExitCodes { get; } = [];
    public Action<IReadOnlyList<string>>? OnCall { get; set; }

    public IReadOnlyList<IReadOnlyList<string>> Calls
    {
        get { lock (_calls) return _calls.ToList(); }
    }

    public byte[]? LastXmlBytes { get; private set; }

    public async Task<SchtasksResult> RunAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        await Task.Yield();
        cancellationToken.ThrowIfCancellationRequested();
        var args = arguments.ToArray();
        lock (_calls) _calls.Add(args);
        OnCall?.Invoke(args);
        var name = args[Array.IndexOf(args, "/TN") + 1];
        var exit = args[0] == "/Create" && CreateExitCodes.Count > 0
            ? CreateExitCodes.Dequeue() : ExitCodes.GetValueOrDefault(args[0], 0);
        if (args[0] == "/Create")
        {
            LastXmlBytes = await File.ReadAllBytesAsync(args[Array.IndexOf(args, "/XML") + 1], cancellationToken);
            if (exit == 0) Tasks[name] = Encoding.Unicode.GetString(LastXmlBytes).TrimStart('\uFEFF');
        }
        else if (args[0] == "/Query" && !ExitCodes.ContainsKey("/Query"))
            exit = Tasks.ContainsKey(name) ? 0 : 1;
        else if (args[0] == "/Delete" && exit == 0)
            Tasks.Remove(name);

        return new SchtasksResult(exit, exit == 0 && args[0] == "/Query"
            ? Tasks.GetValueOrDefault(name, "") : "ERROR: Access is denied.");
    }

    public AutoUpdateScheduler CreateScheduler(string exe = @"C:\Apps\Raven\Raven.exe") =>
        new(exe, UserSid, RunAsync, NullLogger<AutoUpdateScheduler>.Instance);

    public AutoUpdateService CreateService(MemorySettingsStore settings) =>
        new(settings, CreateScheduler(), NullLogger<AutoUpdateService>.Instance);
}
