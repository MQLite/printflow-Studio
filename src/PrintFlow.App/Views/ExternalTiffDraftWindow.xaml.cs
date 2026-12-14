using System.Windows;
using Microsoft.Win32;
using PrintFlow.App.ViewModels;

namespace PrintFlow.App.Views;

public partial class ExternalTiffDraftWindow : Window
{
    private readonly ExternalTiffDraftViewModel _draft;

    public ExternalTiffDraftWindow(ExternalTiffDraftViewModel draft)
    {
        InitializeComponent();
        DataContext = _draft = draft;
        Loaded += async (_, _) => await _draft.LoadAsync();
        Closing += (_, e) => e.Cancel = _draft.Busy;
    }

    private async void ChooseFiles(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = _draft["TiffDraft_Add"],
            Filter = "TIFF|*.tif;*.tiff",
            Multiselect = true,
            ForcePreviewPane = true,
        };
        if (dialog.ShowDialog(this) == true) await _draft.ImportAsync(dialog.FileNames);
    }
}
