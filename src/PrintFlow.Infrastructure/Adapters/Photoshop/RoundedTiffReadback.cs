using System.IO;
using PrintFlow.Domain.Outputs;
using PrintFlow.Domain.Results;
using PrintFlow.Infrastructure.Imaging;

namespace PrintFlow.Infrastructure.Adapters.Photoshop;

internal static class RoundedTiffReadback
{
    public static OperationFailure? Check(Stream stream, PhotoshopPreparation preparation,
        WhiteUnderbaseBranch branch, byte[] alpha, int edgeTolerance, CancellationToken token,
        byte[]? expectedSamples = null)
    {
        var inspected = new ProductionTiffInspector().InspectForReview(stream);
        if (inspected.IsFailure)
            return inspected.Failure;
        if (ProductionTiffPreparationMatch.Check(inspected.Value.Facts, preparation) is { } mismatch)
            return mismatch;

        var raster = inspected.Value.Raster;
        int width = raster.PixelWidth;
        int rowBytes = width * 5;
        byte[] row = new byte[rowBytes];
        byte[] expectedW1 = (int)branch > 0
            ? ArtworkInkCoverage.Contract(alpha, width, raster.PixelHeight, (int)branch, token) : alpha;
        for (int y = 0; y < raster.PixelHeight; y++)
        {
            token.ThrowIfCancellationRequested();
            ProductionTiffReviewDecoder.ReadSourceRows(stream, raster, rowBytes, y, 1, row);
            for (int x = 0; x < width; x++)
            {
                int pixel = y * width + x, sample = x * 5;
                ReadOnlySpan<byte> inks = row.AsSpan(sample, 4);
                int white = 255 - row[sample + 4];
                int colorLimit = alpha[pixel] == 0 ? 0 : Math.Min(255, alpha[pixel] + edgeTolerance);
                int whiteDifference = Math.Abs(white - expectedW1[pixel]);
                bool invalid = inks[0] > colorLimit || inks[1] > colorLimit ||
                      inks[2] > colorLimit || inks[3] > colorLimit ||
                      (expectedW1[pixel] == 0 ? white != 0 : whiteDifference > edgeTolerance) ||
                      (expectedSamples is not null && !row.AsSpan(sample, 5).SequenceEqual(expectedSamples.AsSpan(pixel * 5, 5)));
                if (invalid)
                    return RoundedArtworkRaster.Failure(
                        $"Rounded TIFF ink mismatch at ({x}, {y}). CMYK={inks[0]},{inks[1]},{inks[2]},{inks[3]}; " +
                        $"W1={white}, artwork coverage={alpha[pixel]}, expected W1={expectedW1[pixel]}.");
            }
        }
        return null;
    }
}
