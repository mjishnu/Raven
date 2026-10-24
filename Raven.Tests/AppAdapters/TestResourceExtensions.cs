// The linked local-install owner only needs resource lookup at the UI boundary.
namespace Raven.Helpers;

public static class TestResourceExtensions
{
    public static string GetLocalized(this string key) => key;
    public static string GetLocalizedFormat(this string key, params object[] args) => key + string.Join(",", args);
}
