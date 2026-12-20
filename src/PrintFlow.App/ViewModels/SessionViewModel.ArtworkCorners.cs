using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PrintFlow.App.Resources;
using PrintFlow.Domain.Outputs;
using PrintFlow.Domain.Sessions;
using PrintFlow.Workflow.Commands;
using PrintFlow.Workflow.Ports;
using PrintFlow.Workflow.Services;

namespace PrintFlow.App.ViewModels;

public sealed partial class SessionViewModel
{
    private ArtworkCornerSettings _cornerDraft = ArtworkCornerSettings.Default;
    private CancellationTokenSource? _cornerPreviewCancellation;
    private ArtworkCornerPreview? _cornerPreview;
    private bool _loadingCornerDraft;
    private bool _cornerPreviewFailed;
    internal Task CornerPreviewLoaded { get; private set; } = Task.CompletedTask;
    private double _cornerRadiusMaximum;

    [ObservableProperty] private bool _cornerRoundingEnabled;
    [ObservableProperty] private string _cornerRadiusText = "10";
    [ObservableProperty] private bool _cornerTopLeft = true;
    [ObservableProperty] private bool _cornerTopRight = true;
    [ObservableProperty] private bool _cornerBottomLeft = true;
    [ObservableProperty] private bool _cornerBottomRight = true;
    [ObservableProperty] private int _cornerPreviewMode;
    [ObservableProperty] private int _cornerPreviewRegion;
    [ObservableProperty] private int _cornerPreviewBackground;

    public bool ShowsArtworkCorners => CanInteractWithLivePage &&
        _session is { ArtworkCornerPreparation: not null,
            CurrentStep: { Step: StepKind.PhotoshopOutput,
                State: StepState.Waiting or StepState.Failed or StepState.RetryRequired or StepState.Interrupted } };

    public bool KeepOriginalCorners
    {
        get => !CornerRoundingEnabled;
        set { if (value) CornerRoundingEnabled = false; }
    }

    public bool HasPendingArtworkCorners => ShowsArtworkCorners &&
        (_cornerDraft != (_session?.ArtworkCorners?.Settings ?? ArtworkCornerSettings.Default) ||
         CornerRoundingEnabled && _cornerPreview?.ValidRadius != true);

    public bool CanConfirmArtworkCorners => ShowsArtworkCorners && !IsBusy &&
        _cornerDraft != (_session?.ArtworkCorners?.Settings ?? ArtworkCornerSettings.Default) &&
        (!CornerRoundingEnabled || _cornerPreview?.ValidRadius == true);

    public IReadOnlyList<string> CornerPresets { get; } = ["3", "5", "10", "15", "20"];
    public IReadOnlyList<string> CornerPreviewModes => CornerLabels("Rounded", "Original", "Removed");
    public IReadOnlyList<string> CornerPreviewRegions => CornerLabels("Full", "TopLeft", "TopRight", "BottomLeft", "BottomRight");
    public IReadOnlyList<string> CornerPreviewBackgrounds => CornerLabels("Checker", "Black", "White");
    public ReadOnlyMemory<byte> CornerPreviewPng => _cornerPreview?.Png ?? ReadOnlyMemory<byte>.Empty;
    public double CornerRadiusMaximum => _cornerRadiusMaximum;
    public double CornerSliderRadius
    {
        get => _cornerDraft.IsValid ? Math.Min(_cornerDraft.RadiusMm, CornerRadiusMaximum) : 0;
        set
        {
            if (_cornerRadiusMaximum > 0 && !_loadingCornerDraft)
                CornerRadiusText = Math.Min(value, Math.Floor(CornerRadiusMaximum * 100) / 100)
                    .ToString("0.##", OperatorCulture.Current);
        }
    }

    public string CornerRadiusHint => !CornerRoundingEnabled ? string.Empty :
        _cornerPreviewFailed ? CornerLabel("Unavailable") :
        _cornerPreview is null ? CornerLabel("Loading") :
        string.Format(OperatorCulture.Current, CornerLabel(_cornerPreview.ValidRadius ? "Limit" : "Invalid"),
            Math.Floor(CornerRadiusMaximum * 100) / 100);

