using System.IO;
using System.Security.Cryptography;
using PrintFlow.Domain.Files;
using PrintFlow.Domain.Ids;
using PrintFlow.Domain.Outputs;
using PrintFlow.Infrastructure.Adapters.Fake;
using PrintFlow.Infrastructure.Adapters.Magick;
using PrintFlow.Infrastructure.Adapters.Photoshop;
using PrintFlow.Infrastructure.Imaging;
using PrintFlow.Infrastructure.Workspace;
using PrintFlow.Tests.Fixtures;
using PrintFlow.Workflow.Ports;

namespace PrintFlow.Tests.Integration.Automation;

public sealed class RoundedArtworkTests
{
    [Fact]
    public async Task Separate_lettering_above_and_below_the_image_is_previewed_before_confirmation()
    {
        using var temp = new TempWorkspace();
        var workspace = new FileWorkspace(temp.Root);
        var input = WorkspaceFileRef.Create("Sessions/QA/Working/lettering.png", WorkspaceArea.Working);
        var path = workspace.ResolveAbsolute(input);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // A T above the rectangle at the left and a mirrored L below it on the right.
        byte[] png = SyntheticImages.PngWithAlpha(660, 480, (x, y) =>
            (x is >= 20 and < 640 && y is >= 85 and < 395) ||
            (x is >= 20 and < 85 && y is >= 20 and < 30) ||
            (x is >= 47 and < 58 && y is >= 30 and < 70) ||
            (x is >= 630 and < 640 && y is >= 410 and < 460) ||
            (x is >= 575 and < 640 && y is >= 450 and < 460) ? (byte)255 : (byte)0);
        File.WriteAllBytes(path, png);
        var hash = Sha256.FromBytes(SHA256.HashData(png));
        var revision = RevisionId.From(Guid.NewGuid());
        var decoder = new WicImagePreviewDecoder(workspace);
        var settings = new ArtworkCornerSettings(true, 10, ArtworkCorners.TopLeft);
        async Task<byte[]> Preview(ArtworkPreviewMode mode, int widthMm, ArtworkCornerSettings draft)
        {
            var plan = new FitWithinBoundsPreparation(PrintPreparationPlan.For(revision, hash, 660, 480,
                PrintDimensions.FromMillimetres(widthMm, 200, SizePreset.Custom)));
            var result = await decoder.DecodeCornersAsync(input, plan, draft, mode, ArtworkPreviewRegion.Full, default);
            result.Value.ValidRadius.ShouldBeTrue();
            using var image = new ImageMagick.MagickImage(result.Value.Png.ToArray());
            image.Width.ShouldBe((uint)plan.ProjectedPixelWidth);
            image.Height.ShouldBe((uint)plan.ProjectedPixelHeight);
            return RoundedArtworkRaster.Alpha(image);
        }

        byte[] before = await Preview(ArtworkPreviewMode.Original, 280, settings);
        byte[] after = await Preview(ArtworkPreviewMode.Rounded, 280, settings);
        before[22 * 660 + 22].ShouldBe((byte)255);
        after[22 * 660 + 22].ShouldBe((byte)0);
        after[456 * 660 + 636].ShouldBe((byte)255);
        after[200 * 660 + 320].ShouldBe((byte)255);
        (await Preview(ArtworkPreviewMode.Rounded, 280, settings with { RadiusMm = 0 })).ShouldBe(before);
        (await Preview(ArtworkPreviewMode.Rounded, 35, settings)).Length.ShouldBeLessThan(before.Length);
        (await Preview(ArtworkPreviewMode.Rounded, 280, settings)).ShouldBe(after);
        File.ReadAllBytes(path).ShouldBe(png);
    }

    [Theory]
    [InlineData(3, 35)]
    [InlineData(5, 59)]
    [InlineData(10, 118)]
    [InlineData(15, 177)]
    [InlineData(20, 236)]
    public void Presets_keep_millimetres_and_derive_rounded_pixels(double mm, int pixels) =>
        Math.Round(new ArtworkCornerSettings(true, mm, ArtworkCorners.All).RadiusPixels(300)).ShouldBe(pixels);

    [Fact]
    public void Nominal_280_by_200_mm_has_a_100_mm_limit_on_the_300_ppi_grid() =>
        new ArtworkPixelBounds(0, 0, 3307, 2362).MaximumRadiusMm.ShouldBe(100);

