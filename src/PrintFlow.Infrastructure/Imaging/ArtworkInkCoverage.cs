namespace PrintFlow.Infrastructure.Imaging;

internal static class ArtworkInkCoverage
{
    public static byte[] Contract(byte[] alpha, int width, int height, int radius, CancellationToken token)
    {
        // The Photoshop references use a 3x3 cross for 1 px and a 5x5 window without corners
        // for 2 px. Clip at the canvas edge and retain the minimum fractional coverage.
        var contracted = new byte[alpha.Length];
        for (int y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            int row = y * width;
            for (int x = 0; x < width; x++)
            {
                byte minimum = alpha[row + x];
                for (int dy = -radius; dy <= radius && minimum != 0; dy++)
                {
                    int neighbourRow = Math.Clamp(y + dy, 0, height - 1) * width;
                    int horizontal = Math.Abs(dy) == radius ? radius - 1 : radius;
                    int right = Math.Min(x + horizontal, width - 1);
                    for (int nx = Math.Max(x - horizontal, 0); nx <= right; nx++)
                        minimum = Math.Min(minimum, alpha[neighbourRow + nx]);
                }
                contracted[row + x] = minimum;
            }
        }
        return contracted;
    }
}
