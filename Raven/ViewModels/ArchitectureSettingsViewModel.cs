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
    private int _editRevision;

    internal Task PendingSave { get; private set; } = Task.CompletedTask;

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

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ErrorMessage))]
    public partial bool HasError { get; private set; }

    public string ErrorMessage => HasError ? "Settings_PreferenceSaveFailed".GetLocalized() : string.Empty;

    public void Refresh()
    {
        ++_editRevision;
        HasError = false;
        _ready = false;
        try
        {
            SelectedArchitectureIndex = Math.Max(0, Array.IndexOf(_values, _architecture.SelectedStoreEdgeArchitecture));
        }
        finally
        {
            _ready = true;
        }
    }

    partial void OnSelectedArchitectureIndexChanged(int value)
    {
        if (_ready && value >= 0 && value < _values.Length)
        {
            HasError = false;
            PendingSave = Task.WhenAll(PendingSave, SaveAsync(_values[value], ++_editRevision));
        }
    }

    private async Task SaveAsync(StoreEdgeFDArch architecture, int revision)
    {
        try { await _architecture.SetSelectedArchitectureAsync(architecture); }
        catch (Exception error)
        {
            _logger.LogError(error, "Failed to save architecture");
            if (revision != _editRevision)
                return;
            Refresh();
            HasError = true;
        }
    }
}