    [Theory]
    [InlineData(21, 21, ArtworkCorners.All)]
    [InlineData(31, 21, ArtworkCorners.TopLeft)]
    [InlineData(21, 31, ArtworkCorners.TopRight | ArtworkCorners.BottomLeft)]
    public void Maximum_radius_masks_only_selected_corners_and_preserves_existing_alpha(
        int width, int height, ArtworkCorners selected)
    {
        byte[] source = new byte[width * height];
        for (int y = 2; y < height - 2; y++)
            Array.Fill(source, (byte)160, y * width + 2, width - 4);
        int center = (height / 2) * width + width / 2;
        source[center] = 0;
        var bounds = ArtworkCornerMask.FindBounds(source, width, height, default);
        bounds.ShouldBe(new ArtworkPixelBounds(2, 2, width - 2, height - 2));
        byte[] adjusted = (byte[])source.Clone(), removed = new byte[source.Length];
        var mask = new ArtworkCornerMask(bounds, new(true, bounds.MaximumRadiusMm, selected));
        mask.Apply(adjusted, width, default, removed);
        adjusted[center].ShouldBe((byte)0);
        adjusted[2 * width + width / 2].ShouldBe((byte)160);
        foreach (var (flag, index) in new[] {
            (ArtworkCorners.TopLeft, 2 * width + 2),
            (ArtworkCorners.TopRight, 3 * width - 3),
            (ArtworkCorners.BottomLeft, (height - 3) * width + 2),
            (ArtworkCorners.BottomRight, (height - 2) * width - 3) })
            adjusted[index].ShouldBe(selected.HasFlag(flag) ? (byte)0 : (byte)160);
        adjusted.Any(a => a is > 0 and < 160).ShouldBeTrue();
        adjusted.Zip(removed).Select(p => (byte)(p.First + p.Second)).ShouldBe(source);
        byte[] rerun = (byte[])source.Clone();
        mask.Apply(rerun, width, default);
        rerun.ShouldBe(adjusted);
        new ArtworkCornerMask(bounds, new(true, 0, ArtworkCorners.All)).Apply(rerun, width, default);
        rerun.ShouldBe(adjusted);
        Should.Throw<ArtworkCornerException>(() =>
            new ArtworkCornerMask(bounds, new(true, bounds.MaximumRadiusMm + .01, selected)).Apply(rerun, width, default));
        Should.Throw<ArtworkCornerException>(() =>
            ArtworkCornerMask.FindBounds(new byte[width * height], width, height, default));
    }

