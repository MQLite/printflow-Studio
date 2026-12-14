using System.IO;
using PrintFlow.Infrastructure.Adapters.Photoshop;
using PrintFlow.Infrastructure.Prn;
using PrintFlow.Tests.Fixtures;
using PrintFlow.Workflow.Prn;

namespace PrintFlow.Tests.Integration.Persistence;

public sealed class ExternalPrnTiffTests
{
    [Theory]
    [InlineData(360, 2.54, true)]
    [InlineData(360.003, 2.54, true)]
    [InlineData(359.961, 2.582, true)]
    [InlineData(359.960, 2.54, false)]
    [InlineData(360.046, 2.54, false)]
    [InlineData(360, 2.497, false)]
    [InlineData(360, 2.583, false)]
    [InlineData(double.NaN, 2.54, false)]
    [InlineData(360, double.PositiveInfinity, false)]
    public void Confirmed_edges_must_round_to_the_same_pixels_without_resampling(double width, double height, bool accepted)
    {
        using TempWorkspace workspace = new();
        string path = ProductionTiffFixture.Write(workspace.Root, new(PixelWidth: 4252, PixelHeight: 30));
        var item = new ExternalTiffItem(Guid.NewGuid(), path, "", 1, width, height, true);
        byte[] before = File.ReadAllBytes(path);
        using (var copy = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            ExternalPrnTiff.ValidateAndPrepare(copy, item).IsSuccess.ShouldBe(accepted);
        File.ReadAllBytes(path).ShouldBe(before);
    }

    [Theory]
    [InlineData(300)]
    [InlineData(150)]
    public void Confirmed_300_ppi_dimensions_produce_a_valid_job_copy(int sourceDpi)
    {
        using TempWorkspace workspace = new();
        string path = ProductionTiffFixture.Write(workspace.Root, new(PixelWidth: 300, PixelHeight: 30, Dpi: (uint)sourceDpi));
        byte[] before = File.ReadAllBytes(path);
        var item = new ExternalTiffItem(Guid.NewGuid(), path, "", 1, 25.4, 2.54, true);
        using (var copy = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var result = ExternalPrnTiff.ValidateAndPrepare(copy, item);
            result.IsSuccess.ShouldBeTrue(result.ToString());
        }
        new ProductionTiffInspector().Inspect(path).IsSuccess.ShouldBeTrue();
        if (sourceDpi == 300) File.ReadAllBytes(path).ShouldBe(before);
        else File.ReadAllBytes(path)[8..before.Length].ShouldBe(before[8..]);
    }

    [Fact]
    public void Export_rechecks_the_preview_pixel_grid_against_the_captured_copy()
    {
        using TempWorkspace workspace = new();
        string path = ProductionTiffFixture.Write(workspace.Root, new(PixelWidth: 4252, PixelHeight: 30));
        var item = new ExternalTiffItem(Guid.NewGuid(), path, "", 1, 360, 2.54, true) { Canvas = new(4251, 30) };
        using var copy = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        ExternalPrnTiff.ValidateAndPrepare(copy, item).IsFailure.ShouldBeTrue();
    }

    [Theory]
    [InlineData(25.4, "Alpha")]
    [InlineData(50.8, "W1")]
    public void Export_refuses_unsupported_ink_or_canvas_size(double width, string channel)
    {
        using TempWorkspace workspace = new();
        string path = ProductionTiffFixture.Write(workspace.Root, new(PixelWidth: 300, PixelHeight: 30, ChannelName: channel));
        var item = new ExternalTiffItem(Guid.NewGuid(), path, "", 1, width, 2.54, true);
        using var copy = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        ExternalPrnTiff.ValidateAndPrepare(copy, item).IsFailure.ShouldBeTrue();
    }
}
