using System.ComponentModel;
using PrintFlow.Domain.Results;
using PrintFlow.Infrastructure.Sqlite;
using PrintFlow.Workflow.Prn;

namespace PrintFlow.Infrastructure.Prn;

public sealed partial class PrnPublicationService
{
    private async Task<OperationResult<PrnExportAttempt>> ReconcileAsync(PrnPublication p,
        CancellationToken token, bool preserveForReview = false)
    {
        if (p.Expected is null || p.Identity is null)
            return await ReviewAsync(p, p.ReviewDetail ?? "Interrupted before a verified RIP identity was committed.");
        bool moved = false;
        try
        {
            using var files = new PrnPublishFiles(p, protectedRoots);
            bool direct = SamePath(p.StagingPath, p.TargetPath);
            if (!direct && !IsLegacyStage(p.JobId, p.AttemptId, p.StagingPath, p.TargetPath))
                return await ReviewAsync(p, "Unexpected PRN output path.");
            if (direct || !PrnPublishFiles.Present(p.StagingPath))
            {
                if (!PrnPublishFiles.Present(p.TargetPath) ||
                    files.Open(p.TargetPath, stage: false) != p.Identity)
                    return await ReviewAsync(p, "The target PRN is missing or its identity changed.");
                files.VerifyFinalName();
                await files.VerifyAsync(p.Expected, token);
                return await FinishAsync(p, PrnAttemptOutcome.Exported);
            }

            // Only older versions wrote a separate file that may still need publishing.
            var id = files.Open(p.StagingPath, stage: true);
            if (id != p.Identity)
                return await ReviewAsync(p, "The staged file has been replaced.");
            var expected = p.Expected;
            await files.VerifyAsync(expected, token);
            if (PrnPublishFiles.Present(p.TargetPath))
                return preserveForReview ? await ReviewAsync(p, "目标同名冲突，请核对两个文件。") :
                    await FinishAsync(p, PrnAttemptOutcome.Failed, "Destination already exists. The destination was preserved.");

            // Revalidate the approvals and hold their sources and private copies through rename
            // and final database commit. The PRN handle also remains exclusive throughout.
            var guarded = await jobs.WithVerifiedInputsForPublishAsync(p.JobId, async (_, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                try { files.Move(p.StagingPath, id); }
                catch (Win32Exception ex) when (ex.NativeErrorCode is 80 or 183 or 39 or 112)
                { return OperationResult.Fail<Unit>(FailureCode.WorkspaceError, ex.Message); }
                moved = true;
                files.VerifyFinalName();
                await files.VerifyAsync(expected, CancellationToken.None);
                return await repository.RecordAttemptAsync(p.JobId, Result(p, PrnAttemptOutcome.Exported), CancellationToken.None);
            }, token);
            if (guarded.IsSuccess) return Result(p, PrnAttemptOutcome.Exported);
            if (guarded.Failure.Code == FailureCode.PersistenceError) return guarded.Failure;
            if (moved || preserveForReview) return await ReviewAsync(p, guarded.Failure.TechnicalDetail);
            return await FinishAsync(p, guarded.Failure.Code == FailureCode.Cancelled
                ? PrnAttemptOutcome.Cancelled : PrnAttemptOutcome.Failed, guarded.Failure.TechnicalDetail);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return await ReviewAsync(p, "Reconciliation cancelled. Recheck the PRN.");
        }
        catch (Exception ex) when (FileError(ex))
        { return await ReviewAsync(p, ex.Message); }
    }

    private async Task<OperationResult<PrnExportAttempt>> ReviewAsync(PrnPublication p, string detail)
    {
        var saved = await repository.FlagPublicationAsync(p, detail);
        return saved.IsFailure ? saved.Failure : Result(p, PrnAttemptOutcome.NeedsReview, detail);
    }

    private async Task<OperationResult<PrnExportAttempt>> FinishAsync(PrnPublication p, PrnAttemptOutcome outcome,
        string? detail = null, PrnAttemptFailure? reason = null)
    {
        var result = Result(p, outcome, detail) with { FailureReason = reason };
        var saved = await repository.RecordAttemptAsync(p.JobId, result, p, CancellationToken.None);
        return saved.IsFailure ? saved.Failure : result;
    }

    private static PrnExportAttempt Result(PrnPublication p, PrnAttemptOutcome outcome, string? detail = null) =>
        new(p.AttemptId, outcome, p.StagingPath, outcome == PrnAttemptOutcome.Exported ? p.Expected : null, detail);
}
