namespace Raven.Models;

/// <summary>One background update run as shown in Settings: when it finished, how it ended and which apps it touched.</summary>
public sealed record AutoUpdateRunRow(string When, string Result, string Details);
