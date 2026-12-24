using System.Collections.ObjectModel;

namespace Raven.Models;

// Presentation grouping keeps one virtualized scroll host for all update outcomes.
[WinRT.GeneratedBindableCustomProperty]
public sealed partial class UpdateSection(string title) : ObservableCollection<UpdateRow>
{
    public string Title { get; } = title;
}

public sealed partial record UpdateRow(UpdateItem? Item, DownloadItem? Failure, bool IsSelectable)
{
    public override string ToString() => Item?.Title ?? Failure?.Title ?? string.Empty;
}
