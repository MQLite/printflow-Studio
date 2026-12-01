using System.IO;
using System.Security.Cryptography;
using PrintFlow.Domain.Files;
using PrintFlow.Domain.Results;
using PrintFlow.Infrastructure.Workspace;
using PrintFlow.Workflow.Delivery;
using PrintFlow.Workflow.Ports;
using PrintFlow.Workflow.Prn;

namespace PrintFlow.Infrastructure.Prn;

public sealed class FilePrnJobInputs(IWorkspace workspace, IDeliveryFileSystem deliveryFiles, string jobRoot) : IPrnJobInputFiles
{
    private readonly string _root = Path.GetFullPath(jobRoot);

    public async Task<OperationResult<Unit>> VerifySourceAsync(ApprovedArtifact artifact, CancellationToken cancellationToken)
    {
        try
        {
            return await VerifyBytesAsync(workspace.ResolveAbsolute(artifact.File), artifact.ApprovedSha256,
                artifact.ApprovedLength, cancellationToken);
        }
        catch (Exception ex) when (IsFileError(ex))
        {
            return OperationResult.Fail<Unit>(FailureCode.OutputUnreadable, ex.Message);
        }
    }

    public OperationResult<IPrnJobInputLease> HoldVerified(
        PrnJobMember member, Guid jobId, CancellationToken cancellationToken)
    {
        IDeliveryFileGuard? guard = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            string path = InputPath(member, jobId);
            var opened = OpenInput(member, path);
            if (!opened.IsSuccess) return FileFailure(opened.Code, opened.Detail);
            guard = opened.Value!;
            var checkedCopy = CheckCopy(guard, member, guard.CheckFinal());
            if (checkedCopy.IsFailure) return checkedCopy.Failure;
            cancellationToken.ThrowIfCancellationRequested();
            var lease = new InputLease(guard);
            guard = null;
            return OperationResult.Ok<IPrnJobInputLease>(lease);
        }
        catch (Exception ex) when (IsFileError(ex))
        {
            return OperationResult.Fail<IPrnJobInputLease>(FailureCode.OutputUnreadable, ex.Message);
        }
        finally { guard?.Dispose(); }
    }

    private sealed class InputLease(IDeliveryFileGuard guard) : IPrnJobInputLease
    {
        public string Path => guard.FinalPath;
        public void Dispose() => guard.Dispose();
    }

    public async Task<OperationResult<string>> CopyVerifiedAsync(
        PrnJobMember member, Guid jobId, CancellationToken cancellationToken)
    {
        try
        {
            string path = InputPath(member, jobId);
            string folder = Path.GetDirectoryName(path)!;
            ReparsePointGuard.RefuseAncestry(folder);
            Directory.CreateDirectory(folder);
            var opened = OpenInput(member, path);
            if (!opened.IsSuccess) return FileFailure(opened.Code, opened.Detail);
            using IDeliveryFileGuard guard = opened.Value!;
            DeliveryFinalCheck existing = guard.CheckFinal();
            if (existing.Presence != DeliveryFilePresence.Absent) return CheckCopy(guard, member, existing);

            string stage = $".printflow-{Guid.NewGuid():N}.partial";
            var created = guard.CreateStaging(stage);
            if (!created.IsSuccess) return FileFailure(created.Code, created.Detail);
            var copied = await guard.CopyAndVerifyStageAsync(member.Sha256, member.ByteLength, null, cancellationToken);
            if (copied.IsSuccess)
                copied = cancellationToken.IsCancellationRequested
                    ? DeliveryFileResult<bool>.Fail(DeliveryCode.Cancelled, "Job input copy cancelled.")
                    : guard.PublishNoReplace(stage, created.Value!);
            if (copied.IsSuccess) return CheckCopy(guard, member, guard.CheckFinal(created.Value));
            if (copied.Code != DeliveryCode.NeedsReconciliation) guard.DeleteHeldStaging(created.Value!);
            if (copied.Code == DeliveryCode.Collision) return CheckCopy(guard, member, guard.CheckFinal());
            return FileFailure(copied.Code, copied.Detail);
        }
        catch (Exception ex) when (IsFileError(ex))
        {
            return OperationResult.Fail<string>(FailureCode.WorkspaceError, ex.Message);
        }
    }

    private string InputPath(PrnJobMember member, Guid jobId)
    {
        if (jobId == Guid.Empty) throw new ArgumentException("A job ID is required.", nameof(jobId));
        return Path.Combine(_root, jobId.ToString("N"), "inputs",
            $"{member.Key.SessionId.Value:N}-{member.Key.ArtifactId:N}-{member.ReviewId.Value:N}.tif");
    }

    private DeliveryFileResult<IDeliveryFileGuard> OpenInput(PrnJobMember member, string path) =>
        deliveryFiles.Open(workspace.ResolveAbsolute(member.Source), member.Sha256, member.ByteLength,
            Path.GetDirectoryName(path)!, Path.GetFileName(path), ArtifactKind.ApprovedPrintTiff, [], null);

    private static async Task<OperationResult<Unit>> VerifyBytesAsync(
        string path, Sha256 expectedHash, long expectedLength, CancellationToken cancellationToken)
    {
        ReparsePointGuard.RefuseAncestry(path);
        try
        {
            await using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true);
            if (stream.Length != expectedLength ||
                Sha256.FromBytes(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false)) != expectedHash)
                return OperationResult.Fail<Unit>(FailureCode.RevisionIntegrityMismatch, $"TIFF length or SHA-256 changed at '{path}'.");
            return OperationResult.Ok();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return OperationResult.Fail<Unit>(FailureCode.Cancelled, "TIFF verification cancelled.");
        }
    }

    private static OperationResult<string> CheckCopy(IDeliveryFileGuard guard, PrnJobMember member, DeliveryFinalCheck check)
    {
        if (check.Failure is { } failure) return FileFailure(failure, check.Detail);
        string path = guard.FinalPath;
        if (check.Presence == DeliveryFilePresence.Present && (check.HardLinkCount != 1 || check.Identity == guard.SourceIdentity))
            return OperationResult.Fail<string>(FailureCode.RevisionIntegrityMismatch, $"Job TIFF is not an independent file at '{path}'.");
        return check.Presence == DeliveryFilePresence.Present && check.Hash == member.Sha256 && check.Length == member.ByteLength
            ? OperationResult.Ok(path)
            : OperationResult.Fail<string>(FailureCode.RevisionIntegrityMismatch, $"Job TIFF length or SHA-256 differs at '{path}'.");
    }

    private static OperationFailure FileFailure(DeliveryCode code, string? detail) =>
        OperationFailure.Create(code switch
        {
            DeliveryCode.Cancelled => FailureCode.Cancelled,
            DeliveryCode.SourceChanged or DeliveryCode.VerificationFailed => FailureCode.RevisionIntegrityMismatch,
            _ => FailureCode.WorkspaceError,
        }, detail ?? code.ToString());

    private static bool IsFileError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException;
}
