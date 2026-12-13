using System.Collections;

namespace PrintFlow.Domain.Trimming;

/// <summary>Conservative bounds excluding small, detached, low-alpha components.</summary>
/// <remarks>
/// Eight-neighbour connectivity preserves diagonal hairs and every faint fringe touching a
/// stronger pixel. If the entire artwork is faint, its exact bounds survive.
/// This selects a canvas rectangle; it neither erases nor changes any retained pixel.
/// </remarks>
public static class NoiseTolerantAlphaBounds
{
    // Meitu can leave a small gradient (observed peak 17/255). For these additional
    // candidates, stay below 10% opacity and protect long, thin marks at any resolution.
    private const byte MaxFaintAlpha = 24;
    private const int MaxSpeckSpan = 16;

    public static TrimBounds? Compute(
        int width, int height, ReadOnlySpan<byte> alpha, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        TrimBounds? exact = AlphaBounds.Compute(width, height, alpha);
        if (exact is null) return null;

        int strongPixels = 0;
        bool hasFaint = false;
        int left = width, top = height, right = 0, bottom = 0;
        for (int y = 0; y < height; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (int x = 0; x < width; x++)
            {
                byte value = alpha[y * width + x];
                if (value <= MaxFaintAlpha)
                {
                    hasFaint |= value != 0;
                    continue;
                }
                strongPixels++;
                left = Math.Min(left, x);
                top = Math.Min(top, y);
                right = Math.Max(right, x + 1);
                bottom = Math.Max(bottom, y + 1);
            }
        }

        if (strongPixels == 0 || !hasFaint) return exact;

        // Keep the generous allowance for alpha-1 residue. More visible specks must
        // occupy at most 0.1% of the foreground, with no minimum on small artwork.
        int alphaOneAreaLimit = Math.Max(4, strongPixels / 100);
        int faintAreaLimit = strongPixels / 1000;
        BitArray visited = new(alpha.Length);
        Stack<int> pending = new();
        for (int start = 0; start < alpha.Length; start++)
        {
            if ((start & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
            if (alpha[start] is 0 or > MaxFaintAlpha || visited[start]) continue;

            int area = 0;
            byte peakAlpha = 0;
            int componentLeft = width, componentTop = height, componentRight = 0, componentBottom = 0;
            bool touchesForeground = false;
            visited[start] = true;
            pending.Push(start);
            while (pending.TryPop(out int index))
            {
                if ((area & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
                area++;
                peakAlpha = Math.Max(peakAlpha, alpha[index]);
                int x = index % width, y = index / width;
                componentLeft = Math.Min(componentLeft, x);
                componentTop = Math.Min(componentTop, y);
                componentRight = Math.Max(componentRight, x + 1);
                componentBottom = Math.Max(componentBottom, y + 1);
                for (int ny = Math.Max(0, y - 1); ny <= Math.Min(height - 1, y + 1); ny++)
                for (int nx = Math.Max(0, x - 1); nx <= Math.Min(width - 1, x + 1); nx++)
                {
                    int neighbour = ny * width + nx;
                    if (alpha[neighbour] > MaxFaintAlpha) touchesForeground = true;
                    else if (alpha[neighbour] != 0 && !visited[neighbour])
                    {
                        visited[neighbour] = true;
                        pending.Push(neighbour);
                    }
                }
            }

            bool isSpeck = peakAlpha == 1
                ? area <= alphaOneAreaLimit
                : area <= faintAreaLimit &&
                  componentRight - componentLeft <= MaxSpeckSpan &&
                  componentBottom - componentTop <= MaxSpeckSpan;
            if (!touchesForeground && isSpeck) continue;
            left = Math.Min(left, componentLeft);
            top = Math.Min(top, componentTop);
            right = Math.Max(right, componentRight);
            bottom = Math.Max(bottom, componentBottom);
        }

        return TrimBounds.FromEdges(left, top, right, bottom);
    }
}
