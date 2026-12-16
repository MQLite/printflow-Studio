using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PrintFlow.Workflow.Prn;

namespace PrintFlow.App.ViewModels;

public sealed partial class ExternalTiffDraftViewModel
{
    [ObservableProperty] private string _paperWidth = "570";
    [ObservableProperty] private string _gap = "10";
    [ObservableProperty] private TiffRotation _rotation;
    private ExternalTiffLayout? _preview;
    public ExternalTiffLayout? ConfirmedLayout { get; private set; }
    public PrnLayout? Layout => _preview?.Layout;
    public IEnumerable<ExternalTiffDraftLine> PreviewLines => _preview is null ? [] : Lines;
    public string? PreviewIdentity { get; private set; }
    public bool CanConfirmLayout => _preview is not null && ConfirmedLayout is null && Ready;
    public string PageSummary
    {
        get
        {
            if (Layout is not { } p) return "";
            string summary = string.Format(CultureInfo.CurrentCulture, this["Prn_Page"],
                p.PageWidthMm, p.HeightMm, p.Placements.Count);
            return p.ReducedHorizontalGapMm is { } gap
                ? summary + Environment.NewLine + string.Format(CultureInfo.CurrentCulture, this["TiffLayout_ReducedGap"], gap)
                : summary;
        }
    }

    public IEnumerable<string> PlacementDetails
    {
        get
        {
            if (_preview is not { } preview) yield break;
            var names = preview.Inputs.ToDictionary(i => i.Id, ExternalTiffDraftLine.Label);
            foreach (var p in preview.Layout.Placements)
                yield return string.Format(CultureInfo.CurrentCulture, this["TiffLayout_Placement"],
                    names[p.ReviewId.Value], p.CopyNumber, p.XMm, p.YMm, p.WidthMm, p.HeightMm, p.RotationDegrees);
        }
    }

    partial void OnPaperWidthChanged(string value) => InvalidateLayout();
    partial void OnGapChanged(string value) => InvalidateLayout();
    partial void OnRotationChanged(TiffRotation value) => InvalidateLayout();
    partial void OnBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanConfirmLayout));
        OnPropertyChanged(nameof(CanGenerate));
        OnPropertyChanged(nameof(GenerationIdentity));
        OnPropertyChanged(nameof(CanInspect));
        OnPropertyChanged(nameof(CanRecover));
        OnPropertyChanged(nameof(RecoveryIdentity));
        OnPropertyChanged(nameof(CanRetry));
        OnPropertyChanged(nameof(RetryIdentity));
        OnPropertyChanged(nameof(CanOpenFolder));
    }

    private void InvalidateLayout()
    {
        PreviewCommand.Cancel();
        SetPreview(null);
        Message = "";
    }

    private void SetPreview(ExternalTiffLayout? preview)
    {
        _preview = preview;
        ConfirmedLayout = null;
        _requestId = null;
        PreviewIdentity = preview is null ? null : Guid.NewGuid().ToString("N");
        OnPropertyChanged(nameof(Layout));
        OnPropertyChanged(nameof(PreviewLines));
        OnPropertyChanged(nameof(PlacementDetails));
        OnPropertyChanged(nameof(PageSummary));
        OnPropertyChanged(nameof(PreviewIdentity));
        OnPropertyChanged(nameof(ConfirmedLayout));
        OnPropertyChanged(nameof(CanConfirmLayout));
        OnPropertyChanged(nameof(CanGenerate));
        OnPropertyChanged(nameof(GenerationIdentity));
    }

    [RelayCommand(IncludeCancelCommand = true)]
    private Task PreviewAsync(CancellationToken token) => Run(async () =>
    {
        SetPreview(null);
        if (Lines.Count == 0 || Lines.Any(line => !line.Saved))
        {
            Message = this["TiffLayout_SaveInputs"];
            return;
        }
        if (!ParseMillimetres(PaperWidth, out double width) || !ParseMillimetres(Gap, out double gap) || gap < 10)
        {
            Message = this["TiffLayout_InvalidPaper"];
            return;
        }
        var inputs = Array.AsReadOnly(Lines.Select(line => line.Item).ToArray());
        var preset = new PrnPreset(PrnDeviceProfile.Workstation.Name, width, gap, PrnDeviceProfile.WorkstationDriverProfile);
        var rotation = Rotation;
        try
        {
            var plan = await PrnLayoutPlanner.PlanExternalAsync(inputs, preset, rotation, token);
            if (token.IsCancellationRequested) return;
            if (plan.IsSuccess) SetPreview(new(inputs, preset, rotation, plan.Value));
            else Message = plan.Failure.Context.TryGetValue("fileName", out var name)
                ? string.Format(CultureInfo.CurrentCulture, this["TiffLayout_TooWide"], name)
                : $"{this["TiffDraft_Failed"]} {plan.Failure.TechnicalDetail}";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    });

    [RelayCommand]
    private Task ConfirmLayoutAsync()
    {
        if (!CanConfirmLayout || _preview is not { } shown) return Task.CompletedTask;
        return Run(async () =>
        {
            if (ExportOptions is not null && !await ExportOptions.ValidateAsync()) return;
            bool matches;
            try { matches = await Task.Run(() => draft.MatchesInputs(shown.Inputs)); }
            catch { SetPreview(null); throw; }
            if (!matches || !ReferenceEquals(shown, _preview))
            {
                SetPreview(null);
                Message = this["TiffLayout_Changed"];
                return;
            }
            ConfirmedLayout = shown;
            _requestId = Guid.NewGuid();
            Message = this["TiffLayout_Confirmed"];
            OnPropertyChanged(nameof(ConfirmedLayout));
            OnPropertyChanged(nameof(CanConfirmLayout));
        });
    }
}
