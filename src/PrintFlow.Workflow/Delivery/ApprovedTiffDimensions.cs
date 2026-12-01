using PrintFlow.Domain.Results;
using PrintFlow.Workflow.Ports;

namespace PrintFlow.Workflow.Delivery;

internal static class ApprovedTiffDimensions
{
    internal static OperationResult<ApprovedArtifact> FromGeometry(ApprovedArtifact artifact, TiffCanvasGeometry tiff)
    {
        if (tiff.PixelWidth <= 0 || tiff.PixelHeight <= 0 || !Positive(tiff.XResolutionDpi) || !Positive(tiff.YResolutionDpi))
            return OperationResult.Fail<ApprovedArtifact>(FailureCode.OutputValidationFailed, "Invalid TIFF canvas geometry.");
        return artifact with
        {
            PhysicalWidthMm = tiff.PixelWidth * 25.4 / tiff.XResolutionDpi,
            PhysicalHeightMm = tiff.PixelHeight * 25.4 / tiff.YResolutionDpi,
        };
    }

    private static bool Positive(double value) => double.IsFinite(value) && value > 0;
}
