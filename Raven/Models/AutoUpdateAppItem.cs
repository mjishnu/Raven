using CommunityToolkit.Mvvm.ComponentModel;

namespace Raven.Models;

/// <summary>One installed app in the Automatic updates list; unchecking it leaves it out of background updates.</summary>
public sealed partial class AutoUpdateAppItem(string name, string packageFamilyName, bool isIncluded) : ObservableObject
{
    public string Name { get; } = name;

    public string PackageFamilyName { get; } = packageFamilyName;

    [ObservableProperty]
    public partial bool IsIncluded { get; set; } = isIncluded;
}
