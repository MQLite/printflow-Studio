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
    public string? GenerationIdentity => _requestId?.ToString("N");
    public IReadOnlyList<PrnHistoryRow> History { get; private set; } = [];
    [ObservableProperty] private bool _publishing;
    [ObservableProperty] private bool _showHistory;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(RecordedTarget), nameof(Attempts), nameof(ResultPage), nameof(ResultInputs), nameof(ResultPreset),
        nameof(CanRetry), nameof(RetryIdentity), nameof(CanOpenFolder))]
    private PrnHistoryRow? _selectedJob;

    partial void OnSelectedJobChanged(PrnHistoryRow? value)
    {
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
            input.Copies, input.WidthMm, input.HeightMm)) ?? [];
    public IEnumerable<string> Attempts => SelectedJob?.Item.Progress.Attempts.Reverse().Select(attempt =>
        $"{attempt.AttemptId.ToString("N")[^8..]} · {Describe(attempt)}") ?? [];
    public string? ResultPage => SelectedJob?.Item.Job.External?.Confirmed.Layout is { } layout
        ? string.Format(CultureInfo.CurrentCulture, this["Prn_Page"], layout.PageWidthMm, layout.HeightMm, layout.Placements.Count)
        : null;
    public bool CanRetry => Ready && publication is not null && SelectedJob is { } row &&
        row.Item.Job.External is not null && row.Item.Progress.Status is not (PrnJobStatus.Exporting or PrnJobStatus.Exported) &&
        row.Last?.Outcome != PrnAttemptOutcome.Exported;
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
        var target = Path.Combine(options.Folder, PrnDestination.DefaultFileName(request));
        Publishing = true;
        Message = this["TiffExport_Preparing"];
        var submitted = await jobs!.SubmitAsync(request, confirmed, target, default);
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
        SelectedJob = History.FirstOrDefault(row => row.Item.Job.RequestId == preferred) ?? History.FirstOrDefault();
    }

    [RelayCommand]
    private void OpenFolder()
    {
        if (CanOpenFolder && !PrnDestination.Open(shell!, SelectedJob!.Last!.FinalFile!.Path))
            Message = this["Prn_OpenFailed"];
    }
}
