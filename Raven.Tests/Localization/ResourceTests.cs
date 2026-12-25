using System.Xml.Linq;

namespace Raven.Tests.Localization;

public class ResourceTests
{
    private static readonly HashSet<string> OutputDirectories =
        new(StringComparer.OrdinalIgnoreCase) { "bin", "obj", "artifacts", "publish", "TestResults", "x64", "x86", "arm64" };

    [Fact]
    public void LanguagesHaveIdenticalResourceKeys()
    {
        var resources = ReadResources();
        Assert.Equal(["de-de", "en-us", "hu-HU", "ko-kr", "ru-ru", "tr-TR"], resources.Keys.Order(StringComparer.Ordinal));
        var reference = resources["en-us"];
        var differences = resources.SelectMany(language =>
            reference.Except(language.Value).Select(key => $"{language.Key}: missing {key}")
                .Concat(language.Value.Except(reference).Select(key => $"{language.Key}: unexpected {key}")))
            .Order(StringComparer.Ordinal).ToArray();

        Assert.True(differences.Length == 0, string.Join(Environment.NewLine, differences));
    }

    [Fact]
    public void EveryXamlUidHasAPropertyKeyInEveryLanguage()
    {
        var appDirectory = FindAppDirectory();
        var resources = ReadResources();
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        var uids = EnumerateSourceXaml(appDirectory).SelectMany(file =>
            XDocument.Load(file).Descendants().Attributes(xaml + "Uid")
                .Select(attribute => (File: Path.GetRelativePath(appDirectory, file), Uid: attribute.Value)))
            .ToArray();
        Assert.NotEmpty(uids);
        var missing = uids.SelectMany(uid => resources
            .Where(language => !language.Value.Any(key =>
                key.StartsWith(uid.Uid + ".", StringComparison.Ordinal) && key.Length > uid.Uid.Length + 1))
            .Select(language => $"{uid.File}: {uid.Uid} has no property key in {language.Key}"))
            .Order(StringComparer.Ordinal).ToArray();

        Assert.True(missing.Length == 0, string.Join(Environment.NewLine, missing));
    }

    private static Dictionary<string, HashSet<string>> ReadResources() =>
        Directory.EnumerateFiles(Path.Combine(FindAppDirectory(), "Strings"), "Resources.resw", SearchOption.AllDirectories)
            .ToDictionary(file => Path.GetFileName(Path.GetDirectoryName(file))!,
                file => XDocument.Load(file).Root!.Elements("data")
                    .Select(entry => (string)entry.Attribute("name")!)
                    .ToHashSet(StringComparer.Ordinal), StringComparer.Ordinal);

    private static IEnumerable<string> EnumerateSourceXaml(string directory)
    {
        foreach (var file in Directory.EnumerateFiles(directory, "*.xaml"))
        {
            yield return file;
        }

        foreach (var child in Directory.EnumerateDirectories(directory))
        {
            if (OutputDirectories.Contains(Path.GetFileName(child)))
            {
                continue;
            }

            foreach (var file in EnumerateSourceXaml(child))
            {
                yield return file;
            }
        }
    }

    private static string FindAppDirectory()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Raven.slnx")))
            {
                return Path.Combine(directory.FullName, "Raven");
            }
        }

        throw new DirectoryNotFoundException("Could not find the Raven source tree above the test output directory.");
    }
}