    [Theory]
    [InlineData(WhiteUnderbaseBranch.W1_0px, true)]
    [InlineData(WhiteUnderbaseBranch.W1_1px, false)]
    [InlineData(WhiteUnderbaseBranch.W1_2px, false)]
    public async Task Actual_tiff_has_no_ink_in_cutouts_and_readback_rejects_wrong_planes(
        WhiteUnderbaseBranch branch, bool large)
    {
        using var temp = new TempWorkspace();
        var workspace = new FileWorkspace(temp.Root);
        const string presetJson = """
            {"photoshopContract":{"colourSettings":{"rgbWorkingSpace":"sRGB IEC61966-2.1",
            "cmykWorkingSpace":"Coated FOGRA39 (ISO 12647-2:2004)","grayWorkingSpace":"Dot Gain 15%","spotWorkingSpace":"Dot Gain 15%"}}}
            """;
        byte[] presetBytes = System.Text.Encoding.UTF8.GetBytes(presetJson);
        var preset = new ProductionPresetRef("test", "1", Sha256.FromBytes(SHA256.HashData(presetBytes)));
        var processor = new MagickProductionTiffProcessor(workspace, temp.CreateSourceFile("preset.json", presetBytes), preset.ManifestSha256);
        var request = RoundedArtworkFixture.Create(workspace, preset, branch, "enabled", large);
        var original = RoundedArtworkFixture.Create(workspace, preset, branch, "disabled", large, rounded: false);
        var unsupported = await new FakePhotoshopOutputProcessor(workspace).GenerateAsync(request, default);
        unsupported.IsFailure.ShouldBeTrue();
        File.Exists(workspace.ResolveAbsolute(request.ExpectedOutput)).ShouldBeFalse();
        var result = await processor.GenerateAsync(request, default);
        result.IsSuccess.ShouldBeTrue(result.IsFailure ? result.Failure.TechnicalDetail : "");
        (await processor.GenerateAsync(original, default)).IsSuccess.ShouldBeTrue();

        string path = workspace.ResolveAbsolute(request.ExpectedOutput);
        var inspection = new ProductionTiffInspector().InspectForReview(path).Value;
        inspection.Facts.XResolutionDpi.ShouldBe(300);
        var raster = inspection.Raster;
        raster.PixelWidth.ShouldBe(request.Preparation.ProjectedPixelWidth);
        raster.PixelHeight.ShouldBe(request.Preparation.ProjectedPixelHeight);
        using var file = File.OpenRead(path);
        result.Value.ValidatedImageSha256.ShouldBe(Sha256.FromBytes(SHA256.HashData(file)));
        var removed = ReadSample(file, raster, 25, 25);
        removed.ShouldBe([0, 0, 0, 0, 255]);
        ReadSample(file, raster, raster.PixelWidth - 26, 25)[4].ShouldBe((byte)0);
        ReadSample(file, raster, raster.PixelWidth / 2, raster.PixelHeight / 2).ShouldBe(removed);
        using (var unrounded = File.OpenRead(workspace.ResolveAbsolute(original.ExpectedOutput)))
        {
            var unroundedRaster = new ProductionTiffInspector().InspectForReview(unrounded).Value.Raster;
            ReadSample(unrounded, unroundedRaster, 25, 25)[4].ShouldBe((byte)0);
            ReadSample(unrounded, unroundedRaster, raster.PixelWidth - 26, 25)
                .ShouldBe(ReadSample(file, raster, raster.PixelWidth - 26, 25));
        }

        using var source = RoundedArtworkRaster.Open(workspace.ResolveAbsolute(request.ApprovedInput), request.Preparation, default);
        byte[] alpha = RoundedArtworkRaster.Alpha(source);
        var bounds = ArtworkCornerMask.FindBounds(alpha, raster.PixelWidth, raster.PixelHeight, default);
        new ArtworkCornerMask(bounds, request.ArtworkCorners!.Settings).Apply(alpha, raster.PixelWidth, default);
        RoundedTiffReadback.Check(file, request.Preparation, branch, alpha, 0, default).ShouldBeNull();
        if (branch == WhiteUnderbaseBranch.W1_1px)
        {
            // Re-size the same reviewed raster, switch the selected corners and W1, and keep
            // the first TIFF available for comparison. A second mask on its output would
            // leave the original top left cut out.
            var dimensions = PrintDimensions.FromMillimetres(35, 30, SizePreset.Custom);
            var resized = new FitWithinBoundsPreparation(PrintPreparationPlan.For(
                request.Preparation.SourceRevisionId, request.Preparation.SourceSha256, 660, 480, dimensions));
            resized.Resamples.ShouldBeTrue();
            var destination = WorkspaceFileRef.Create(request.WorkingDirectory.RelativePath + "/smaller.tif", WorkspaceArea.Working);
            var next = request with
            {
                Dimensions = dimensions,
                Preparation = resized,
                ArtworkCorners = ArtworkCornerDecision.For(resized, new(true, 5, ArtworkCorners.TopRight)),
                Branch = WhiteUnderbaseBranch.W1_0px,
                OutputFileName = destination.FileName,
                ExpectedOutput = destination,
            };
            (await processor.GenerateAsync(next, default)).IsSuccess.ShouldBeTrue();
            using var smaller = File.OpenRead(workspace.ResolveAbsolute(destination));
            var grid = new ProductionTiffInspector().InspectForReview(smaller).Value.Raster;
            grid.PixelWidth.ShouldBe(resized.ProjectedPixelWidth);
            grid.PixelHeight.ShouldBe(resized.ProjectedPixelHeight);
            ReadSample(smaller, grid, 17, 17)[4].ShouldBe((byte)0);
            ReadSample(smaller, grid, grid.PixelWidth - 18, 17).ShouldBe(removed);
            RoundedTiffReadback.Check(smaller, request.Preparation, branch, alpha, 0, default).ShouldNotBeNull();
            file.Position = 0;
            Sha256.FromBytes(SHA256.HashData(file)).ShouldBe(result.Value.ValidatedImageSha256!.Value);
        }
        if (!large)
        {
            byte[] raw = File.ReadAllBytes(path);
            int offset = SampleOffset(raster, 25, 25);
            using var altered = new MemoryStream(raw);
            raw[offset] = 14;
            RoundedTiffReadback.Check(altered, request.Preparation, branch, alpha, 0, default).ShouldNotBeNull();
            raw[offset] = 0;
            raw[offset + 4] = 241;
            RoundedTiffReadback.Check(altered, request.Preparation, branch, alpha, 0, default).ShouldNotBeNull();
            using var prepared = RoundedArtworkRaster.Open(workspace.ResolveAbsolute(request.ApprovedInput), request.Preparation, default);
            RoundedArtworkRaster.ReplaceAlpha(prepared, alpha);
            RoundedArtworkRaster.Alpha(prepared).ShouldBe(alpha);
        }
        Sha256.FromBytes(SHA256.HashData(File.ReadAllBytes(workspace.ResolveAbsolute(request.ApprovedInput))))
            .ShouldBe(request.Preparation.SourceSha256);
    }

    internal static byte[] ReadSample(Stream stream, ProductionTiffRaster raster, int x, int y)
    {
        stream.Position = SampleOffset(raster, x, y);
        var samples = new byte[5];
        stream.ReadExactly(samples);
        return samples;
    }

    private static int SampleOffset(ProductionTiffRaster raster, int x, int y) => checked(
        (int)raster.StripOffsets[(int)(y / raster.RowsPerStrip)] +
        ((int)(y % raster.RowsPerStrip) * raster.PixelWidth + x) * 5);
}
