using System.Numerics;
using ImageMagick;

namespace PrintFlow.Infrastructure.Imaging;

internal static class FlatArtworkMatte
{
    internal const string ToolName = "extract_flat_artwork";
    internal static object Tool { get; } = new
    {
        type = "function", name = ToolName,
        description = "Extract standalone flat artwork, lettering or a logo on a single uniform opaque background from source pixels. Use only for a flat design, never a photographed person, object or garment.",
        strict = true,
        parameters = new { type = "object", properties = new Dictionary<string, object>(), required = Array.Empty<string>(), additionalProperties = false },
    };

    // The model identifies the subject. Independently verify that the perimeter supports a single matte colour.
    internal static byte[]? Extract(byte[] input, bool enhance, CancellationToken token)
    {
        using var image = new MagickImage(input);
        image.AutoOrient();
        image.ColorSpace = ColorSpace.sRGB;
        int w = (int)image.Width, h = (int)image.Height;
        byte[] src;
        using (var pixels = image.GetPixels())
            src = pixels.ToByteArray(PixelMapping.RGBA)!;
        var border = new List<Vector3>();
        void Add(int x, int y)
        {
            int i = (y * w + x) * 4;
            if (src[i + 3] == 255) border.Add(Rgb(src, i));
        }
        int count = 0;
        for (int x = 0; x < w; x += Math.Max(1, w / 256)) { Add(x, 0); Add(x, h - 1); count += 2; }
        for (int y = 0; y < h; y += Math.Max(1, h / 256)) { Add(0, y); Add(w - 1, y); count += 2; }
        if (border.Count < count * 0.9 || UniformColour(border) is not { } bg)
            return null;

        var inks = SampleInks(src, w, h, bg, token);
        var dst = (byte[])src.Clone();
        for (int y = 0; y < h; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = 0; x < w; x++)
            {
                int i = (y * w + x) * 4;
                if (src[i + 3] != 255) continue; // Existing coverage already describes this edge.
                var delta = Rgb(src, i) - bg;
                float distance = MaxAbs(delta);
                if (distance <= 10)
                {
                    dst[i + 3] = 0;
                    continue;
                }
                // JPEG ringing often lies several pixels outside the glyph. When flat ink colours are
                // well supported, use them to resolve low contrast samples even without an adjacent solid pixel.
                if (distance <= 72 && inks.Length != 0 &&
                    !MatchesInk(inks, delta) && !ContinuousStroke(src, w, h, x, y))
                {
                    float bestError = float.MaxValue, coverage = 1;
                    Vector3 best = default;
                    foreach (var ink in inks)
                    {
                        if (MaxAbs(ink) < 2 * distance) continue;
                        float a = Math.Clamp(Vector3.Dot(delta, ink) / ink.LengthSquared(), 0, 1);
                        float error = MaxAbs(delta - a * ink);
                        if (error < bestError) (bestError, coverage, best) = (error, a, ink);
                    }
                    if (bestError <= 20)
                    {
                        dst[i + 3] = coverage < 0.12f ? (byte)0 : ToByte(coverage * 255);
                        Write(dst, i, bg + best);
                        continue;
                    }
                }
                // Only unmix colours beside cleared background. Preserve low-contrast ink in solid interiors.
                bool edge = false;
                for (int dy = -2; dy <= 2 && !edge; dy++)
                for (int dx = -2; dx <= 2 && !edge; dx++)
                {
                    int xx = x + dx, yy = y + dy;
                    if ((uint)xx >= w || (uint)yy >= h) continue;
                    int j = (yy * w + xx) * 4;
                    edge = src[j + 3] == 255 && MaxAbs(Rgb(src, j) - bg) <= 10;
                }
                if (!edge)
                {
                    if (enhance && x > 0 && x < w - 1 && y > 0 && y < h - 1)
                    {
                        var rgb = bg + delta;
                        var mean = (Rgb(src, i - 4) + Rgb(src, i + 4) + Rgb(src, i - 4 * w) + Rgb(src, i + 4 * w)) / 4;
                        Write(dst, i, rgb + Vector3.Clamp((rgb - mean) * 0.35f, new(-3), new(3)));
                    }
                    continue;
                }
                // For C = a*F + (1-a)*B, find nearby ink on the same colour line.
                // Unmix RGB as well as alpha, otherwise the old background is printed as a fringe.
                float alpha = 1;
                for (int dy = -2; dy <= 2; dy++)
                for (int dx = -2; dx <= 2; dx++)
                {
                    int xx = x + dx, yy = y + dy;
                    if ((uint)xx >= w || (uint)yy >= h) continue;
                    int j = (yy * w + xx) * 4;
                    if (src[j + 3] != 255) continue;
                    var ink = Rgb(src, j) - bg;
                    if (MaxAbs(ink) < distance + 12) continue;
                    float a = Vector3.Dot(delta, ink) / ink.LengthSquared();
                    if (a > 0 && a < alpha && MaxAbs(delta - a * ink) <= 10)
                        alpha = a;
                }
                if (alpha < 1)
                {
                    Write(dst, i, bg + delta / alpha);
                    dst[i + 3] = ToByte(alpha * 255);
                }
            }
        }
        using var output = new MagickImage(dst, new PixelReadSettings(image.Width, image.Height, StorageType.Char, "RGBA"));
        output.Density = image.Density;
        output.BackgroundColor = MagickColors.Transparent;
        output.Alpha(AlphaAction.Background);
        return output.ToByteArray(MagickFormat.Png);
    }

    // Use flat interiors to learn a small print palette. Disable the palette shortcut for gradients.
    private static Vector3[] SampleInks(byte[] data, int w, int h, Vector3 bg, CancellationToken token)
    {
        var bins = new Dictionary<int, (int Count, Vector3 Sum)>();
        int step = Math.Max(1, Math.Max(w, h) / 400), total = 0;
        for (int y = 1; y < h - 1; y += step)
        {
            token.ThrowIfCancellationRequested();
            for (int x = 1; x < w - 1; x += step)
            {
                int i = 4 * (y * w + x);
                var c = Rgb(data, i);
                if (data[i + 3] != 255 || MaxAbs(c - bg) <= 10 ||
                    MaxAbs(c - Rgb(data, i - 4)) > 3 || MaxAbs(c - Rgb(data, i + 4)) > 3 ||
                    MaxAbs(c - Rgb(data, i - w * 4)) > 3 || MaxAbs(c - Rgb(data, i + w * 4)) > 3) continue;
                int bin = ((data[i] >> 3) << 10) | ((data[i + 1] >> 3) << 5) | (data[i + 2] >> 3);
                var old = bins.GetValueOrDefault(bin);
                bins[bin] = (old.Count + 1, old.Sum + c);
                total++;
            }
        }
        var common = bins.Values.Where(b => b.Count >= Math.Max(4, total / 200))
            .OrderByDescending(b => b.Count).Take(16).ToArray();
        return common.Sum(b => b.Count) >= 0.85 * total
            ? common.Select(b => b.Sum / b.Count - bg).ToArray() : [];
    }

    // Rare but continuous faint strokes can be absent from the sampled palette.
    private static bool ContinuousStroke(byte[] src, int w, int h, int x, int y)
    {
        if (x < 3 || y < 3 || x >= w - 3 || y >= h - 3) return false;
        int i = 4 * (y * w + x);
        var colour = Rgb(src, i);
        bool Matches(int step)
        {
            for (int k = -3; k <= 3; k++)
                if (MaxAbs(Rgb(src, i + k * step) - colour) > 3) return false;
            return true;
        }
        return Matches(4) || Matches(4 * w) || Matches(4 * (w - 1)) || Matches(4 * (w + 1));
    }

    internal static Vector3? UniformColour(List<Vector3> samples)
    {
        float Median(Func<Vector3, float> channel) => samples.Select(channel).Order().ElementAt(samples.Count / 2);
        var median = new Vector3(Median(p => p.X), Median(p => p.Y), Median(p => p.Z));
        return samples.Count(p => MaxAbs(p - median) <= 8) >= samples.Count * 0.90 ? median : null;
    }

    private static bool MatchesInk(Vector3[] inks, Vector3 delta)
    {
        foreach (var ink in inks)
            if (MaxAbs(ink - delta) <= 10) return true;
        return false;
    }

    private static Vector3 Rgb(byte[] data, int i) => new(data[i], data[i + 1], data[i + 2]);
    private static float MaxAbs(Vector3 c) => Math.Max(Math.Abs(c.X), Math.Max(Math.Abs(c.Y), Math.Abs(c.Z)));
    private static byte ToByte(float c) => (byte)Math.Clamp(MathF.Round(c), 0, 255);
    private static void Write(byte[] data, int i, Vector3 c) =>
        (data[i], data[i + 1], data[i + 2]) = (ToByte(c.X), ToByte(c.Y), ToByte(c.Z));
}
