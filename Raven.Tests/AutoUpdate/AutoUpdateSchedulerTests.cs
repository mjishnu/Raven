using System.Text;
using System.Xml.Linq;
using Microsoft.Extensions.Logging.Abstractions;
using Raven.Core.AutoUpdate;

namespace Raven.Tests.AutoUpdate;

public sealed class AutoUpdateSchedulerTests
{
    private const string TaskName = @"\Raven AutoUpdate-S-1-5-21-1000";

    private static readonly XNamespace TaskNamespace = "http://schemas.microsoft.com/windows/2004/02/mit/task";

    private static string XmlValue(string xml, string path)
    {
        var element = XDocument.Parse(xml).Root!;
        foreach (var name in path.Split('/'))
            element = element.Element(TaskNamespace + name) ?? throw new InvalidOperationException($"No <{name}> in {path}.");
        return element.Value;
    }

    [Theory]
    [InlineData(AutoUpdateInterval.SixHours, "P1D")]
    [InlineData(AutoUpdateInterval.TwelveHours, "PT12H")]
    [InlineData(AutoUpdateInterval.Daily, "P1D")]
    [InlineData(AutoUpdateInterval.Weekly, "P7D")]
    public void TaskXml_RepeatsAtTheChosenInterval(AutoUpdateInterval interval, string expected)
    {
        var xml = AutoUpdateScheduler.BuildTaskXml(@"C:\Apps\Raven\Raven.exe", interval, FakeSchtasks.UserSid);

        Assert.Equal(expected, XmlValue(xml, "Triggers/TimeTrigger/Repetition/Interval"));
    }

    [Fact]
    public void TaskXml_Monthly_RunsOnTheFirstDayOfEveryCalendarMonth()
    {
        var xml = AutoUpdateScheduler.BuildTaskXml(@"C:\Apps\Raven\Raven.exe", AutoUpdateInterval.Monthly, FakeSchtasks.UserSid);
        var root = XDocument.Parse(xml).Root!;
        var trigger = Assert.Single(root.Element(TaskNamespace + "Triggers")!.Elements());

        Assert.Equal(TaskNamespace + "CalendarTrigger", trigger.Name);
        Assert.Equal(["StartBoundary", "Enabled", "RandomDelay", "ScheduleByMonth"], trigger.Elements().Select(element => element.Name.LocalName));
        Assert.Equal("2026-01-01T12:00:00", XmlValue(xml, "Triggers/CalendarTrigger/StartBoundary"));
        Assert.Equal("true", XmlValue(xml, "Triggers/CalendarTrigger/Enabled"));
        Assert.Equal("PT30M", XmlValue(xml, "Triggers/CalendarTrigger/RandomDelay"));
        var schedule = trigger.Element(TaskNamespace + "ScheduleByMonth")!;
        Assert.Equal("1", Assert.Single(schedule.Element(TaskNamespace + "DaysOfMonth")!.Elements()).Value);
        Assert.Equal(
            ["January", "February", "March", "April", "May", "June", "July", "August", "September", "October", "November", "December"],
            schedule.Element(TaskNamespace + "Months")!.Elements().Select(element => element.Name.LocalName));
        Assert.Empty(trigger.Descendants(TaskNamespace + "Repetition"));
    }

    [Fact]
    public void TaskXml_RunsRavenHeadlessAsTheUserWithoutElevation()
    {
        const string exe = @"C:\Apps\Raven\Raven.exe";
        var xml = AutoUpdateScheduler.BuildTaskXml(exe, AutoUpdateInterval.Daily, FakeSchtasks.UserSid);

        Assert.Equal(exe, XmlValue(xml, "Actions/Exec/Command"));
        Assert.Equal("--background-update", XmlValue(xml, "Actions/Exec/Arguments"));
        Assert.Equal(FakeSchtasks.UserSid, XmlValue(xml, "Principals/Principal/UserId"));
        Assert.Equal("InteractiveToken", XmlValue(xml, "Principals/Principal/LogonType"));
        Assert.Equal("LeastPrivilege", XmlValue(xml, "Principals/Principal/RunLevel"));
        Assert.Equal("2026-01-01T12:00:00", XmlValue(xml, "Triggers/TimeTrigger/StartBoundary"));
        Assert.Equal("PT30M", XmlValue(xml, "Triggers/TimeTrigger/RandomDelay"));
        Assert.Equal("true", XmlValue(xml, "Settings/StartWhenAvailable"));
        Assert.Equal("true", XmlValue(xml, "Settings/RunOnlyIfNetworkAvailable"));
        Assert.Equal("false", XmlValue(xml, "Settings/DisallowStartIfOnBatteries"));
        Assert.Equal("IgnoreNew", XmlValue(xml, "Settings/MultipleInstancesPolicy"));
        Assert.Equal("PT2H", XmlValue(xml, "Settings/ExecutionTimeLimit"));
    }

