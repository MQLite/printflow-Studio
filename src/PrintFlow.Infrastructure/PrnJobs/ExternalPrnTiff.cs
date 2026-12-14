using System.IO;
using PrintFlow.Domain.Results;
using PrintFlow.Infrastructure.Adapters.Photoshop;
using PrintFlow.Workflow.Prn;

namespace PrintFlow.Infrastructure.Prn;

internal static class ExternalPrnTiff
{
    internal static OperationResult<Unit> ValidateAndPrepare(FileStream copy, ExternalTiffItem item)
    {
        try
        {
            copy.Position = 0;
            ProductionTiffInspector.PrepareExternalResolution(copy, item.WidthMm ?? 0, item.HeightMm ?? 0, item.Canvas);
            copy.Flush(flushToDisk: true);
            var inspected = new ProductionTiffInspector().InspectForReview(copy);
            if (inspected.IsSuccess) return OperationResult.Ok();
            return OperationResult.Fail<Unit>(inspected.Failure.Code, $"{item.FileName}: {inspected.Failure.TechnicalDetail}");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or OverflowException)
        {
            return OperationResult.Fail<Unit>(FailureCode.OutputValidationFailed, $"{item.FileName}: {ex.Message}");
        }
    }
}
