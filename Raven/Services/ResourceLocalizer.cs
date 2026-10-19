using Raven.Contracts.Services;
using Raven.Helpers;

namespace Raven.Services;

public sealed class ResourceLocalizer : ILocalizer
{
    public string Get(string key) => key.GetLocalized();
    public string Format(string key, params object[] args) => key.GetLocalizedFormat(args);
}
