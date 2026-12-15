using PrintFlow.Domain.Files;
using PrintFlow.Domain.Outputs;
using PrintFlow.Domain.Results;

namespace PrintFlow.Workflow.Ports;

public enum ArtworkPreviewMode { Rounded, Original, Removed }
public enum ArtworkPreviewRegion { Full, TopLeft, TopRight, BottomLeft, BottomRight }

public sealed record ArtworkCornerPreview(ReadOnlyMemory<byte> Png, double MaximumRadiusMm, bool ValidRadius);

public interface IArtworkCornerPreviewDecoder
{
    Task<OperationResult<ArtworkCornerPreview>> DecodeCornersAsync(
        WorkspaceFileRef file, PhotoshopPreparation preparation, ArtworkCornerSettings settings,
        ArtworkPreviewMode mode, ArtworkPreviewRegion region, CancellationToken token);
}
