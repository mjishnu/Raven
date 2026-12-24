using StoreListings.Library;

namespace Raven.Services;

/// <summary>
/// Overrides the app's preferred language so WinUI 3's <c>ResourceLoader</c> loads the
/// correct <c>Resources.resw</c> file. The override is set to the full <c>{lang}-{market}</c>
/// tag and MRT resolves it against the shipped resources: an exact variant wins (e.g.
/// <c>en-GB</c>), otherwise it falls back to the same language (<c>ko-IN</c> → <c>ko-KR</c>),
/// and finally to the PRI's default language (<c>en-US</c>) when nothing matches.
/// </summary>
public sealed class LanguageOverride : ILanguageOverride
{
    public void Apply(Lang language, Market market)
    {
        try
        {
            Microsoft.Windows.Globalization.ApplicationLanguages.PrimaryLanguageOverride =
                $"{language.ToString().ToLowerInvariant()}-{market.ToString().ToUpperInvariant()}";
        }
        catch { }
    }
}
