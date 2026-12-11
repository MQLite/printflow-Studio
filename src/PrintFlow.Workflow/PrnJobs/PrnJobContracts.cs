using PrintFlow.Domain.Files;
using PrintFlow.Domain.Ids;
using PrintFlow.Domain.Results;
using PrintFlow.Workflow.Delivery;

namespace PrintFlow.Workflow.Prn;

public sealed record PrnJobMember(
    ArtifactKey Key, ReviewId ReviewId, Sha256 Sha256, long ByteLength,
    WorkspaceFileRef Source, double WidthMm, double HeightMm, int Copies);

public enum PrnJobMode { Sample, ProductionRow, ExternalTiff }
public sealed record PrnPreset(string Name, double WidthMm = 570, double GapMm = 10, string? DriverProfile = null);
public sealed record PrnDraft(long Revision, IReadOnlyList<PrnJobMember> Members);
public sealed record PrnJobSnapshot(
    Guid JobId, Guid RequestId, PrnJobMode Mode, PrnPreset Preset,
    IReadOnlyList<PrnJobMember> Members, long? DraftRevision, bool CenterRows = true, ExternalPrnRequest? External = null);

public sealed record PrnPlacement(
    ReviewId ReviewId, int CopyNumber, double XMm, double YMm, double WidthMm, double HeightMm, int RotationDegrees);
public enum PrnAttemptOutcome { Failed, Cancelled, NeedsReview, Exported }
public sealed record PrnOutputFile(string Path, long ByteLength, Sha256 Sha256);
public enum PrnAttemptFailure { WorkstationUnavailable }
public sealed record PrnExportAttempt(
    Guid AttemptId, PrnAttemptOutcome Outcome, string StagingPath, PrnOutputFile? FinalFile, string? Detail,
    PrnAttemptFailure? FailureReason = null);
public enum PrnJobStatus { LayoutPending, LayoutRecorded, NeedsReview, Exported, Exporting }
public sealed record PrnJobProgress(
    PrnJobStatus Status, IReadOnlyList<PrnPlacement> Placements, IReadOnlyList<PrnExportAttempt> Attempts);

public sealed record PrnJobHistoryItem(PrnJobSnapshot Job, PrnJobProgress Progress, string? TargetPath);

public interface IPrnJobRepository
{
    Task<OperationResult<PrnDraft>> GetDraftAsync(CancellationToken cancellationToken);
    Task<OperationResult<PrnDraft>> AddAsync(PrnJobMember member, CancellationToken cancellationToken);
    Task<OperationResult<PrnDraft>> SetCopiesAsync(ArtifactKey key, ReviewId reviewId, int copies,
        long expectedDraftRevision, CancellationToken cancellationToken);
    Task<OperationResult<PrnJobSnapshot>> SubmitRowAsync(Guid requestId, PrnJobMember member, PrnPreset preset,
        CancellationToken cancellationToken);
    Task<OperationResult<PrnJobHistoryItem?>> FindHistoryByRequestAsync(Guid requestId, CancellationToken ct);
    Task<OperationResult<IReadOnlyList<PrnJobHistoryItem>>> ListForSessionAsync(SessionId sessionId,
        CancellationToken cancellationToken);
    Task<OperationResult<PrnDraft>> RemoveAsync(ArtifactKey key, ReviewId reviewId, long expectedDraftRevision,
        CancellationToken cancellationToken);
    Task<OperationResult<PrnJobSnapshot?>> FindByIdAsync(Guid jobId, CancellationToken cancellationToken);
    Task<OperationResult<PrnJobSnapshot?>> FindByRequestAsync(Guid requestId, CancellationToken cancellationToken);
    Task<OperationResult<PrnJobSnapshot>> SubmitAsync(Guid requestId, PrnJobMode mode, PrnPreset preset,
        long expectedDraftRevision, CancellationToken cancellationToken);
    Task<OperationResult<Unit>> RecordPlacementsAsync(Guid jobId, IReadOnlyList<PrnPlacement> placements,
        CancellationToken cancellationToken);
    Task<OperationResult<Unit>> RecordAttemptAsync(Guid jobId, PrnExportAttempt attempt, CancellationToken cancellationToken);
    Task<OperationResult<PrnJobProgress?>> GetProgressAsync(Guid jobId, CancellationToken cancellationToken);
}
