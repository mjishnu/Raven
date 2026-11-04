using Microsoft.Extensions.Logging.Abstractions;
using Raven.Core.AutoUpdate;
using Raven.Tests.Settings;

namespace Raven.Tests.AutoUpdate;

/// <summary>
/// Stands in for schtasks.exe, so no test registers a real scheduled task. It records each call and
/// answers with the exit code set for the command (0 when none is set).
/// </summary>
internal sealed class FakeSchtasks
{
    public const string UserSid = "S-1-5-21-1000";

    private readonly List<IReadOnlyList<string>> _calls = [];

    /// <summary>Exit code by command, the first argument (for example <c>/Create</c>).</summary>
    public Dictionary<string, int> ExitCodes { get; } = [];

    /// <summary>The arguments of each call, oldest first.</summary>
    public IReadOnlyList<IReadOnlyList<string>> Calls
    {
        get
        {
            lock (_calls)
                return _calls.ToList();
        }
    }

    /// <summary>The bytes of the file given to the latest <c>/XML</c>, read while the call runs.</summary>
    public byte[]? LastXmlBytes { get; private set; }

    public async Task<SchtasksResult> RunAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        await Task.Yield();

        var args = arguments.ToArray();
        var xml = Array.IndexOf(args, "/XML");
        if (xml >= 0)
            LastXmlBytes = await File.ReadAllBytesAsync(args[xml + 1], cancellationToken);

        lock (_calls)
            _calls.Add(args);

        return new SchtasksResult(ExitCodes.GetValueOrDefault(args[0], 0), "ERROR: Access is denied.");
    }

    public AutoUpdateScheduler CreateScheduler(string exe = @"C:\Apps\Raven\Raven.exe") =>
        new(exe, UserSid, RunAsync, NullLogger<AutoUpdateScheduler>.Instance);

    public AutoUpdateService CreateService(MemorySettingsStore settings) =>
        new(settings, CreateScheduler(), NullLogger<AutoUpdateService>.Instance);
}
