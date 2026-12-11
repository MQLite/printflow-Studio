using System.IO;
using System.Windows;
using Microsoft.Win32;

namespace PrintFlow.App.Navigation;

/// <summary>Opens a folder dialog owned by the operator's current window.</summary>
public sealed class OpenFolderDialogPicker : IDeliveryFolderPicker
{
    public string? PickFolder(string dialogTitle, string? initialFolder)
    {
        OpenFolderDialog dialog = new()
        {
            Title = dialogTitle,
            Multiselect = false,
            ValidateNames = true,
        };
        // Start only from the folder the operator can already see; otherwise let Windows choose
        // without PrintFlow supplying a guessed customer or managed folder.
        if (!string.IsNullOrWhiteSpace(initialFolder) && Directory.Exists(initialFolder))
            dialog.InitialDirectory = initialFolder;

        var owner = Application.Current?.Windows.OfType<Window>().FirstOrDefault(window => window.IsActive)
            ?? Application.Current?.MainWindow;
        bool? accepted = owner is not null
            ? dialog.ShowDialog(owner)
            : dialog.ShowDialog();
        return accepted == true ? dialog.FolderName : null;
    }
}
