using PrintFlow.Domain.Results;
using PrintFlow.Workflow.Ports;
using PrintFlow.Workflow.Delivery;

namespace PrintFlow.Workflow.Prn;

public sealed record MaintopLayoutEvidence(Guid JobId, string DocumentPath, double PageWidthMm,
    double PageHeightMm, IReadOnlyList<MainTopObjectReadback> Objects);

public sealed record MaintopPrintSettings(string Device, string DriverPort, string Resolution, string Media,
    string WhiteInk, bool Mirrored, double ScalePercent, double Copies);
public sealed record MaintopRaster(int Columns, int Rows, int BytesPerPlaneRow, int Planes);
public sealed record MaintopRipReadback(string DocumentName, int Page, string LastProgress, DateTimeOffset ReturnedAt,
    string? Diagnostics = null);
public sealed record PrnExportEvidence(MaintopLayoutEvidence Layout, PrnPreset RequestedPreset,
    MaintopPrintSettings Settings, string OutputRoute, MaintopRipReadback CompletedRip, MaintopRaster Raster, PrnOutputFile StagedFile, DeliveryFileIdentity StagedIdentity);

public interface IMaintopPrnExporter
{
    Task<OperationResult<PrnExportEvidence>> ExportAsync(Guid jobId, Guid attemptId, string outputPath,
        IWorkstationAutomationLease lease, CancellationToken cancellationToken);

    /// <summary>Prepare and verify a separate editable MainTop document under the caller's lease.</summary>
    Task<OperationResult<MaintopLayoutEvidence>> PrepareLayoutAsync(Guid jobId,
        IWorkstationAutomationLease lease, CancellationToken cancellationToken);
}
