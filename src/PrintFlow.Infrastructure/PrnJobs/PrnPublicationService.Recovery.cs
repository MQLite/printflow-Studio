using System.ComponentModel;
using PrintFlow.Domain.Results;
using PrintFlow.Infrastructure.Sqlite;
using PrintFlow.Workflow.Prn;

namespace PrintFlow.Infrastructure.Prn;

public sealed partial class PrnPublicationService
{
    private async Task<OperationResult<PrnExportAttempt>> ReconcileAsync(PrnPublication p, PrnExportEvidence? rip,
        CancellationToken token, bool preserveForReview = false)
    {
        if (rip is null && p.Expected is null)
            return await ReviewAsync(p, p.ReviewDetail ?? "Interrupted before a verified RIP identity was committed.");
        var completedRip = rip is null ? p : p with { Expected = rip.StagedFile, Identity = rip.StagedIdentity };
        bool moved = false;
        try
        {
            using var files = new PrnPublishFiles(p, protectedRoots);
            bool staged = PrnPublishFiles.Present(p.StagingPath);
            if (!staged)
            {
                if (p.Expected is null || !PrnPublishFiles.Present(p.TargetPath) ||
                    files.Open(p.TargetPath, stage: false) != p.Identity)
                    return await ReviewAsync(p, "Neither path proves that this attempt published its PRN.");
                await files.VerifyAsync(p.Expected, token);
                // The move already happened. A subsequent TIFF edit cannot undo that fact.
                return await FinishAsync(p, PrnAttemptOutcome.Exported);
            }

            var id = files.Open(p.StagingPath, stage: true);
            if (id != (p.Identity ?? rip!.StagedIdentity))
                return await ReviewAsync(p, "The staged file has been replaced.");
            var expected = p.Expected ?? (rip!.StagedFile with { Path = p.TargetPath });
            await files.VerifyAsync(expected, token);
            if (PrnPublishFiles.Present(p.TargetPath))
                return preserveForReview ? await ReviewAsync(p, "目标同名冲突，请核对两个文件。") :
                    await FinishAsync(completedRip, PrnAttemptOutcome.Failed, "Destination already exists. The destination was preserved.");

            // Revalidate the approvals and hold their sources and private copies through rename
            // and final database commit. The PRN handle also remains exclusive throughout.
            var guarded = await jobs.WithVerifiedInputsForPublishAsync(p.JobId, async (_, ct) =>
            {
                if (p.Expected is null)
                {
                    p = p with { Identity = id, Expected = expected };
                    var intent = await repository.SavePublishIntentAsync(p, ct);
                    if (intent.IsFailure) return intent;
                }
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
            return await FinishAsync(completedRip, guarded.Failure.Code == FailureCode.Cancelled
                ? PrnAttemptOutcome.Cancelled : PrnAttemptOutcome.Failed, guarded.Failure.TechnicalDetail);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // During recovery an absent stage can mean the previous process already moved it.
            if (rip is null || moved || preserveForReview) return await ReviewAsync(p, "Reconciliation cancelled. Recheck both paths.");
            return await FinishAsync(completedRip, PrnAttemptOutcome.Cancelled, "Cancelled before publication.");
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
