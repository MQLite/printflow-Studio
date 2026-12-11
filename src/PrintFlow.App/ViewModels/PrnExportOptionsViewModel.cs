using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PrintFlow.App.Navigation;
using PrintFlow.App.Resources;
using PrintFlow.Domain.Settings;
using PrintFlow.Workflow.Delivery;
using PrintFlow.Workflow.Prn;

namespace PrintFlow.App.ViewModels;

public sealed partial class PrnExportOptionsViewModel(
    IDeliveryFolderPicker picker, IPrnExportFolder folders, PrnDeviceProfile device) : ObservableObject
{
    private string _savedFolder = "";
    private PrnGenerationMethod _savedMethod;
    private PrnGenerationMethod _method;
    public string this[string key] => Strings.Resolve(key);
    public bool OpenSourceAvailable => device.OpenSourceVerified;
    public string OpenSourceLabel => OpenSourceAvailable ? this["PrnExport_OpenSource"] :
        string.Format(CultureInfo.CurrentCulture, this["PrnExport_Unverified"], device.Name);
    public PrnGenerationMethod Method
    {
        get => _method;
        set => SetProperty(ref _method, value == PrnGenerationMethod.OpenSource && OpenSourceAvailable
            ? PrnGenerationMethod.OpenSource : PrnGenerationMethod.Maintop);
    }

    [ObservableProperty] private string _folder = "";
    [ObservableProperty] private string _folderError = "";

    internal async Task LoadAsync(IReadOnlyList<SettingEntry> entries)
    {
        Folder = entries.FirstOrDefault(e => e.Key == SettingKey.PrnExportFolder)?.Value ?? "";
        Method = entries.FirstOrDefault(e => e.Key == SettingKey.PrnGenerationMethod)?.Value ==
            nameof(PrnGenerationMethod.OpenSource) ? PrnGenerationMethod.OpenSource : PrnGenerationMethod.Maintop;
        AcceptSaved();
        await ValidateAsync();
    }

    internal void AcceptSaved() => (_savedFolder, _savedMethod) = (Folder, Method);

    internal IReadOnlyList<SettingEntry> Changes() => Folder == _savedFolder && Method == _savedMethod ? [] :
        [SettingEntry.Text(SettingKey.PrnExportFolder, Folder), SettingEntry.Text(SettingKey.PrnGenerationMethod, Method.ToString())];

    [RelayCommand]
    private async Task BrowseAsync()
    {
        if (picker.PickFolder(this["Prn_ChooseFolder"], Folder) is not { } chosen) return;
        Folder = chosen;
        await ValidateAsync();
    }

    internal async Task<bool> ValidateAsync()
    {
        var folder = Folder;
        if (folder.Length == 0)
        {
            FolderError = "";
            return true;
        }
        var result = await Task.Run(() => folders.Check(folder));
        if (folder != Folder) return false;
        FolderError = result.Code switch
        {
            DeliveryCode.Delivered => "",
            DeliveryCode.DestinationNotWritable => Strings.FinalSave_FailNotWritable,
            DeliveryCode.DestinationUnavailable => Strings.FinalSave_FailUnavailable,
            DeliveryCode.ProtectedDestination => Strings.FinalSave_FailProtected,
            _ => this["PrnExport_UnsupportedFolder"],
        };
        return result.IsSuccess;
    }

    internal void RefreshLanguage() => OnPropertyChanged(string.Empty);
}
