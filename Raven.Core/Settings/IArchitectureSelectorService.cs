using StoreListings.Library;

namespace Raven.Core.Settings;

public interface IArchitectureSelectorService
{
    string SelectedArchRid { get; }

    StoreEdgeFDArch SelectedStoreEdgeArchitecture { get; }

    Task InitializeAsync();

    Task SetSelectedArchitectureAsync(StoreEdgeFDArch architecture);

    Task ResetToDefaultAsync();
}
