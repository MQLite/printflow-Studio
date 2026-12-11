using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PrintFlow.App.Resources;
using PrintFlow.Workflow.Prn;

namespace PrintFlow.App.ViewModels;

public sealed partial class ExternalTiffDraftLine : ObservableObject
{
    public ExternalTiffDraftLine(ExternalTiffItem item)
    {
        Item = item;
        Copies = item.Copies.ToString(CultureInfo.CurrentCulture);
        Width = item.WidthMm?.ToString(CultureInfo.CurrentCulture) ?? "";
        Height = item.HeightMm?.ToString(CultureInfo.CurrentCulture) ?? "";
        Saved = item.Confirmed;
    }

    public ExternalTiffItem Item { get; }
    public string Identity => $"{Item.SourcePath}  ·  {Item.Sha256[..12]}";
    [ObservableProperty] private string _copies;
    [ObservableProperty] private string _width;
    [ObservableProperty] private string _height;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Status))] private bool _saved;
    public string Status => Strings.Resolve(Saved ? "TiffDraft_Confirmed" : "TiffDraft_CheckSize");
    partial void OnCopiesChanged(string value) => Saved = false;
    partial void OnWidthChanged(string value) => Saved = false;
    partial void OnHeightChanged(string value) => Saved = false;
}

public sealed partial class ExternalTiffDraftViewModel(IExternalTiffDraft draft) : ObservableObject
{
    public string this[string key] => Strings.Resolve(key);
    public ObservableCollection<ExternalTiffDraftLine> Lines { get; } = [];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Ready))] private bool _busy;
    [ObservableProperty] private string _message = "";
    public bool Ready => !Busy;

    internal Task LoadAsync() => Run(async () =>
    {
        var items = await Task.Run(draft.Read);
        Lines.Clear();
        foreach (var item in items) Lines.Add(new(item));
    });

    internal Task ImportAsync(IReadOnlyList<string> paths) => Run(async () =>
    {
        var failures = await Task.Run(() => draft.Import(paths));
        var items = await Task.Run(draft.Read);
        var listed = Lines.Select(line => line.Item.Id).ToHashSet();
        foreach (var item in items.Where(item => !listed.Contains(item.Id))) Lines.Add(new(item));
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
        line.Saved = true;
    });

    private static bool ParseMillimetres(string text, out double value) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out value) && double.IsFinite(value) && value > 0;

    [RelayCommand]
    private Task RemoveAsync(ExternalTiffDraftLine? line) => Run(async () =>
    {
        if (line is null) return;
        await Task.Run(() => draft.Remove(line.Item.Id));
        Lines.Remove(line);
    });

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
        finally { Busy = false; }
    }
}