    public string ArtworkCornerSummary
    {
        get
        {
            if ((_session?.ProducedArtworkCorners ?? _session?.ArtworkCorners)?.Settings is not { } settings)
                return string.Empty;
            if (!settings.Applies)
                return CornerKeepLabel;
            ArtworkCorners[] order = [ArtworkCorners.TopLeft, ArtworkCorners.TopRight, ArtworkCorners.BottomLeft, ArtworkCorners.BottomRight];
            string[] labels = CornerLabels("TopLeft", "TopRight", "BottomLeft", "BottomRight");
            var selected = labels.Where((_, position) => (order[position] & settings.Corners) != 0);
            return string.Format(OperatorCulture.Current, CornerLabel("Summary"), settings.RadiusMm, string.Join(" / ", selected));
        }
    }

    public string CornerHeading => CornerLabel("Heading");
    public string CornerKeepLabel => CornerLabel("Keep");
    public string CornerEnableLabel => CornerLabel("Enable");
    public string CornerRadiusLabel => CornerLabel("Radius");
    public string CornerTopLeftLabel => CornerLabel("TopLeft");
    public string CornerTopRightLabel => CornerLabel("TopRight");
    public string CornerBottomLeftLabel => CornerLabel("BottomLeft");
    public string CornerBottomRightLabel => CornerLabel("BottomRight");
    public string CornerWarning => CornerLabel("Warning");
    public string CornerResetLabel => CornerLabel("Reset");
    public string CornerConfirmLabel => CornerLabel("Confirm");
    public string CornerPreviewLabel => CornerLabel("Preview");
    public string CornerZoomLabel => CornerLabel("Zoom");
    public string CornerBackgroundLabel => CornerLabel("Background");
    public string AdjustArtworkCornersLabel => CornerLabel("Adjust");
    public bool CanAdjustReviewedArtworkCorners => IsProductionTiffReview && CanReturnToStep &&
        ReturnTargets.Any(target => target.Step == StepKind.PrintDimensions);

    [RelayCommand]
    private void AdjustArtworkCorners()
    {
        if (!CanAdjustReviewedArtworkCorners || IsBusy)
            return;
        SelectedReturnTarget = ReturnTargets.Single(target => target.Step == StepKind.PrintDimensions);
        BeginReturn();
    }

    [RelayCommand]
    private void ZoomToArtworkCorner(string corner)
    {
        if (!HasTiffReview)
            return;
        ApplyZoom(4);
        ReviewViewport.HorizontalPosition = corner is "TR" or "BR" ? 1 : 0;
        ReviewViewport.VerticalPosition = corner is "BL" or "BR" ? 1 : 0;
    }

    private static string CornerLabel(string key) => Strings.Resolve("ArtworkCorners_" + key);
    private static string[] CornerLabels(params string[] keys) => keys.Select(CornerLabel).ToArray();

    partial void OnCornerRoundingEnabledChanged(bool value)
    {
        OnPropertyChanged(nameof(KeepOriginalCorners));
        EditCornerDraft();
    }
    partial void OnCornerRadiusTextChanged(string value) => EditCornerDraft();
    partial void OnCornerTopLeftChanged(bool value) => EditCornerDraft();
    partial void OnCornerTopRightChanged(bool value) => EditCornerDraft();
    partial void OnCornerBottomLeftChanged(bool value) => EditCornerDraft();
    partial void OnCornerBottomRightChanged(bool value) => EditCornerDraft();
    partial void OnCornerPreviewModeChanged(int value) => RefreshCornerPreview();
    partial void OnCornerPreviewRegionChanged(int value) => RefreshCornerPreview();

    private void EditCornerDraft()
    {
        if (_loadingCornerDraft)
            return;
        bool valid = double.TryParse(CornerRadiusText, NumberStyles.Float, OperatorCulture.Current, out double mm);
        var selected = (CornerTopLeft ? ArtworkCorners.TopLeft : ArtworkCorners.None) |
            (CornerTopRight ? ArtworkCorners.TopRight : ArtworkCorners.None) |
            (CornerBottomLeft ? ArtworkCorners.BottomLeft : ArtworkCorners.None) |
            (CornerBottomRight ? ArtworkCorners.BottomRight : ArtworkCorners.None);
        _cornerDraft = new(CornerRoundingEnabled, valid ? mm : double.NaN, selected);
        if (!CornerRoundingEnabled && !_cornerDraft.IsValid)
        {
            LoadCornerDraft(ArtworkCornerSettings.Default);
            return;
        }
        RefreshCornerPreview();
    }

