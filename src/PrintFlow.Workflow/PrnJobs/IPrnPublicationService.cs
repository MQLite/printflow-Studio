using PrintFlow.Domain.Results;

namespace PrintFlow.Workflow.Prn;

public interface IPrnPublicationService
{
    /// <summary>Replay the submitted request. An explicit retry names the failed attempt it replaces.</summary>
    Task<OperationResult<PrnExportAttempt>> ExportAsync(Guid requestId, string finalPath,
        CancellationToken cancellationToken, Guid? retryAfter = null);

    /// <summary>Reconcile interrupted publications from disk and SQLite without starting MainTop.</summary>
    Task<OperationResult<Unit>> RecoverPendingAsync(CancellationToken cancellationToken);
}

public sealed record PrnInspection(Guid JobId, Guid AttemptId, string StagingPath,
    long? Length = null, string? Sha256 = null, MaintopRaster? Raster = null,
    bool InputsVerified = false, bool CompletedRip = false, bool HasIntent = false,
    bool CanRecover = false, bool CanRegenerate = false, string? Detail = null);

public interface IExternalPrnRecovery
{
    Task<OperationResult<PrnInspection>> InspectAsync(Guid requestId, CancellationToken cancellationToken);
    Task<OperationResult<PrnExportAttempt>> RecoverAsync(Guid requestId, Guid attemptId, CancellationToken cancellationToken);
}