    [Fact]
    public void TaskXml_EscapesThePath()
    {
        const string exe = @"C:\R&D\Raven\Raven.exe";
        var xml = AutoUpdateScheduler.BuildTaskXml(exe, AutoUpdateInterval.Daily, FakeSchtasks.UserSid);

        Assert.Equal(exe, XmlValue(xml, "Actions/Exec/Command"));
    }

    [Fact]
    public void TaskName_IsRootLevelAndPerUser()
    {
        Assert.Equal(TaskName, new FakeSchtasks().CreateScheduler().TaskName);
        Assert.Equal(@"\Raven AutoUpdate-S-1-5-21-2000", new AutoUpdateScheduler(
            @"C:\Apps\Raven\Raven.exe", "S-1-5-21-2000", new FakeSchtasks().RunAsync, NullLogger<AutoUpdateScheduler>.Instance).TaskName);
    }

    [Fact]
    public async Task Register_CreatesTheTaskFromAUtf16File_AndDeletesTheFile()
    {
        var fake = new FakeSchtasks();

        await fake.CreateScheduler().RegisterAsync(AutoUpdateInterval.Daily, TestContext.Current.CancellationToken);

        var call = Assert.Single(fake.Calls);
        Assert.Equal(["/Create", "/TN", TaskName, "/XML"], call.Take(4));
        Assert.Equal("/F", call[^1]);
        var bytes = Assert.IsType<byte[]>(fake.LastXmlBytes);
        Assert.Equal([(byte)0xFF, (byte)0xFE], bytes.Take(2));
        Assert.Contains("encoding=\"utf-16\"", Encoding.Unicode.GetString(bytes), StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(call[4]));
    }

    [Fact]
    public async Task Register_WhenSchtasksFails_ThrowsWithItsOutput()
    {
        var fake = new FakeSchtasks { ExitCodes = { ["/Create"] = 1 } };

        var error = await Assert.ThrowsAsync<AutoUpdateScheduleException>(() =>
            fake.CreateScheduler().RegisterAsync(AutoUpdateInterval.Daily, TestContext.Current.CancellationToken));

        Assert.Contains("Access is denied", error.Message);
        Assert.False(File.Exists(Assert.Single(fake.Calls)[4]));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public async Task IsRegistered_IsTheQueryExitCode(int exitCode, bool expected)
    {
        var fake = new FakeSchtasks { ExitCodes = { ["/Query"] = exitCode } };

        var registered = await fake.CreateScheduler().IsRegisteredAsync(TestContext.Current.CancellationToken);

        Assert.Equal(expected, registered);
        Assert.Equal(["/Query", "/TN", TaskName], Assert.Single(fake.Calls));
    }

    [Fact]
    public async Task Unregister_DeletesTheTask()
    {
        var fake = new FakeSchtasks();

        await fake.CreateScheduler().UnregisterAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["/Delete", "/TN", TaskName, "/F"], Assert.Single(fake.Calls));
    }

    [Fact]
    public async Task Unregister_WhenSchtasksFails_Throws()
    {
        var fake = new FakeSchtasks { ExitCodes = { ["/Delete"] = 1 } };

        await Assert.ThrowsAsync<AutoUpdateScheduleException>(() =>
            fake.CreateScheduler().UnregisterAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Constructor_KeepsThePathOfAFileThatIsNotALink()
    {
        var path = Path.GetTempFileName();
        try
        {
            var scheduler = new AutoUpdateScheduler(path, NullLogger<AutoUpdateScheduler>.Instance);

            Assert.Equal(path, scheduler.ExecutablePath);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Constructor_KeepsThePathWhenItsFolderIsMissing()
    {
        var path = Path.Combine(Path.GetTempPath(), $"raven-missing-{Guid.NewGuid():N}", "Raven.exe");

        var scheduler = new AutoUpdateScheduler(path, NullLogger<AutoUpdateScheduler>.Instance);

        Assert.Equal(path, scheduler.ExecutablePath);
    }
}
