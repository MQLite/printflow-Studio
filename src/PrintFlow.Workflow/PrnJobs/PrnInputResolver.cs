using PrintFlow.Domain.Ids;
using PrintFlow.Domain.Results;
using PrintFlow.Workflow.Delivery;
using PrintFlow.Workflow.Ports;

namespace PrintFlow.Workflow.Prn;

/// <summary>Read handles on the verified source and its standalone job copy, held through publication.</summary>
public interface IPrnJobInputLease : IDisposable
{
    string Path { get; }
}

public interface IPrnJobInputFiles
{
    Task<OperationResult<Unit>> VerifySourceAsync(ApprovedArtifact artifact, CancellationToken cancellationToken);
    Task<OperationResult<string>> CopyVerifiedAsync(PrnJobMember member, Guid jobId, CancellationToken cancellationToken);
    OperationResult<IPrnJobInputLease> HoldVerified(PrnJobMember member, Guid jobId, CancellationToken cancellationToken);
}

public sealed class PrnInputResolver(ISessionRepository sessions, IPrnJobInputFiles files, ITiffReviewDecoder? tiffDecoder = null)
{
    public async Task<OperationResult<PrnJobMember>> ResolveAsync(
        ArtifactKey key, ReviewId reviewId, int copies, CancellationToken cancellationToken)
    {
        if (key.Kind != ArtifactKind.ApprovedPrintTiff || reviewId.Value == Guid.Empty || copies <= 0)
            return OperationResult.Fail<PrnJobMember>(FailureCode.PreconditionNotMet,
                "A PRN input requires a specific TIFF approval and a positive copy count.");
        var session = await sessions.LoadAsync(key.SessionId, cancellationToken);
        if (session.IsFailure) return session.Failure;
        if (session.Value is not { } aggregate)
            return OperationResult.Fail<PrnJobMember>(FailureCode.PreconditionNotMet, "The TIFF session is missing.");
        ArtifactResolution resolution = ApprovedArtifactResolver.Resolve(aggregate, key);
        if (resolution.Artifact is not { } artifact)
            return OperationResult.Fail<PrnJobMember>(FailureCode.PreconditionNotMet, $"TIFF approval refused: {resolution.Refusal}.");
        if (artifact.ReviewId != reviewId)
            return OperationResult.Fail<PrnJobMember>(FailureCode.PreconditionNotMet, "The selected TIFF review has changed.");
        string approvedFolder = aggregate.Session.Workspace.RelativePath + "/Approved/";
        if (!artifact.File.RelativePath.StartsWith(approvedFolder, StringComparison.OrdinalIgnoreCase))
            return OperationResult.Fail<PrnJobMember>(FailureCode.PreconditionNotMet, "The TIFF is outside its approved session directory.");

        var verified = await files.VerifySourceAsync(artifact, cancellationToken);
        if (verified.IsFailure) return verified.Failure;
        if (artifact.PhysicalWidthMm is null && artifact.PhysicalHeightMm is null && tiffDecoder is not null)
        {
            var geometry = await tiffDecoder.ReadApprovedGeometryAsync(artifact.File, artifact.ApprovedSha256, cancellationToken);
            if (geometry.IsFailure) return geometry.Failure;
            var sized = ApprovedTiffDimensions.FromGeometry(artifact, geometry.Value);
            if (sized.IsFailure) return sized.Failure;
            artifact = sized.Value;
        }
        if (artifact.PhysicalWidthMm is not { } width || !double.IsFinite(width) || width <= 0 ||
            artifact.PhysicalHeightMm is not { } height || !double.IsFinite(height) || height <= 0)
            return OperationResult.Fail<PrnJobMember>(FailureCode.OutputValidationFailed, "Approved TIFF dimensions are unavailable.");
        return new PrnJobMember(key, reviewId, artifact.ApprovedSha256, artifact.ApprovedLength,
            artifact.File, width, height, copies);
    }

    public async Task<OperationResult<Unit>> VerifyAsync(PrnJobMember member, CancellationToken cancellationToken)
    {
        var current = await ResolveAsync(member.Key, member.ReviewId, member.Copies, cancellationToken);
        if (current.IsFailure) return current.Failure;
        return current.Value == member ? OperationResult.Ok() :
            OperationResult.Fail<Unit>(FailureCode.RevisionIntegrityMismatch, "The approved TIFF differs from its job snapshot.");
    }

    public async Task<OperationResult<string>> CopyVerifiedAsync(PrnJobMember member, Guid jobId, CancellationToken cancellationToken)
    {
        var current = await VerifyAsync(member, cancellationToken);
        if (current.IsFailure) return current.Failure;
        return await files.CopyVerifiedAsync(member, jobId, cancellationToken);
    }

    public async Task<OperationResult<IPrnJobInputLease>> HoldVerifiedAsync(
        PrnJobMember member, Guid jobId, CancellationToken cancellationToken)
    {
        var current = await VerifyAsync(member, cancellationToken);
        if (current.IsFailure) return current.Failure;
        return files.HoldVerified(member, jobId, cancellationToken);
    }
}
