namespace Raven.Hosting;

public sealed record LaunchArgs(int? WaitForPid)
{
    public static LaunchArgs Parse(string[] args)
    {
        var index = Array.IndexOf(args, "--wait-for-pid");
        return new(index >= 0 && index + 1 < args.Length && int.TryParse(args[index + 1], out var pid)
            ? pid : null);
    }
}
