using System.Diagnostics;
using System.Security.Principal;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;

namespace Raven.Core.AutoUpdate;

/// <summary>What one schtasks.exe run printed and how it ended.</summary>
internal readonly record struct SchtasksResult(int ExitCode, string Output);

/// <summary>
/// Registers, checks and removes the per-user scheduled task that launches Raven headless for the
/// background update. It needs no admin rights: the task runs as the current user, only while they
/// are signed in, and is created through <c>schtasks /XML</c> because the command-line switches
/// can't set the battery, network and repeat options.
/// </summary>
public sealed partial class AutoUpdateScheduler
{
    public const string LaunchArgument = "--background-update";

    private static readonly XNamespace TaskNamespace = "http://schemas.microsoft.com/windows/2004/02/mit/task";

    private readonly string _userSid;
    private readonly Func<IReadOnlyList<string>, CancellationToken, Task<SchtasksResult>> _schtasks;
    private readonly ILogger<AutoUpdateScheduler> _logger;

    /// <param name="executablePath">Raven.exe; symlinks are resolved, so the task keeps working when the link moves.</param>
    public AutoUpdateScheduler(string executablePath, ILogger<AutoUpdateScheduler> logger)
        : this(ResolveLink(executablePath), CurrentUserSid(), RunSchtasksAsync, logger)
    {
    }

    internal AutoUpdateScheduler(
        string executablePath,
        string userSid,
        Func<IReadOnlyList<string>, CancellationToken, Task<SchtasksResult>> schtasks,
        ILogger<AutoUpdateScheduler> logger)
    {
        ExecutablePath = executablePath;
        TaskName = $@"\Raven AutoUpdate-{userSid}";
        _userSid = userSid;
        _schtasks = schtasks;
        _logger = logger;
    }

    /// <summary>The program the task starts.</summary>
    public string ExecutablePath { get; }

    /// <summary>
    /// The task's name, root-level and per user. Task Scheduler names are machine-wide and another
    /// user's task can't be seen or changed, so a shared name would let one user's registration fail
    /// (or, elevated, overwrite the other's).
    /// </summary>
    public string TaskName { get; }

