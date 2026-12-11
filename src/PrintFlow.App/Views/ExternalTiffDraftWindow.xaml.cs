using System.Windows;
using Microsoft.Win32;
using PrintFlow.App.ViewModels;
using PrintFlow.Workflow.Prn;

namespace PrintFlow.App.Views;

public partial class ExternalTiffDraftWindow : Window
{
    private readonly ExternalTiffDraftViewModel _draft;

    public ExternalTiffDraftWindow(IExternalTiffDraft draft)
    {
        InitializeComponent();
        DataContext = _draft = new(draft);
        Loaded += async (_, _) => await _draft.LoadAsync();
        Closing += (_, e) => e.Cancel = _draft.Busy;
    }

    private async void ChooseFiles(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = _draft["TiffDraft_Add"], Filter = "TIFF|*.tif;*.tiff", Multiselect = true };
        if (dialog.ShowDialog(this) == true) await _draft.ImportAsync(dialog.FileNames);
    }
}
