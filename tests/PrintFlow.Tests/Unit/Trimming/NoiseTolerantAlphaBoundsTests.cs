using PrintFlow.Domain.Trimming;

namespace PrintFlow.Tests.Unit.Trimming;

public sealed class NoiseTolerantAlphaBoundsTests
{
    [Fact]
    public void An_isolated_dot_is_preserved_when_the_subject_is_small()
    {
        byte[] alpha = Canvas(40, 40, (x, y) => x is >= 10 and < 30 && y is >= 10 and < 30 ? (byte)200 : (byte)0);
        alpha[0] = 2;
        NoiseTolerantAlphaBounds.Compute(40, 40, alpha).ShouldBe(TrimBounds.FromEdges(0, 0, 30, 30));
    }

    [Theory]
    [InlineData(24, 10, 1, 20)]
    [InlineData(25, 1, 1, 0)]
    [InlineData(17, 11, 1, 0)]
    [InlineData(17, 1, 11, 0)]
    public void Only_tiny_faint_components_are_ignored(int alphaValue, int width, int height, int expectedStart)
    {
        // 10,000 foreground pixels allow up to ten detached low-alpha pixels per component.
        byte[] alpha = Canvas(140, 140, (x, y) =>
            x is >= 20 and < 120 && y is >= 20 and < 120 ? (byte)200 :
            x < width && y < height ? (byte)alphaValue : (byte)0);
        NoiseTolerantAlphaBounds.Compute(140, 140, alpha).ShouldBe(
            TrimBounds.FromEdges(expectedStart, expectedStart, 120, 120));
    }

    [Fact]
    public void A_long_detached_faint_stroke_is_preserved_even_on_large_artwork()
    {
        byte[] alpha = Canvas(240, 240, (x, y) =>
            x is >= 20 and < 220 && y is >= 20 and < 220 ? (byte)200 :
            x < 17 && y == 0 ? (byte)17 : (byte)0);
        NoiseTolerantAlphaBounds.Compute(240, 240, alpha).ShouldBe(TrimBounds.FromEdges(0, 0, 220, 220));
    }

    [Fact]
    public void Mixed_faint_pixels_connected_diagonally_to_the_subject_keep_their_full_extent()
    {
        byte[] alpha = Canvas(140, 140, (x, y) =>
            x is >= 20 and < 120 && y is >= 20 and < 120 ? (byte)200 : (byte)0);
        alpha[19 * 140 + 19] = 1;
        alpha[18 * 140 + 18] = 17;
        NoiseTolerantAlphaBounds.Compute(140, 140, alpha).ShouldBe(TrimBounds.FromEdges(18, 18, 120, 120));
    }

    [Fact]
    public void Diagonally_connected_faint_hair_is_retained_to_its_last_pixel()
    {
        byte[] alpha = Canvas(40, 40, (x, y) => x is >= 10 and < 30 && y is >= 10 and < 30 ? (byte)200 : (byte)0);
        // Four pixels are small enough to be discarded unless diagonal attachment is detected.
        for (int i = 6; i < 10; i++) alpha[i * 40 + i] = 1;
        NoiseTolerantAlphaBounds.Compute(40, 40, alpha).ShouldBe(TrimBounds.FromEdges(6, 6, 30, 30));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(24)]
    public void Entirely_faint_artwork_keeps_its_exact_extent(byte peak)
    {
        byte[] alpha = new byte[12 * 10];
        alpha[1 * 12 + 1] = 1;
        alpha[8 * 12 + 10] = peak;
        NoiseTolerantAlphaBounds.Compute(12, 10, alpha).ShouldBe(TrimBounds.FromEdges(1, 1, 11, 9));
    }

    [Theory]
    [InlineData(4, 10)]
    [InlineData(5, 0)]
    public void A_large_faint_component_is_not_assumed_to_be_a_speck(int faintArea, int expectedLeft)
    {
        // 400 stronger pixels: the cutoff is four. The fifth faint pixel protects the region.
        byte[] alpha = Canvas(40, 40, (x, y) => x is >= 10 and < 30 && y is >= 10 and < 30 ? (byte)200 : (byte)0);
        for (int i = 0; i < faintArea; i++) alpha[i] = 1;
        NoiseTolerantAlphaBounds.Compute(40, 40, alpha).ShouldBe(
            TrimBounds.FromEdges(expectedLeft, expectedLeft == 0 ? 0 : 10, 30, 30));
    }

    [Fact]
    public void Transparent_pixels_do_not_connect_detached_residue_to_foreground()
    {
        byte[] alpha = Canvas(40, 40, (x, y) => x is >= 10 and < 30 && y is >= 10 and < 30 ? (byte)200 : (byte)0);
        alpha[8 * 40 + 8] = 1;
        NoiseTolerantAlphaBounds.Compute(40, 40, alpha).ShouldBe(TrimBounds.FromEdges(10, 10, 30, 30));
    }

    [Fact]
    public void An_all_transparent_canvas_has_no_detected_subject() =>
        NoiseTolerantAlphaBounds.Compute(5, 4, new byte[20]).ShouldBeNull();

    [Fact]
    public void Cancellation_refuses_to_produce_bounds()
    {
        using CancellationTokenSource cancelled = new();
        cancelled.Cancel();
        Should.Throw<OperationCanceledException>(() =>
            NoiseTolerantAlphaBounds.Compute(5, 4, new byte[20], cancelled.Token));
    }

    private static byte[] Canvas(int width, int height, Func<int, int, byte> pixel)
    {
        byte[] alpha = new byte[width * height];
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++) alpha[y * width + x] = pixel(x, y);
        return alpha;
    }
}
