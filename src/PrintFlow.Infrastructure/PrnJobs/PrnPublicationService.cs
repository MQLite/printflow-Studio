using System.ComponentModel;
using System.IO;
using PrintFlow.Domain.Results;
using PrintFlow.Infrastructure.Sqlite;
using PrintFlow.Infrastructure.Workspace;
using PrintFlow.Workflow.Ports;
using PrintFlow.Workflow.Prn;

namespace PrintFlow.Infrastructure.Prn;

public sealed partial class PrnPublicationService(SqlitePrnJobRepository repository, PrnJobService jobs,
    IMaintopPrnExporter exporter, IWorkstationAutomationLeaseManager leases, string jobRoot,
    IReadOnlyList<string> protectedRoots) : IPrnPublicationService, IExternalPrnRecovery
{
    private readonly string _jobRoot = Path.GetFullPath(jobRoot);

    public Task<OperationResult<PrnExportAttempt>> ExportAsync(Guid requestId, string finalPath,
        CancellationToken cancellationToken, Guid? retryAfter = null) =>
        RunAsync(requestId, finalPath, retryAfter, cancellationToken);

    public async Task<OperationResult<Unit>> RecoverPendingAsync(CancellationToken cancellationToken)
    {
        var requests = await repository.OpenRequestsAsync(cancellationToken);
        if (requests.IsFailure) return requests.Failure;
        foreach (var request in requests.Value)
        {
            var recovered = await RunAsync(request, null, null, cancellationToken);
            if (recovered.IsFailure) return recovered.Failure;
        }
        await RecoverCleanupAsync(cancellationToken);
        return OperationResult.Ok();
    }

    private async Task<OperationResult<PrnExportAttempt>> RunAsync(Guid requestId, string? finalPath,
        Guid? retryAfter, CancellationToken token)
    {
        try
        {
            var found = await repository.FindByRequestAsync(requestId, token);
            if (found.IsFailure) return found.Failure;
            if (found.Value is not { } job) return Refuse("Unknown PRN request.");
            if (job.External is { } request && finalPath is not null && !SamePath(request.TargetPath, finalPath))
                return Refuse("Use the destination recorded with this external TIFF job.");
            using var owner = await LockJobAsync(job.JobId, token);
            var result = await RunLockedAsync(job, finalPath, retryAfter, token);
            if (result.IsSuccess && result.Value.Outcome != PrnAttemptOutcome.NeedsReview)
                await CleanupClosedAsync(job, CancellationToken.None);
            return result;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        { return OperationResult.Fail<PrnExportAttempt>(FailureCode.Cancelled, "PRN request cancelled."); }
        catch (Exception ex) when (FileError(ex))
        { return OperationResult.Fail<PrnExportAttempt>(FailureCode.WorkspaceError, ex.Message); }
    }

    private async Task<OperationResult<PrnExportAttempt>> RunLockedAsync(PrnJobSnapshot job,
        string? finalPath, Guid? retryAfter, CancellationToken token)
    {
        var progress = await repository.GetProgressAsync(job.JobId, token);
        if (progress.IsFailure) return progress.Failure;
        var state = progress.Value!;
        var current = await repository.OpenPublicationAsync(job.JobId, token);
        if (current.IsFailure) return current.Failure;
        if (current.Value is { } pending)
        {
            if (job.External is not null)
            {
                if (pending.Expected is not null)
                {
                    if (retryAfter.HasValue) return Refuse("请核验已有发布意图，不能重新生成。");
                    return await RecoverExternalAsync(job, pending, token);
                }
                if (retryAfter == pending.AttemptId && pending.ReviewDetail is not null &&
                    !(await InspectLockedAsync(job, pending, token)).CanRegenerate)
                    return Refuse("请核对输入、文件占用及目标路径，未重新生成。");
            }
            if (pending.Expected is not null || pending.ReviewDetail is null || retryAfter != pending.AttemptId)
                return await ReconcileAsync(pending, token);
            // An interrupted driver may still create the final file after the retry starts.
            if (job.External is null && finalPath is not null && SamePath(pending.StagingPath, pending.TargetPath) &&
                SamePath(PrnPublishFiles.CheckTarget(finalPath, protectedRoots), pending.TargetPath) &&
                (MayHaveDispatched(pending) || PrnPublishFiles.Present(pending.TargetPath)))
                return Refuse("上次输出尚未核实，请核对蒙泰状态并选择其他 PRN 文件名。");
            // Close only the explicitly selected attempt. Preserve its unverified output for review.
            var retired = await FinishAsync(pending, PrnAttemptOutcome.NeedsReview, pending.ReviewDetail);
            if (retired.IsFailure) return retired.Failure;
        }

        var last = state.Attempts.LastOrDefault();
        if (last is not null && (last.Outcome == PrnAttemptOutcome.Exported || retryAfter != last.AttemptId || finalPath is null))
            return last;
        if (finalPath is null || (retryAfter.HasValue && last is null))
            return Refuse("No matching PRN attempt to recover or retry.");

        string target = job.External?.TargetPath ?? PrnPublishFiles.CheckTarget(finalPath, protectedRoots);
        var plan = await PrnLayoutPlanner.PlanForWorkstationAsync(job, token);
        if (plan.IsFailure) return plan.Failure;
        if (state.Status == PrnJobStatus.LayoutPending)
        {
            var saved = await repository.RecordPlacementsAsync(job.JobId, plan.Value.Placements, token);
            if (saved.IsFailure) return saved.Failure;
        }
        else if (!plan.Value.Placements.SequenceEqual(state.Placements))
            return Refuse("The recorded placement list differs from this workstation layout.");

        Guid attemptId = Guid.NewGuid();
        var attempt = new PrnPublication(attemptId, job.JobId, target, target);
        var started = await repository.BeginPublicationAsync(attempt, token);
        if (started.IsFailure) return started.Failure;
        // Recheck the recorded destination and keep its directory chain fixed while MainTop writes.
        PrnPublishFiles destination;
        try { destination = new PrnPublishFiles(attempt, protectedRoots); }
        catch (Exception ex) when (FileError(ex))
        { return await FinishAsync(attempt, PrnAttemptOutcome.Failed, ex.Message); }
        using (destination)
        {
            return await RipAsync(job, attempt, destination, token);
        }
    }

    private async Task<OperationResult<PrnExportAttempt>> RipAsync(PrnJobSnapshot job, PrnPublication attempt,
        PrnPublishFiles destination, CancellationToken token)
    {
        try
        {
            if (PrnPublishFiles.Present(attempt.TargetPath))
                return await FinishAsync(attempt, PrnAttemptOutcome.Failed, "The selected PRN name already exists.");
            var lease = await leases.TryAcquireAsync(null, token);
            if (lease.IsFailure)
                return await FinishAsync(attempt, PrnAttemptOutcome.Failed, lease.Failure.TechnicalDetail,
                    PrnAttemptFailure.WorkstationUnavailable);
            OperationResult<PrnExportEvidence> rip;
            OperationResult<Unit> released;
            try { rip = await exporter.ExportAsync(job.JobId, attempt.AttemptId, attempt.TargetPath, lease.Value, token); }
            finally { released = await lease.Value.ReleaseAsync(CancellationToken.None); }
            if (released.IsFailure) return await RipFailureAsync(attempt, released.Failure);
            if (rip.IsFailure) return await RipFailureAsync(attempt, rip.Failure);
            var evidence = rip.Value;
            var doc = Path.Combine(PrnAttemptPaths.Folder(_jobRoot, job.JobId, attempt.AttemptId), $"PF-{attempt.AttemptId:N}.tpf");
            if (evidence.Layout.JobId != job.JobId || evidence.RequestedPreset != job.Preset ||
                evidence.OutputRoute != "FILE" || evidence.Settings != MaintopFileRip.Reference ||
                !SamePath(doc, evidence.Layout.DocumentPath) || evidence.CompletedRip.Page != 1 ||
                evidence.CompletedRip.DocumentName != Path.GetFileName(doc) ||
                !SamePath(attempt.TargetPath, evidence.StagedFile.Path))
                return await ReviewAsync(attempt, "Completed RIP does not match this file-only export attempt.");
            return await RecordDirectOutputAsync(attempt, destination, evidence, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        { return await RipFailureAsync(attempt, OperationFailure.Create(FailureCode.Cancelled, "RIP cancelled.")); }
        catch (Exception ex) when (FileError(ex))
        { return await ReviewAsync(attempt, ex.Message); }
    }

    private async Task<OperationResult<PrnExportAttempt>> RecordDirectOutputAsync(PrnPublication attempt,
        PrnPublishFiles destination, PrnExportEvidence evidence, CancellationToken token)
    {
        // Hold the exact MainTop output read-only through verification and both database writes.
        var id = destination.Open(attempt.TargetPath, stage: false);
        if (id != evidence.StagedIdentity)
            return await ReviewAsync(attempt, "The PRN was replaced after RIP.");
        destination.VerifyFinalName();
        var output = evidence.StagedFile with { Path = attempt.TargetPath };
        await destination.VerifyAsync(output, token);
        var verified = attempt with { Identity = id, Expected = output };
        var result = Result(verified, PrnAttemptOutcome.Exported);
        var saved = await jobs.WithVerifiedInputsForPublishAsync(attempt.JobId, async (_, ct) =>
        {
            var intent = await repository.SavePublishIntentAsync(verified, ct);
            if (intent.IsFailure) return intent;
            return await repository.RecordAttemptAsync(attempt.JobId, result, CancellationToken.None);
        }, token);
        if (saved.IsSuccess) return result;
        if (saved.Failure.Code == FailureCode.PersistenceError) return saved.Failure;
        return await ReviewAsync(attempt, saved.Failure.TechnicalDetail);
    }

    private Task<OperationResult<PrnExportAttempt>> RipFailureAsync(PrnPublication p, OperationFailure failure)
    {
        return PrnPublishFiles.Present(p.StagingPath) || MayHaveDispatched(p)
            ? ReviewAsync(p, failure.TechnicalDetail)
            : FinishAsync(p, failure.Code == FailureCode.Cancelled ? PrnAttemptOutcome.Cancelled : PrnAttemptOutcome.Failed,
                failure.TechnicalDetail);
    }

    private bool MayHaveDispatched(PrnPublication p)
    {
        string folder = PrnAttemptPaths.Folder(_jobRoot, p.JobId, p.AttemptId);
        return SamePath(p.StagingPath, PrnAttemptPaths.LegacyStaging(folder, p.JobId))
            ? Directory.Exists(Path.GetDirectoryName(p.StagingPath))
            : PrnPublishFiles.Present(PrnAttemptPaths.RipMarker(folder));
    }

    private bool IsLegacyStage(Guid jobId, Guid attemptId, string stage, string target) =>
        !SamePath(stage, target) && (SamePath(stage, PrnAttemptPaths.LegacyPartial(target, attemptId)) ||
            SamePath(stage, PrnAttemptPaths.LegacyStaging(PrnAttemptPaths.Folder(_jobRoot, jobId, attemptId), jobId)));

    private string JobLockPath(Guid jobId)
    {
        string folder = Path.Combine(_jobRoot, jobId.ToString("N"));
        string path = Path.Combine(folder, "publish.lock");
        ReparsePointGuard.RefuseAncestry(path);
        Directory.CreateDirectory(folder);
        return path;
    }

    private static FileStream? TryLockJob(string path)
    {
        try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException ex) when ((ex.HResult & 0xffff) == 32) { return null; }
    }

    private async Task<FileStream> LockJobAsync(Guid jobId, CancellationToken token)
    {
        string path = JobLockPath(jobId);
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (TryLockJob(path) is { } owner) return owner;
            await Task.Delay(80, token);
        }
    }

    private static bool SamePath(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    private static bool FileError(Exception ex) => ex is IOException or InvalidDataException or UnauthorizedAccessException or
        Win32Exception or ArgumentException or NotSupportedException;
    private static OperationResult<PrnExportAttempt> Refuse(string detail) =>
        OperationResult.Fail<PrnExportAttempt>(FailureCode.PreconditionNotMet, detail);
}
