using System.IO;
using ImageMagick;
using PrintFlow.Domain.Files;
using PrintFlow.Domain.Outputs;
using PrintFlow.Domain.Results;
using PrintFlow.Workflow.Ports;

namespace PrintFlow.Infrastructure.Imaging;

public sealed partial class WicImagePreviewDecoder : IArtworkCornerPreviewDecoder
{
    public Task<OperationResult<ArtworkCornerPreview>> DecodeCornersAsync(
        WorkspaceFileRef file, PhotoshopPreparation preparation, ArtworkCornerSettings settings,
        ArtworkPreviewMode mode, ArtworkPreviewRegion region, CancellationToken token) =>
        Task.Run(() =>
        {
            try
            {
                using var image = RoundedArtworkRaster.Open(_workspace.ResolveAbsolute(file), preparation, token);
                int width = (int)image.Width, height = (int)image.Height;
                byte[] alpha = RoundedArtworkRaster.Alpha(image);
                var bounds = ArtworkCornerMask.FindBounds(alpha, width, height, token);
                bool valid = settings.IsValid && settings.RadiusMm <= bounds.MaximumRadiusMm + 1e-9;
                if (valid && mode != ArtworkPreviewMode.Original)
                {
                    byte[]? removed = mode == ArtworkPreviewMode.Removed ? new byte[alpha.Length] : null;
                    new ArtworkCornerMask(bounds, settings).Apply(alpha, width, token, removed);
                    if (removed is null)
                        RoundedArtworkRaster.ReplaceAlpha(image, alpha);
                    else
                    {
                        using var highlight = new MagickImage(MagickColors.Magenta, image.Width, image.Height);
                        RoundedArtworkRaster.ReplaceAlpha(highlight, removed);
                        image.Composite(highlight, CompositeOperator.Over);
                    }
                }

                if (region != ArtworkPreviewRegion.Full)
                    CropCorner(image, bounds, settings, region);
                if (image.Width > 900 || image.Height > 900)
                    image.Resize(900, 900);
                token.ThrowIfCancellationRequested();
                return OperationResult.Ok(new ArtworkCornerPreview(image.ToByteArray(MagickFormat.Png),
                    bounds.MaximumRadiusMm, valid));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or MagickException)
            {
                token.ThrowIfCancellationRequested();
                return OperationResult.Fail<ArtworkCornerPreview>(RoundedArtworkRaster.Failure(error.Message));
            }
        }, token);

    private static void CropCorner(MagickImage image, ArtworkPixelBounds bounds,
        ArtworkCornerSettings settings, ArtworkPreviewRegion region)
    {
        double radius = settings.IsValid ? settings.RadiusPixels(PrintDimensions.ProductionDpi) : 0;
        int size = (int)Math.Clamp(radius * 1.25 + 32, 96, Math.Max(96, Math.Max(image.Width, image.Height)));
        int width = Math.Min(size, (int)image.Width), height = Math.Min(size, (int)image.Height);
        bool right = region is ArtworkPreviewRegion.TopRight or ArtworkPreviewRegion.BottomRight;
        bool bottom = region is ArtworkPreviewRegion.BottomLeft or ArtworkPreviewRegion.BottomRight;
        int x = Math.Clamp(right ? bounds.Right + 16 - width : bounds.Left - 16, 0, (int)image.Width - width);
        int y = Math.Clamp(bottom ? bounds.Bottom + 16 - height : bounds.Top - 16, 0, (int)image.Height - height);
        image.Crop(new MagickGeometry(x, y, (uint)width, (uint)height));
        image.ResetPage();
    }
}
