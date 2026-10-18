using StoreListings.Library;

namespace Raven.Core.Settings;

/// <summary>
/// Makes the app's own UI follow the chosen language. The UI host implements it with the Windows App
/// SDK's <c>PrimaryLanguageOverride</c>, which Core can't reference; a host without UI does nothing.
/// </summary>
public interface ILanguageOverride
{
    void Apply(Lang language, Market market);
}
