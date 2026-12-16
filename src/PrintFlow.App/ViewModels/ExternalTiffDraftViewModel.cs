using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PrintFlow.App.Resources;
using PrintFlow.Workflow.Ports;
using PrintFlow.Workflow.Prn;

namespace PrintFlow.App.ViewModels;

public sealed partial class ExternalTiffDraftLine : ObservableObject
{
    private readonly Action _invalidate;
    public ExternalTiffDraftLine(ExternalTiffItem item, ReadOnlyMemory<byte> thumbnail, Action invalidate)
    {
        _invalidate = invalidate;
        Item = item;
        Thumbnail = thumbnail;
        _copies = item.Copies.ToString(CultureInfo.CurrentCulture);
        _width = item.WidthMm?.ToString(CultureInfo.CurrentCulture) ?? "";
        _height = item.HeightMm?.ToString(CultureInfo.CurrentCulture) ?? "";
        _saved = item.Confirmed;
    }

    public ExternalTiffItem Item { get; private set; }
    public ReadOnlyMemory<byte> Thumbnail { get; }
    public string FileLabel => Label(Item);
    internal static string Label(ExternalTiffItem item) => $"{item.FileName} · {item.Sha256[..8]}";
    public string Identity => $"{Item.SourcePath}  ·  {Item.Sha256[..12]}";
    [ObservableProperty] private string _copies;
    [ObservableProperty] private string _width;
    [ObservableProperty] private string _height;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Status))] private bool _saved;
    public string Status => Strings.Resolve(Saved ? "TiffDraft_Confirmed" : "TiffDraft_CheckSize");
    partial void OnCopiesChanged(string value) => Edited();
    partial void OnWidthChanged(string value) => Edited();
    partial void OnHeightChanged(string value) => Edited();
    private void Edited() { Saved = false; _invalidate(); }
    internal void Accept(int copies, double width, double height)
    {
        Item = Item with { Copies = copies, WidthMm = width, HeightMm = height, Confirmed = true };
        Saved = true;
    }
}

public sealed partial class ExternalTiffDraftViewModel(IExternalTiffDraft draft,
    ISettingsRepository? settings = null, PrnExportOptionsViewModel? exportOptions = null,
    IExternalPrnJobs? jobs = null, IPrnPublicationService? publication = null,
    ICorrectionFolderShell? shell = null) : ObservableObject
{
    public PrnExportOptionsViewModel? ExportOptions { get; } = exportOptions;
    public string this[string key] => Strings.Resolve(key);
    public ObservableCollection<ExternalTiffDraftLine> Lines { get; } = [];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Ready))] private bool _busy;
    [ObservableProperty] private string _message = "";
    public bool Ready => !Busy;

    internal Task LoadAsync() => Run(async () =>
    {
        InvalidateLayout();
        await LoadHistoryAsync();
        var items = await Task.Run(draft.Read);
        Lines.Clear();
        await AppendLinesAsync(items);
        if (settings is not null && ExportOptions is not null)
        {
            ExportOptions.PropertyChanged -= FolderChanged;
            ExportOptions.PropertyChanged += FolderChanged;
            var result = await settings.ReadAllAsync(default);
            await ExportOptions.LoadAsync(result.IsSuccess ? result.Value : []);
            if (result.IsFailure) Message = string.Format(CultureInfo.CurrentCulture,
                this["Settings_LoadFailed"], result.Failure.Code);
        }
    });

    internal Task ImportAsync(IReadOnlyList<string> paths) => Run(async () =>
    {
        InvalidateLayout();
        var failures = await Task.Run(() => draft.Import(paths));
        var items = await Task.Run(draft.Read);
        var listed = Lines.Select(line => line.Item.Id).ToHashSet();
        await AppendLinesAsync(items.Where(item => !listed.Contains(item.Id)));
        Message = string.Join(Environment.NewLine, failures.Select(f =>
        {
            string detail = f.PageCount is int count
                ? string.Format(CultureInfo.CurrentCulture, this["TiffDraft_Pages"], count)
                : f.Detail;
            return $"{this["TiffDraft_Failed"]} {f.SourcePath} — {detail}";
        }));
    });

    [RelayCommand]
    private Task ConfirmAsync(ExternalTiffDraftLine? line) => Run(async () =>
    {
        if (line is null) return;
        if (!int.TryParse(line.Copies, out int copies) || copies < 1 ||
            !ParseMillimetres(line.Width, out double width) || !ParseMillimetres(line.Height, out double height))
        {
            Message = this["TiffDraft_Invalid"];
            return;
        }
        await Task.Run(() => draft.Confirm(line.Item.Id, copies, width, height));
        line.Accept(copies, width, height);
    });

    private static bool ParseMillimetres(string text, out double value) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out value) && double.IsFinite(value) && value > 0;

    [RelayCommand]
    private Task RemoveAsync(ExternalTiffDraftLine? line) => Run(async () =>
    {
        if (line is null) return;
        InvalidateLayout();
        await Task.Run(() => draft.Remove(line.Item.Id));
        Lines.Remove(line);
    });

    private async Task AppendLinesAsync(IEnumerable<ExternalTiffItem> items)
    {
        foreach (var item in items)
        {
            var thumbnail = await draft.ReadThumbnailAsync(item.Id);
            Lines.Add(new(item, thumbnail, InvalidateLayout));
        }
    }

    private async Task Run(Func<Task> action)
    {
        if (Busy) return;
        Busy = true;
        Message = "";
        try { await action(); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Message = $"{this["TiffDraft_Failed"]} {ex.Message}";
        }
        finally { Publishing = false; Busy = false; }
    }
}
