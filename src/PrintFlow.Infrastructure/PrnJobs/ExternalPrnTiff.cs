using System.IO;
using PrintFlow.Domain.Results;
using PrintFlow.Infrastructure.Adapters.Photoshop;
using PrintFlow.Workflow.Prn;

namespace PrintFlow.Infrastructure.Prn;

internal static class ExternalPrnTiff
{
    internal static OperationResult<Unit> ValidateAndPrepare(FileStream copy, ExternalTiffItem item) =>
        Validate(copy, item, prepareCopy: true).Map(_ => Unit.Value);

    internal static OperationResult<bool> CanLink(FileStream original, ExternalTiffItem item) =>
        Validate(original, item, prepareCopy: false);

    private static OperationResult<bool> Validate(FileStream input, ExternalTiffItem item, bool prepareCopy)
    {
        try
        {
            input.Position = 0;
            if (!ProductionTiffInspector.TryPrepareExternalResolution(input, item.WidthMm ?? 0, item.HeightMm ?? 0,
                    item.Canvas, prepareCopy))
                return false;
            if (prepareCopy) input.Flush(flushToDisk: true);
            var inspected = new ProductionTiffInspector().InspectForReview(input);
            if (inspected.IsSuccess) return true;
            return OperationResult.Fail<bool>(inspected.Failure.Code, $"{item.FileName}: {inspected.Failure.TechnicalDetail}");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or OverflowException)
        {
            return OperationResult.Fail<bool>(FailureCode.OutputValidationFailed, $"{item.FileName}: {ex.Message}");
        }
    }
}
