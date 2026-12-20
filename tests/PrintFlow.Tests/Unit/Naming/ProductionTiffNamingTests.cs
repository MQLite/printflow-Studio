using PrintFlow.Domain.Files;
using PrintFlow.Domain.Outputs;

namespace PrintFlow.Tests.Unit.Naming;

public sealed class ProductionTiffNamingTests
{
    [Theory]
    [InlineData(420, "Job_420mm_CMYK_W.tif")]
    [InlineData(297, "Job_297mm_CMYK_W.tif")]
    [InlineData(280.49, "Job_280mm_CMYK_W.tif")]
    [InlineData(280.5, "Job_281mm_CMYK_W.tif")]
    public void Custom_sizes_keep_the_confirmed_target_width(
        double confirmedTargetWidthMm, string expected)
    {
        OutputFileNaming.BuildProposedFileName(
                NamingArtifactKind.ProductionTiff,
                OutputName.Parse("Job"),
                NamingPatternSet.DesignDefault,
                confirmedTargetWidthMm)
            .Value.ShouldBe(expected);
    }

    [Theory]
    [InlineData(SizePreset.A3Portrait, "A3P")]
    [InlineData(SizePreset.A3Landscape, "A3L")]
    [InlineData(SizePreset.A4, "A4")]
    [InlineData(SizePreset.A5, "A5")]
    public void Named_sizes_are_distinct_even_at_the_same_rounded_width(SizePreset preset, string label)
    {
        OutputFileNaming.BuildProposedFileName(
                NamingArtifactKind.ProductionTiff, OutputName.Parse("Job"),
                NamingPatternSet.DesignDefault, 280, preset)
            .Value.ShouldBe($"Job_{label}_280mm_CMYK_W.tif");
    }
}
