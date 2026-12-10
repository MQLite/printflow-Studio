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
