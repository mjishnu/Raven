using Raven.Contracts.Services;

namespace Raven.Tests.AppAdapters;

internal sealed class TestLocalizer : ILocalizer
{
    public static TestLocalizer Instance { get; } = new();
    public string Get(string key) => key;
    public string Format(string key, params object[] args) => key;
}
