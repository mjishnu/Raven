using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using Raven.Helpers;
using StoreListings.Library;

namespace Raven.ViewModels;

public sealed partial class ArchitectureSettingsViewModel : ObservableObject
{
    private readonly IArchitectureSelectorService _architecture;
    private readonly ILogger<ArchitectureSettingsViewModel> _logger;
    private readonly StoreEdgeFDArch[] _values = Enum.GetValues<StoreEdgeFDArch>();
    private bool _ready;

    public ArchitectureSettingsViewModel(IArchitectureSelectorService architecture, ILogger<ArchitectureSettingsViewModel> logger)
    {
        _architecture = architecture;
        _logger = logger;
        AllArchitectureNames = _values.Select(value => value.ToString()).ToList();
        SelectedArchitectureIndex = Math.Max(0, Array.IndexOf(_values, architecture.SelectedStoreEdgeArchitecture));
        _ready = true;
    }

    public List<string> AllArchitectureNames { get; }
    [ObservableProperty]
    public partial int SelectedArchitectureIndex { get; set; }

    partial void OnSelectedArchitectureIndexChanged(int value)
    {
        if (_ready && value >= 0 && value < _values.Length)
            _ = _architecture.SetSelectedArchitectureAsync(_values[value]).RunAndLog(_logger, "Save architecture");
    }
}
