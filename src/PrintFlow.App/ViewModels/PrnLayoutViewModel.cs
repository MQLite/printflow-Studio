using System.Globalization;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PrintFlow.App.Navigation;
using PrintFlow.App.Resources;
using PrintFlow.Domain.Ids;
using PrintFlow.Domain.Results;
using PrintFlow.Workflow.Delivery;
using PrintFlow.Workflow.Ports;
using PrintFlow.Workflow.Prn;

namespace PrintFlow.App.ViewModels;

public sealed class PrnDraftLine(PrnJobMember member, Action changed) : ObservableObject
{
    public PrnJobMember Member { get; } = member;
    public string Label => $"{Member.Source.FileName} · {Member.WidthMm:0.###} × {Member.HeightMm:0.###} mm · {Member.ReviewId.Value.ToString("N")[^8..]}";
    private string _copies = member.Copies.ToString(CultureInfo.CurrentCulture);
    public string Copies
    {
        get => _copies;
        set { if (SetProperty(ref _copies, value)) changed(); }
    }
    internal bool IsSaved => int.TryParse(Copies, out var count) && count == Member.Copies;
}

public sealed class PrnHistoryRow(PrnJobHistoryItem item) : ObservableObject
{
    public PrnJobHistoryItem Item { get; } = item;
    private bool _publishing;
    internal void SetPublishing(bool active)
    {
        _publishing = active;
        OnPropertyChanged(nameof(Outcome));
        OnPropertyChanged(nameof(Label));
    }
    internal PrnExportAttempt? Last => Item.Progress.Attempts.LastOrDefault();
    public string Label => $"{Strings.Resolve(Item.Job.Mode == PrnJobMode.Sample ? "Prn_Sample" : "Prn_Row")} · " +
        $"{Item.Job.Members[0].Source.FileName} · {Item.Job.JobId.ToString("N")[^8..]} · {Outcome}";
    public string Outcome => _publishing || Item.Progress.Status == PrnJobStatus.Exporting
        ? Strings.Resolve("Prn_Exporting")
        : Strings.Resolve("Prn_" + (Last?.FailureReason?.ToString() ?? Last?.Outcome.ToString() ?? Item.Progress.Status.ToString()));
    public override string ToString() => Label;
}