    /// <exception cref="AutoUpdateScheduleException">schtasks failed.</exception>
    public async Task RegisterAsync(AutoUpdateInterval interval, CancellationToken cancellationToken = default)
    {
        var xml = BuildTaskXml(ExecutablePath, interval, _userSid);
        var file = Path.Combine(Path.GetTempPath(), $"raven-autoupdate-{Guid.NewGuid():N}.xml");
        try
        {
            // schtasks reads the file as UTF-16 with a byte order mark, which Encoding.Unicode writes.
            await File.WriteAllTextAsync(file, xml, Encoding.Unicode, cancellationToken).ConfigureAwait(false);
            await RunCheckedAsync(["/Create", "/TN", TaskName, "/XML", file, "/F"], cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            File.Delete(file);
        }
    }

    public async Task<bool> IsRegisteredAsync(CancellationToken cancellationToken = default) =>
        (await _schtasks(["/Query", "/TN", TaskName], cancellationToken).ConfigureAwait(false)).ExitCode == 0;

    /// <exception cref="AutoUpdateScheduleException">schtasks failed (including "task not found").</exception>
    public Task UnregisterAsync(CancellationToken cancellationToken = default) =>
        RunCheckedAsync(["/Delete", "/TN", TaskName, "/F"], cancellationToken);

    internal static string BuildTaskXml(string executablePath, AutoUpdateInterval interval, string userSid)
    {
        XElement Element(string name, params object[] content) => new(TaskNamespace + name, content);

        var trigger = Element(interval == AutoUpdateInterval.Monthly ? "CalendarTrigger" : "TimeTrigger");
        if (interval != AutoUpdateInterval.Monthly)
            trigger.Add(Element("Repetition", Element("Interval", IntervalDuration(interval)), Element("StopAtDurationEnd", "false")));
        trigger.Add(
            Element("StartBoundary", "2026-01-01T12:00:00"),
            Element("Enabled", "true"),
            Element("RandomDelay", "PT30M"));
        if (interval == AutoUpdateInterval.Monthly)
        {
            trigger.Add(Element("ScheduleByMonth",
                Element("DaysOfMonth", Element("Day", "1")),
                Element("Months",
                    Element("January"), Element("February"), Element("March"), Element("April"),
                    Element("May"), Element("June"), Element("July"), Element("August"),
                    Element("September"), Element("October"), Element("November"), Element("December"))));
        }

        var task = Element(
            "Task",
            new XAttribute("version", "1.2"),
            Element("RegistrationInfo", Element("Description", "Raven: install Microsoft Store app updates in the background.")),
            Element("Triggers", trigger),
            Element(
                "Principals",
                Element(
                    "Principal",
                    new XAttribute("id", "Author"),
                    Element("UserId", userSid),
                    Element("LogonType", "InteractiveToken"),
                    Element("RunLevel", "LeastPrivilege"))),
            Element(
                "Settings",
                Element("MultipleInstancesPolicy", "IgnoreNew"),
                Element("DisallowStartIfOnBatteries", "false"),
                Element("StopIfGoingOnBatteries", "false"),
                Element("StartWhenAvailable", "true"),
                Element("RunOnlyIfNetworkAvailable", "true"),
                Element("IdleSettings", Element("StopOnIdleEnd", "false"), Element("RestartOnIdle", "false")),
                Element("ExecutionTimeLimit", "PT2H"),
                Element("Priority", "7")),
            Element(
                "Actions",
                new XAttribute("Context", "Author"),
                Element("Exec", Element("Command", executablePath), Element("Arguments", LaunchArgument))));

        // A StringWriter makes the XML declaration name UTF-16, matching the file RegisterAsync writes.
        var text = new StringWriter();
        using (var writer = XmlWriter.Create(text))
            new XDocument(task).Save(writer);
        return text.ToString();
    }

    private static string IntervalDuration(AutoUpdateInterval interval) => interval switch
    {
        AutoUpdateInterval.SixHours => "P1D",
        AutoUpdateInterval.TwelveHours => "PT12H",
        AutoUpdateInterval.Daily => "P1D",
        AutoUpdateInterval.Weekly => "P7D",
        _ => throw new ArgumentOutOfRangeException(nameof(interval), interval, null),
    };

    private async Task RunCheckedAsync(string[] arguments, CancellationToken cancellationToken)
    {
        var result = await _schtasks(arguments, cancellationToken).ConfigureAwait(false);
        if (result.ExitCode == 0)
            return;

        LogSchtasksFailed(arguments[0], result.ExitCode, result.Output);
        throw new AutoUpdateScheduleException(
            $"schtasks {arguments[0]} failed with exit code {result.ExitCode}: {result.Output}");
    }

    /// <summary>
    /// The link's final target, or the path itself when it isn't a link or can't be read. The
    /// constructor runs on every launch, so an unreadable path must not throw.
    /// </summary>
    private static string ResolveLink(string path)
    {
        try
        {
            return File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? path;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return path;
        }
    }

    private static string CurrentUserSid()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User?.Value ?? throw new InvalidOperationException("The current Windows user has no SID.");
    }

    /// <summary>Runs schtasks.exe to completion; a cancel kills it.</summary>
    private static async Task<SchtasksResult> RunSchtasksAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "schtasks.exe"))
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        using var process = Process.Start(start) ?? throw new AutoUpdateScheduleException("schtasks.exe did not start.");

        // Read both streams while it runs so a full pipe can't stall it.
        var stdout = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);

        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // It exited on its own just now.
            }

            throw;
        }

        var output = $"{await stdout.ConfigureAwait(false)}{await stderr.ConfigureAwait(false)}".Trim();
        return new SchtasksResult(process.ExitCode, output);
    }

    [LoggerMessage(EventId = 1, Level = LogLevel.Warning, Message = "Background update task: schtasks {Command} failed with exit code {ExitCode}: {Output}")]
    private partial void LogSchtasksFailed(string command, int exitCode, string output);
}
