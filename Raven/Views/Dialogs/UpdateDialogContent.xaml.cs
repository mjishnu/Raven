using Microsoft.UI.Xaml.Controls;

namespace Raven.Views.Dialogs;

public sealed partial class UpdateDialogContent : UserControl
{
    public UpdateDialogContent()
    {
        InitializeComponent();
    }

    public TextBlock StatusMessageTextBlockControl => StatusMessageTextBlock;

    public CheckBox StartupPreferenceCheckBoxControl => StartupPreferenceCheckBox;

    public ProgressBar StatusProgressBarControl => StatusProgressBar;

    public TextBlock StatusProgressTextBlockControl => StatusProgressTextBlock;
}
