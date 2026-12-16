using System.Globalization;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PrintFlow.App.Navigation;
using PrintFlow.Domain.Results;
using PrintFlow.Workflow.Prn;

namespace PrintFlow.App.ViewModels;

public sealed partial class ExternalTiffDraftViewModel
{
    private Guid? _requestId;

    public bool CanGenerate => Ready && ConfirmedLayout is not null && _requestId.HasValue &&
        jobs is not null && publication is not null && ExportOptions is not null;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(TargetPreview), nameof(GenerationIdentity))]
    private string _prnFileName = "";
    public string? GenerationIdentity => _requestId is null ? null : $"{_requestId:N}|{TargetPreview}";
    public string TargetPreview
    {
        get
        {
            if (ExportOptions?.Folder is not { Length: > 0 } folder) return "";
            try
            {
                return ExternalPrnName.Resolve(folder, PrnFileName, DateOnly.FromDateTime(DateTime.Now),
                    History.Select(row => row.Item.Job.External!.TargetPath));
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
            { return ex.Message; }
        }
    }

    private void FolderChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(PrnExportOptionsViewModel.Folder)) return;
        OnPropertyChanged(nameof(TargetPreview));
        OnPropertyChanged(nameof(GenerationIdentity));
    }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(InspectionText), nameof(CanRecover), nameof(CanRetry),
        nameof(RecoveryIdentity), nameof(RetryIdentity))]
    private PrnInspection? _inspection;
    public bool CanInspect => Ready && publication is IExternalPrnRecovery &&
        SelectedJob?.Item.Progress.Status is PrnJobStatus.NeedsReview or PrnJobStatus.Exporting;
    public bool CanRecover => Ready && Inspection is { CanRecover: true } check &&
        check.JobId == SelectedJob?.Item.Job.JobId;
    public string? RecoveryIdentity => CanRecover ? $"{Inspection!.JobId}|{Inspection.AttemptId}|{Inspection.Sha256}" : null;
    public string InspectionText
    {
        get
        {
            if (Inspection is not { } check) return "";
            var missing = this["TiffExport_Missing"];
            string Mark(bool ok) => ok ? "✓" : missing;
            var raster = check.Raster is { } r
                ? $"{r.Columns} × {r.Rows} · {r.BytesPerPlaneRow} B × {r.Planes} · 720 × 2400 DPI · 2 bit · 8 Pass"
                : missing;
            var next = check.CanRecover ? "Recover" : check.CanRegenerate ? "Regenerate" : "Review";
            return string.Join(Environment.NewLine, new[] {
                $"{check.JobId:N} / {check.AttemptId:N}", check.StagingPath,
                $"{check.Length?.ToString("N0", CultureInfo.CurrentCulture) ?? missing} B · SHA-256 {check.Sha256 ?? missing}",
                $"{this["TiffExport_Raster"]} {raster}",
                $"{this["TiffLayout_Files"]} {Mark(check.InputsVerified)} · RIP {Mark(check.CompletedRip)} · {this["TiffExport_Intent"]} {Mark(check.HasIntent)}",
                check.Detail, this["TiffExport_" + next] }.Where(line => !string.IsNullOrWhiteSpace(line)));
        }
    }

    [RelayCommand]
    private Task InspectAsync() => !CanInspect || SelectedJob is not { } row ? Task.CompletedTask : Run(async () =>
    {
        Inspection = null;
        var result = await Task.Run(() => ((IExternalPrnRecovery)publication!).InspectAsync(row.Item.Job.RequestId, default));
        if (result.IsFailure) Message = Describe(result.Failure);
        else if (SelectedJob == row) Inspection = result.Value;
    });

    [RelayCommand]
    private Task RecoverAsync() => !CanRecover || SelectedJob is not { } row || Inspection is not { } check
        ? Task.CompletedTask : Run(async () =>
    {
        Publishing = true;
        Inspection = null;
        var result = await Task.Run(() => ((IExternalPrnRecovery)publication!).RecoverAsync(row.Item.Job.RequestId, check.AttemptId, default));
        Message = result.IsFailure ? Describe(result.Failure) : Describe(result.Value);
        await LoadHistoryAsync(row.Item.Job.RequestId);
    });
    public IReadOnlyList<PrnHistoryRow> History { get; private set; } = [];
    [ObservableProperty] private bool _publishing;
    [ObservableProperty] private bool _showHistory;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(RecordedTarget), nameof(Attempts), nameof(ResultPage), nameof(ResultInputs), nameof(ResultPreset),
        nameof(CanRetry), nameof(RetryIdentity), nameof(CanOpenFolder), nameof(CanInspect), nameof(CanRecover))]
    private PrnHistoryRow? _selectedJob;

    partial void OnSelectedJobChanged(PrnHistoryRow? value)
    {
        Inspection = null;
        if (Ready) Message = "";
    }
    public string? RecordedTarget => SelectedJob?.Item.Job.External?.TargetPath;
    public string? ResultPreset
    {
        get
        {
            if (SelectedJob?.Item.Job.External is not { } request) return null;
            var preset = request.Confirmed.Preset;
            string method = this[request.Method == PrnGenerationMethod.Maintop ? "PrnExport_Maintop" : "PrnExport_OpenSource"];
            return method + " · " + string.Format(CultureInfo.CurrentCulture, this["Prn_Preset"],
                preset.Name, preset.DriverProfile, preset.WidthMm, preset.GapMm);
        }
    }
    public IEnumerable<string> ResultInputs => SelectedJob?.Item.Job.External?.Confirmed.Inputs.Select(input =>
        string.Format(CultureInfo.CurrentCulture, this["TiffExport_Input"], ExternalTiffDraftLine.Label(input),
            input.Copies, input.WidthMm, input.HeightMm) + $" · {input.Sha256}") ?? [];
    public IEnumerable<string> Attempts => SelectedJob?.Item.Progress.Attempts.Reverse().Select(attempt =>
        $"{attempt.AttemptId.ToString("N")[^8..]} · {Describe(attempt)}") ?? [];
    public string? ResultPage => SelectedJob?.Item.Job.External?.Confirmed.Layout is { } layout
        ? string.Format(CultureInfo.CurrentCulture, this["Prn_Page"], layout.PageWidthMm, layout.HeightMm, layout.Placements.Count)
        : null;
    public bool CanRetry => Ready && publication is not null && SelectedJob is { } row &&
        row.Item.Job.External is not null && row.Item.Progress.Status is not (PrnJobStatus.Exporting or PrnJobStatus.Exported) &&
        row.Last?.Outcome != PrnAttemptOutcome.Exported &&
        (row.Item.Progress.Status != PrnJobStatus.NeedsReview ||
            (Inspection is { CanRegenerate: true } check && check.AttemptId == row.Last?.AttemptId));
    public string? RetryIdentity => CanRetry ? $"{SelectedJob!.Item.Job.RequestId}|{SelectedJob.Last?.AttemptId}" : null;
    public bool CanOpenFolder => Ready && shell is not null && SelectedJob?.Last is { Outcome: PrnAttemptOutcome.Exported, FinalFile: not null };

    [RelayCommand]
    private Task GenerateAsync() => !CanGenerate ? Task.CompletedTask : Run(async () =>
    {
        var confirmed = ConfirmedLayout!;
        var request = _requestId!.Value;
        var options = ExportOptions!;
        if (options.Method != PrnGenerationMethod.Maintop)
        {
            Message = this["TiffExport_MethodUnavailable"];
            return;
        }
        if (options.Folder.Length == 0) await options.BrowseCommand.ExecuteAsync(null);
        if (options.Folder.Length == 0 || !await options.ValidateAsync()) return;

        Publishing = true;
        Message = this["TiffExport_Preparing"];
        var submitted = await jobs!.SubmitNamedAsync(request, confirmed, options.Folder, PrnFileName, default);
        if (submitted.IsFailure)
        {
            Message = Describe(submitted.Failure);
            return;
        }
        _requestId = null;
        SelectedJob = null;
        ShowHistory = true;
        await PublishAsync(request, submitted.Value.External!.TargetPath, null);
    });

    [RelayCommand]
    private Task RetryAsync() => !CanRetry || SelectedJob is not { } row ? Task.CompletedTask : Run(async () =>
    {
        row.SetPublishing(true);
        try { await PublishAsync(row.Item.Job.RequestId, row.Item.Job.External!.TargetPath, row.Last?.AttemptId); }
        finally { row.SetPublishing(false); }
    });

    private async Task PublishAsync(Guid request, string target, Guid? retryAfter)
    {
        Publishing = true;
        Message = $"{this["Prn_Exporting"]} · {target}";
        try
        {
            var result = await publication!.ExportAsync(request, target, default, retryAfter);
            Message = result.IsFailure ? Describe(result.Failure) : Describe(result.Value);
        }
        finally
        {
            await LoadHistoryAsync(request);
        }
    }

    private string Describe(OperationFailure failure)
    {
        var reason = string.Format(CultureInfo.CurrentCulture, this["Prn_Failure"], this[failure.MessageKey]);
        var file = failure.Context.GetValueOrDefault("fileName");
        return string.Join(" · ", new[] { reason, file, failure.TechnicalDetail }.Where(s => !string.IsNullOrWhiteSpace(s)));
    }

    private string Describe(PrnExportAttempt attempt)
    {
        var outcome = this["Prn_" + (attempt.FailureReason?.ToString() ?? attempt.Outcome.ToString())];
        return string.IsNullOrEmpty(attempt.Detail) ? outcome : $"{outcome} · {attempt.Detail}";
    }

    [RelayCommand]
    private Task RefreshHistoryAsync() => Run(() => LoadHistoryAsync(SelectedJob?.Item.Job.RequestId));

    private async Task LoadHistoryAsync(Guid? preferred = null)
    {
        if (jobs is null) return;
        var result = await Task.Run(() => jobs.ListAsync(default));
        if (result.IsFailure)
        {
            Message = this["Prn_LoadFailed"];
            return;
        }
        History = result.Value.Select(item => new PrnHistoryRow(item)).ToArray();
        OnPropertyChanged(nameof(History));
        OnPropertyChanged(nameof(TargetPreview));
        SelectedJob = History.FirstOrDefault(row => row.Item.Job.RequestId == preferred) ?? History.FirstOrDefault();
    }

    [RelayCommand]
    private void OpenFolder()
    {
        if (CanOpenFolder && !PrnDestination.Open(shell!, SelectedJob!.Last!.FinalFile!.Path))
            Message = this["Prn_OpenFailed"];
    }
}