    private void LoadCornerDraft(ArtworkCornerSettings settings)
    {
        _cornerRadiusMaximum = 0;
        _loadingCornerDraft = true;
        _cornerDraft = settings;
        CornerRoundingEnabled = settings.Enabled;
        CornerRadiusText = settings.RadiusMm.ToString("G", OperatorCulture.Current);
        CornerTopLeft = settings.Corners.HasFlag(ArtworkCorners.TopLeft);
        CornerTopRight = settings.Corners.HasFlag(ArtworkCorners.TopRight);
        CornerBottomLeft = settings.Corners.HasFlag(ArtworkCorners.BottomLeft);
        CornerBottomRight = settings.Corners.HasFlag(ArtworkCorners.BottomRight);
        _loadingCornerDraft = false;
        RefreshCornerPreview();
    }

    [RelayCommand]
    private void SetCornerPreset(string value) => CornerRadiusText = value;

    [RelayCommand]
    private void ResetArtworkCorners() => LoadCornerDraft(ArtworkCornerSettings.Default);

    [RelayCommand]
    private Task ConfirmArtworkCornersAsync(CancellationToken token) =>
        CanConfirmArtworkCorners && _session?.ArtworkCornerPreparation is { } preparation
            ? RunAsync(new WorkflowCommand.SetArtworkCorners(ArtworkCornerDecision.For(preparation,
                _cornerDraft.IsValid ? _cornerDraft : ArtworkCornerSettings.Default)), token)
            : Task.CompletedTask;

    private void RefreshCornerPreview()
    {
        if (_loadingCornerDraft)
            return;
        _cornerPreviewCancellation?.Cancel();
        CornerPreviewLoaded = Task.CompletedTask;
        _cornerPreviewFailed = false;
        _cornerPreview = null;
        NotifyCornerPreview();
        if (ShowsArtworkCorners && CornerRoundingEnabled &&
            _session is { ArtworkCornerPreparation: { } preparation } session)
        {
            var cancellation = new CancellationTokenSource();
            _cornerPreviewCancellation = cancellation;
            CornerPreviewLoaded = LoadCornerPreviewAsync(session, preparation, _cornerDraft, cancellation);
        }
    }

    private async Task LoadCornerPreviewAsync(SessionView session, PhotoshopPreparation preparation,
        ArtworkCornerSettings settings, CancellationTokenSource cancellation)
    {
        try
        {
            await Task.Delay(160, cancellation.Token);
            var result = await _previews.GetArtworkCornerPreviewAsync(session.Id, preparation, settings,
                (ArtworkPreviewMode)CornerPreviewMode, (ArtworkPreviewRegion)CornerPreviewRegion, cancellation.Token);
            if (cancellation.IsCancellationRequested || !ReferenceEquals(_session, session))
                return;
            _cornerPreview = result.IsSuccess ? result.Value : null;
            if (_cornerPreview is { } preview)
                _cornerRadiusMaximum = preview.MaximumRadiusMm;
            _cornerPreviewFailed = result.IsFailure;
            NotifyCornerPreview();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(_cornerPreviewCancellation, cancellation))
                _cornerPreviewCancellation = null;
            cancellation.Dispose();
        }
    }

    private void NotifyCornerPreview()
    {
        OnPropertyChanged(nameof(ShowsArtworkCorners));
        OnPropertyChanged(nameof(CornerPreviewPng));
        OnPropertyChanged(nameof(CornerRadiusHint));
        // A Maximum update can coerce the slider and write its temporary value back.
        _loadingCornerDraft = true;
        OnPropertyChanged(nameof(CornerRadiusMaximum));
        OnPropertyChanged(nameof(CornerSliderRadius));
        _loadingCornerDraft = false;
        OnPropertyChanged(nameof(CanConfirmArtworkCorners));
        OnPropertyChanged(nameof(HasPendingArtworkCorners));
        OnPropertyChanged(nameof(CanRunStep));
        OnPropertyChanged(nameof(CanRunGuidedStep));
        OnPropertyChanged(nameof(ShowsGuidedRunStep));
        // The asynchronous preview can finish after the last session or busy-state update.
        OnPropertyChanged(nameof(RecommendedCommand));
        OnPropertyChanged(nameof(NextStepText));
        OnPropertyChanged(nameof(ArtworkCornerSummary));
        OnPropertyChanged(nameof(CanAdjustReviewedArtworkCorners));
    }
}
