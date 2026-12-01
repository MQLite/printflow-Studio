using PrintFlow.Domain.Results;
using PrintFlow.Workflow.Ports;

namespace PrintFlow.Workflow.Prn;

public sealed record MaintopLayoutEvidence(Guid JobId, string DocumentPath, double PageWidthMm,
    double PageHeightMm, IReadOnlyList<MainTopObjectReadback> Objects);

public interface IMaintopPrnExporter
{
    /// <summary>Prepare and verify a separate editable MainTop document under the caller's lease.</summary>
    Task<OperationResult<MaintopLayoutEvidence>> PrepareLayoutAsync(Guid jobId,
        IWorkstationAutomationLease lease, CancellationToken cancellationToken);
}
