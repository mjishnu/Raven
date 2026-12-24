namespace Raven.Core.Packages;

internal static class MainPackagePolicy
{
    internal static bool IsMain(bool framework, bool resource, bool bundle) => !framework && !resource && !bundle;

    internal static T? Select<T>(IEnumerable<T> packages, Func<T, bool> isMain, Func<T, Version> version)
        where T : class => packages.Where(isMain).MaxBy(version);
}