/// <summary>The sample basket is shared by sessions. A row and its preview belong to one selected approval.</summary>
public sealed partial class PrnLayoutViewModel(PrnJobService jobs, IPrnPublicationService publication,
    IDeliveryFolderPicker? picker, ICorrectionFolderShell? shell) : ObservableObject
{
    private static readonly PrnPreset Preset = new("HS 3200 DTF", DriverProfile: "V720x2400 8 Pass");
    private long _context, _revision;
    private CancellationTokenSource? _planning;
    private SessionId? _session;
    private ApprovedArtifact? _approval;
    private PrnJobMember? _row;
    private Guid? _request;
    private Guid? _submittedRequest;
    private PrnJobMode _mode;
    private bool _busy, _loading, _fillRow = true;
    private string _rowCopies = "1", _target = string.Empty;
    private string? _message;
    private object[] _args = [];
    private PrnHistoryRow? _selectedJob;
    private PrnHistoryRow? _latestExternal;
    public IReadOnlyList<PrnHistoryRow> DisplayedJobs => _latestExternal is null ? History : [_latestExternal, ..History];
    public bool ShowsExternalResult => _latestExternal is not null;
    public string? ConfirmationIdentity => CanConfirm ? $"{_request}|{TargetPath}" : null;
    public string? RetryIdentity => CanRetry ? $"{SelectedJob?.Item.Job.RequestId}|{SelectedJob?.Last?.AttemptId}|{TargetPath}" : null;
    private IReadOnlyList<(string Name, int Count, int Angle, double Width, double Height)> _legend = [];
    public IEnumerable<string> Legend => _legend.Select(g => Format("Legend", g.Name, g.Count, g.Angle, g.Width, g.Height));
    public string this[string key] => Strings.Resolve("Prn_" + key);
    public string PresetLabel => Format("Preset", Preset.Name, Preset.DriverProfile!, Preset.WidthMm, Preset.GapMm);
    public string Message => _message is null ? string.Empty : Format(_message, _args);
    public string SelectedName => _approval?.SuggestedFileName ?? string.Empty;
    public bool IsReady => !_busy && !_loading;
    public bool HasApproval => _approval is not null;
    public bool IsRow => _row is not null;
    public bool HasDraft => DraftMembers.Count != 0;
    public bool HasHistory => History.Count != 0 || _latestExternal is not null;
    public bool HasPreview => Preview is not null;
    public bool CanConfirm => IsReady && HasPreview && _request.HasValue && ValidTarget;
    public bool CanRetry => IsReady && !HasPreview && SelectedJob is { } row && ValidTarget &&
        row.Last?.Outcome != PrnAttemptOutcome.Exported && row.Item.Progress.Status != PrnJobStatus.Exporting;
    public bool CanOpenFolder => IsReady && shell is not null && SelectedJob?.Last is { Outcome: PrnAttemptOutcome.Exported, FinalFile: not null };
    private bool ValidTarget => Path.IsPathFullyQualified(TargetPath) &&
        string.Equals(Path.GetExtension(TargetPath), ".prn", StringComparison.OrdinalIgnoreCase);
    public PrnLayout? Preview { get; private set; }
    public string PreviewSummary => Preview is { } p ? Format("Page", p.PageWidthMm, p.HeightMm, p.Placements.Count) : string.Empty;
    public string? MaxCopies { get; private set; }
    public IReadOnlyList<PrnDraftLine> DraftMembers { get; private set; } = [];
    public IReadOnlyList<PrnHistoryRow> History { get; private set; } = [];
    public PrnHistoryRow? SelectedJob
    {
        get => _selectedJob;
        set
        {
            if (_busy || value is null || !DisplayedJobs.Contains(value) || ReferenceEquals(_selectedJob, value)) return;
            SelectJob(value);
            Changed();
        }
    }
    public string HistoryStatus => SelectedJob?.Outcome ?? string.Empty;
    public string RecordedTarget => SelectedJob?.Item.TargetPath ?? SelectedJob?.Last?.FinalFile?.Path ?? string.Empty;
    public string TargetPath
    {
        get => _target;
        set { if (!_busy && SetProperty(ref _target, value)) Changed(); }
    }
    public bool FillRow
    {
        get => _fillRow;
        set { if (!_busy && SetProperty(ref _fillRow, value)) Invalidate(); }
    }
    public string RowCopies
    {
        get => _rowCopies;
        set { if (!_busy && SetProperty(ref _rowCopies, value)) Invalidate(); }
    }

    public Task ContextLoaded { get; private set; } = Task.CompletedTask;
    public Task SetContextAsync(SessionId? session, ApprovedArtifact? approval)
    {
        if (approval?.Key.Kind != ArtifactKind.ApprovedPrintTiff || approval.Key.SessionId != session) approval = null;
        if (_session == session && _approval?.Key == approval?.Key && _approval?.ReviewId == approval?.ReviewId) return ContextLoaded;
        var generation = ++_context;
        CancelPendingPreview();
        _session = session;
        _approval = approval;
        _row = null;
        _submittedRequest = null;
        _latestExternal = null;
        _selectedJob = null;
        _target = string.Empty;
        _message = null;
        DraftMembers = [];
        History = [];
        _loading = session.HasValue;
        Invalidate();
        return ContextLoaded = LoadAsync(generation);
    }

    private async Task LoadAsync(long generation)
    {
        if (_session is not { } session) return;
        var receiptRequest = _latestExternal?.Item.Job.RequestId;
        var selectedRequest = _selectedJob?.Item.Job.RequestId;
        try
        {
            var draft = await jobs.GetDraftAsync(default);
            var history = await jobs.ListForSessionAsync(session, default);
            if (generation != _context) return;
            bool receiptUnavailable = false;
            if (receiptRequest is { } request)
            {
                var refreshed = await jobs.FindHistoryByRequestAsync(request, default);
                if (generation != _context || _latestExternal?.Item.Job.RequestId != request) return;
                // Another page may have retried to a new destination. Keep this receipt separate
                // from membership and bind only the result for the request that was on screen.
                if (refreshed.IsSuccess && refreshed.Value?.Job.RequestId == request) _latestExternal = new(refreshed.Value);
                else
                {
                    receiptUnavailable = true;
                    if (refreshed.IsSuccess) _latestExternal = null;
                }
            }
            if (draft.IsSuccess) ApplyDraft(draft.Value);
            if (history.IsSuccess) ApplyHistory(history.Value, selectedRequest);
            if (draft.IsFailure || history.IsFailure || receiptUnavailable) SetMessage("LoadFailed");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { if (generation == _context) SetMessage("LoadFailed"); }
        finally { if (generation == _context) { _loading = false; Changed(); } }
    }

    [RelayCommand]
    private Task RefreshAsync() => Run(async generation =>
    {
        _row = null;
        Invalidate();
        await LoadAsync(generation);
    });

    [RelayCommand]
    private Task AddSampleAsync() => Run(async generation =>
    {
        if (_approval is not { } a) return;
        var result = await jobs.AddAsync(a.Key, a.ReviewId, 1, default);
        if (generation != _context) return;
        if (result.IsFailure) { Fail(result.Failure); return; }
        BeginSample();
        ApplyDraft(result.Value);
        SetMessage("Added");
    });

    [RelayCommand]
    private Task SetCopiesAsync(PrnDraftLine? line) => ChangeLine(line, false);
    [RelayCommand]
    private Task RemoveAsync(PrnDraftLine? line) => ChangeLine(line, true);
    private Task ChangeLine(PrnDraftLine? line, bool remove) => Run(async generation =>
    {
        if (line is null || !DraftMembers.Contains(line)) return;
        int copies = 0;
        if (!remove && (!int.TryParse(line.Copies, out copies) || copies <= 0)) { SetMessage("InvalidCopies"); return; }
        var member = line.Member;
        var result = remove ? await jobs.RemoveAsync(member.Key, member.ReviewId, _revision, default)
            : await jobs.SetCopiesAsync(member.Key, member.ReviewId, copies, _revision, default);
        if (generation != _context) return;
        if (result.IsFailure) { Fail(result.Failure); return; }
        BeginSample();
        ApplyDraft(result.Value);
    });

    private void ApplyDraft(PrnDraft draft)
    {
        _revision = draft.Revision;
        DraftMembers = draft.Members.Select(m => new PrnDraftLine(m, Invalidate)).ToArray();
    }

    private void BeginSample()
    {
        _row = null;
        LeaveHistory();
        Invalidate();
    }

    private void LeaveHistory()
    {
        if (_selectedJob is not null) _target = string.Empty;
        _selectedJob = null;
    }

    [RelayCommand]
    private Task PreviewSampleAsync() => Run(async generation =>
    {
        BeginSample();
        if (!HasDraft) return;
        if (DraftMembers.Any(line => !line.IsSaved)) { SetMessage("ApplyCopies"); return; }
        var members = DraftMembers.Select(line => line.Member).ToArray();
        var snapshot = new PrnJobSnapshot(Guid.Empty, Guid.Empty, PrnJobMode.Sample, Preset, members, _revision);
        using var planning = new CancellationTokenSource();
        _planning = planning;
        try
        {
            var result = await PrnLayoutPlanner.PlanForWorkstationAsync(snapshot, planning.Token);
            if (!planning.IsCancellationRequested && generation == _context) ShowPlan(PrnJobMode.Sample, members, result);
        }
        catch (OperationCanceledException) when (planning.IsCancellationRequested) { }
        finally { if (ReferenceEquals(_planning, planning)) _planning = null; }
    });

    [RelayCommand]
    private Task StartRowAsync() => Run(async generation =>
    {
        if (_approval is not { } a) return;
        LeaveHistory();
        _row = null;
        Invalidate();
        var result = await jobs.ResolveRowMemberAsync(a.Key, a.ReviewId, default);
        if (generation != _context) return;
        if (result.IsFailure) { Fail(result.Failure); return; }
        _row = result.Value;
        _fillRow = true;
        _rowCopies = "1";
        BuildRowPreview();
    });

    [RelayCommand]
    private void PreviewRow() { if (IsReady) BuildRowPreview(); }
    private void BuildRowPreview()
    {
        if (_row is not { } member) return;
        _selectedJob = null;
        Invalidate();
        int? count = null;
        if (!FillRow)
        {
            if (!int.TryParse(RowCopies, out var n) || n < 1) { SetMessage("InvalidCopies"); return; }
            count = n;
        }
        ShowPlan(PrnJobMode.ProductionRow, [member], PrnLayoutPlanner.PlanWorkstationRow(member, Preset, count));
        Changed();
    }

    private void ShowPlan(PrnJobMode mode, IReadOnlyList<PrnJobMember> members, OperationResult<PrnLayout> result)
    {
        if (result.IsFailure) { Fail(result.Failure); return; }
        _mode = mode;
        Preview = result.Value;
        var names = members.ToDictionary(m => m.ReviewId, m => m.Source.FileName + " · " + m.ReviewId.Value.ToString("N")[^8..]);
        _legend = Preview.Placements.GroupBy(p => (p.ReviewId, p.RotationDegrees, p.WidthMm, p.HeightMm))
            .Select(g => (names[g.Key.ReviewId], g.Count(), g.Key.RotationDegrees, g.Key.WidthMm, g.Key.HeightMm)).ToArray();
        _request = Guid.NewGuid();
        SetMessage("Ready");
    }

    [RelayCommand]
    private Task ConfirmAsync() => !CanConfirm ? Task.CompletedTask : Run(async generation =>
    {
        var request = _request!.Value;
        var target = TargetPath;
        var result = _mode == PrnJobMode.Sample
            ? await jobs.SubmitAsync(request, PrnJobMode.Sample, Preset, _revision, default)
            : await jobs.SubmitRowAsync(request, _row! with { Copies = Preview!.Placements.Count }, Preset, default);
        if (result.IsFailure) { if (generation == _context) Fail(result.Failure); return; }
        // Confirmation owns the captured job and path even if the operator navigates away.
        if (generation == _context) { _submittedRequest = request; Invalidate(); SetMessage("Exporting"); }
        await PublishAsync(generation, request, target, null);
    });

    [RelayCommand]
    private Task RetryAsync() => !CanRetry || SelectedJob is not { } row ? Task.CompletedTask :
        Run(async generation =>
        {
            row.SetPublishing(true);
            SetMessage("Exporting");
            try { await PublishAsync(generation, row.Item.Job.RequestId, TargetPath, row.Last?.AttemptId); }
            finally { row.SetPublishing(false); }
        });

    private async Task PublishAsync(long generation, Guid request, string target, Guid? retry)
    {
        var result = await publication.ExportAsync(request, target, default, retry);
        if (generation != _context || _session is not { } session) return;
        var history = await jobs.ListForSessionAsync(session, default);
        var draft = await jobs.GetDraftAsync(default);
        if (generation != _context) return;
        if (draft.IsSuccess) ApplyDraft(draft.Value);
        if (history.IsSuccess)
        {
            // A shared sample may be confirmed from a session that supplied none of its members.
            // Keep the receipt available here without attributing it to the current session.
            if (history.Value.All(item => item.Job.RequestId != request))
            {
                var submitted = await jobs.FindHistoryByRequestAsync(request, default);
                if (generation != _context) return;
                if (submitted.IsFailure || submitted.Value is null) { SetMessage("LoadFailed"); return; }
                _latestExternal = new(submitted.Value);
            }
            ApplyHistory(history.Value, request);
        }
        if (result.IsFailure) Fail(result.Failure);
        else SetMessage(result.Value.FailureReason?.ToString() ?? result.Value.Outcome.ToString());
        if (history.IsFailure || draft.IsFailure) SetMessage("LoadFailed");
    }

    private void ApplyHistory(IReadOnlyList<PrnJobHistoryItem> records, Guid? preferred)
    {
        History = records.Select(x => new PrnHistoryRow(x)).ToArray();
        var row = preferred is { } selected ? DisplayedJobs.FirstOrDefault(r => r.Item.Job.RequestId == selected)
            : DisplayedJobs.FirstOrDefault(r => r.Item.Job.RequestId == _submittedRequest) ?? History.FirstOrDefault();
        if (row is not null) SelectJob(row);
        else LeaveHistory();
    }
    private void SelectJob(PrnHistoryRow row)
    {
        Invalidate();
        _row = null;
        _selectedJob = row;
        _target = row.Item.TargetPath ?? row.Last?.FinalFile?.Path ?? string.Empty;
    }

    [RelayCommand]
    private void PickFolder()
    {
        if (!IsReady || picker is null) return;
        var folder = picker.PickFolder(this["ChooseFolder"], ValidTarget ? Path.GetDirectoryName(TargetPath) : null);
        if (folder is not null) TargetPath = Path.Combine(folder, ValidTarget ? Path.GetFileName(TargetPath) :
            $"PRN-{(_request ?? SelectedJob?.Item.Job.RequestId ?? Guid.NewGuid()):N}.prn");
    }
    [RelayCommand]
    private void OpenFolder()
    {
        if (!CanOpenFolder || SelectedJob?.Last?.FinalFile?.Path is not { } file || Path.GetDirectoryName(file) is not { } folder) return;
        if (!shell!.Open(folder, Path.GetFileName(file), null).Dispatched) SetMessage("OpenFailed");
    }
    private async Task Run(Func<long, Task> action)
    {
        if (!IsReady) return;
        long generation = _context;
        _busy = true;
        Changed();
        try { await action(generation); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { if (generation == _context) SetMessage("OperationFailed"); }
        finally
        {
            _busy = false;
            if (generation != _context && _session.HasValue)
            {
                _loading = true;
                await (ContextLoaded = LoadAsync(_context));
            }
            Changed();
        }
    }
    private void Invalidate()
    {
        _request = null;
        Preview = null;
        MaxCopies = null;
        _legend = [];
        _message = null;
        Changed();
    }
    private void Fail(OperationFailure failure)
    {
        if (failure.Context.TryGetValue("maxCopies", out var max) && max != "0") { MaxCopies = max; SetMessage("Capacity", max); }
        else if (failure.Context.TryGetValue("fileName", out var file) && failure.Context.TryGetValue("widthMm", out var w) &&
                 failure.Context.TryGetValue("heightMm", out var h)) SetMessage("TooWide", file, w, h);
        else if (failure.Context.TryGetValue("reviewId", out var id) && Guid.TryParse(id, out var review))
        {
            var name = failure.Context.GetValueOrDefault("fileName") ??
                DraftMembers.FirstOrDefault(line => line.Member.ReviewId.Value == review)?.Member.Source.FileName ??
                (_approval?.ReviewId.Value == review ? _approval.SuggestedFileName : string.Empty);
            SetMessage("InputFailure", name, review.ToString("N")[^8..], Strings.Resolve(failure.MessageKey));
        }
        else SetMessage("Failure", Strings.Resolve(failure.MessageKey));
    }
    private void SetMessage(string key, params object[] args) { _message = key; _args = args; Changed(); }
    private static string Format(string key, params object[] args) => string.Format(CultureInfo.CurrentCulture, Strings.Resolve("Prn_" + key), args);
    private void Changed() => OnPropertyChanged(string.Empty);
    internal void CancelPendingPreview() => _planning?.Cancel();
    internal void RefreshLanguage() => Changed();
}
