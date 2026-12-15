using System.IO;
using PrintFlow.Domain.Outputs;

namespace PrintFlow.Infrastructure.Imaging;

public readonly record struct ArtworkPixelBounds(int Left, int Top, int Right, int Bottom)
{
    public int Width => Right - Left;
    public int Height => Bottom - Top;
    public double MaximumRadiusMm => ArtworkCornerSettings.MaximumRadiusMm(Math.Min(Width, Height));
}

/// <summary>Coordinates are on the final raster, and right and bottom are exclusive.</summary>
internal sealed class ArtworkCornerMask(ArtworkPixelBounds bounds, ArtworkCornerSettings settings)
{
    private const int Subpixels = 8;
    public ArtworkPixelBounds Bounds { get; } = bounds;

    public static ArtworkPixelBounds FindBounds(byte[] alpha, int width, int height, CancellationToken token)
    {
        int left = width, top = height, right = 0, bottom = 0;
        for (int y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = 0; x < width; x++)
            {
                if (alpha[y * width + x] == 0)
                    continue;
                left = Math.Min(left, x);
                top = Math.Min(top, y);
                right = Math.Max(right, x + 1);
                bottom = y + 1;
            }
        }
        if (right == 0)
            throw new ArtworkCornerException("The approved raster has no visible artwork.");
        return new(left, top, right, bottom);
    }

    public void Apply(byte[] alpha, int width, CancellationToken token, byte[]? removed = null)
    {
        if (!settings.IsValid || settings.Enabled && settings.RadiusMm > Bounds.MaximumRadiusMm + 1e-9)
            throw new ArtworkCornerException("The radius exceeds half the short edge of the visible artwork.");
        if (!settings.Applies)
            return;

        double radius = Math.Min(settings.RadiusPixels(PrintDimensions.ProductionDpi), Math.Min(Bounds.Width, Bounds.Height) / 2.0);
        int size = (int)Math.Ceiling(radius);
        for (int y = 0; y < Bounds.Height; y++)
        {
            token.ThrowIfCancellationRequested();
            int bottom = Bounds.Height - 1 - y;
            if (y >= size && bottom >= size)
                continue;

            for (int x = 0; x < Bounds.Width; x++)
            {
                int right = Bounds.Width - 1 - x;
                if (x >= size && right >= size)
                {
                    x = Bounds.Width - size - 1;
                    continue;
                }

                // The four cutout regions are disjoint, even when their samples share a pixel.
                const int total = Subpixels * Subpixels;
                int cut = Missing(ArtworkCorners.TopLeft, x, y) +
                    Missing(ArtworkCorners.TopRight, right, y) +
                    Missing(ArtworkCorners.BottomLeft, x, bottom) +
                    Missing(ArtworkCorners.BottomRight, right, bottom);
                if (cut == 0)
                    continue;
                int index = (Bounds.Top + y) * width + Bounds.Left + x;
                byte original = alpha[index];
                alpha[index] = (byte)((original * (total - cut) + total / 2) / total);
                if (removed is not null)
                    removed[index] = (byte)(original - alpha[index]);
            }
        }

        int Missing(ArtworkCorners corner, int x, int y) =>
            x < size && y < size && (settings.Corners & corner) != 0
                ? Subpixels * Subpixels - Coverage(x, y, radius) : 0;
    }

    private static int Coverage(int x, int y, double radius)
    {
        static double DistanceSquared(double x, double y, double r)
        {
            double dx = Math.Max(0, r - x), dy = Math.Max(0, r - y);
            return dx * dx + dy * dy;
        }

        double squared = radius * radius;
        if (DistanceSquared(x, y, radius) <= squared)
            return Subpixels * Subpixels;
        if (DistanceSquared(x + 1, y + 1, radius) >= squared)
            return 0;

        int samples = 0;
        for (int j = 0; j < Subpixels; j++)
        for (int i = 0; i < Subpixels; i++)
            if (DistanceSquared(x + (i + 0.5) / Subpixels, y + (j + 0.5) / Subpixels, radius) <= squared)
                samples++;
        return samples;
    }
}

internal sealed class ArtworkCornerException(string message) : IOException(message);
