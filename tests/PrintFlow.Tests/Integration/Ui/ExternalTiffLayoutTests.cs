using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PrintFlow.App.ViewModels;
using PrintFlow.App.Views;
using PrintFlow.Infrastructure.Prn;
using PrintFlow.Tests.Fixtures;
using PrintFlow.Workflow.Prn;

namespace PrintFlow.Tests.Integration.Ui;

public sealed class ExternalTiffLayoutTests
{
    [Fact]
    public async Task Mixed_sizes_fill_space_beside_a_tall_image_regardless_of_import_order()
    {
        var a = new ExternalTiffItem(Guid.NewGuid(), "A3.tif", new string('A', 64), 1, 297, 420, true);
        var b = new ExternalTiffItem(Guid.NewGuid(), "A4.tif", new string('B', 64), 1, 210, 297, true);
        var c = new ExternalTiffItem(Guid.NewGuid(), "A5.tif", new string('C', 64), 1, 148, 210, true);
        var preset = new PrnPreset("HS", 570, 10);
        var first = await PrnLayoutPlanner.PlanExternalAsync([a, b, c], preset, TiffRotation.Automatic);
        foreach (ExternalTiffItem[] order in new[] { new[] { a, c, b }, [b, a, c], [b, c, a], [c, a, b], [c, b, a] })
        {
            var second = await PrnLayoutPlanner.PlanExternalAsync(order, preset, TiffRotation.Automatic);
            second.Value.HeightMm.ShouldBe(first.Value.HeightMm);
            second.Value.Placements.ShouldBe(first.Value.Placements);
            PrnLayoutPlanner.ValidateExternal(new(order, preset, TiffRotation.Automatic, second.Value), default)
                .IsSuccess.ShouldBeTrue();
        }
        // Portrait A3 beside portrait A4 and landscape A5, including final raster rounding.
        first.Value.HeightMm.ShouldBeInRange(455, 455.011);

        // A custom sheet fits below A3 if A5 shifts right to leave room for it.
        var custom = new ExternalTiffItem(Guid.NewGuid(), "custom.tiff", new string('D', 64), 1, 190, 350, true);
        var mixed = await PrnLayoutPlanner.PlanExternalAsync([b, custom, c, a], preset, TiffRotation.Automatic);
        mixed.Value.HeightMm.ShouldBeLessThanOrEqualTo(620.011);
        var reversed = await PrnLayoutPlanner.PlanExternalAsync([a, c, custom, b], preset, TiffRotation.Automatic);
        reversed.Value.Placements.ShouldBe(mixed.Value.Placements);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    public async Task Nonstandard_sizes_stack_copies_beside_larger_canvases_with_rotation_locked(int sets)
    {
        var a = new ExternalTiffItem(Guid.NewGuid(), "large.tif", new string('A', 64), sets, 400, 300, true);
        var b = new ExternalTiffItem(Guid.NewGuid(), "small.tif", new string('B', 64), 2 * sets, 150, 140, true);
        var preset = new PrnPreset("HS", 570, 10);
        var first = await PrnLayoutPlanner.PlanExternalAsync([a, b], preset, TiffRotation.Original);
        var second = await PrnLayoutPlanner.PlanExternalAsync([b, a], preset, TiffRotation.Original);
        double bottom = 310 * sets - 10;
        first.Value.HeightMm.ShouldBeInRange(bottom, bottom + 0.011);
        second.Value.Placements.ShouldBe(first.Value.Placements);
        PrnLayoutPlanner.ValidateExternal(new([b, a], preset, TiffRotation.Original, second.Value), default)
            .IsSuccess.ShouldBeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Automatic_rotation_keeps_mixed_280_mm_edges_in_one_row(bool reverse)
    {
        var a = new ExternalTiffItem(Guid.NewGuid(), "a.tif", new string('A', 64), 1, 280, 390, true);
        var b = new ExternalTiffItem(Guid.NewGuid(), "b.tif", new string('B', 64), 1, 360, 280, true);
        var result = await PrnLayoutPlanner.PlanExternalAsync(reverse ? [b, a] : [a, b],
            new("HS", 570, 10), TiffRotation.Automatic);
        var places = result.Value.Placements;
        places.Select(p => (p.XMm, p.YMm, p.WidthMm)).ShouldBe([(0d, 0d, 280d), (290d, 0d, 280d)]);
        places.Single(p => p.ReviewId.Value == a.Id).RotationDegrees.ShouldBe(0);
        places.Single(p => p.ReviewId.Value == b.Id).RotationDegrees.ShouldBe(90);
    }

    [Theory]
    [InlineData(3307, TiffRotation.Automatic, true)]
    [InlineData(3308, TiffRotation.Automatic, true)]
    [InlineData(3309, TiffRotation.Automatic, false)]
    [InlineData(3307, TiffRotation.Original, false)]
    [InlineData(3307, TiffRotation.QuarterTurn, false)]
    public async Task Mixed_row_respects_actual_pixel_sizes_and_locked_rotation(
        int pixels, TiffRotation rotation, bool fits)
    {
        double edge = pixels * 25.4 / 300;
        var a = new ExternalTiffItem(Guid.NewGuid(), "a.tif", new string('A', 64), 1, edge, 390, true);
        var b = new ExternalTiffItem(Guid.NewGuid(), "b.tif", new string('B', 64), 1, 360, edge, true);
        var result = await PrnLayoutPlanner.PlanExternalAsync([a, b], new("HS", 570, 10), rotation);
        (result.Value.Placements[1].YMm == 0).ShouldBe(fits);
    }

    [Theory]
    [InlineData(280.000027, 289.999)]
    [InlineData(280.07733333333334, 289.922)]
    [InlineData(280, 290)]
    public async Task Slightly_oversized_pair_only_shortens_the_horizontal_gap_at_the_paper_edge(
        double width, double expectedX)
    {
        var a = new ExternalTiffItem(Guid.NewGuid(), "a.tif", new string('A', 64), 1, width, 390, true);
        var b = a with { Id = Guid.NewGuid(), SourcePath = "b.tif" };
        var preset = new PrnPreset("HS", 570, 10);
        var result = await PrnLayoutPlanner.PlanExternalAsync([a, b], preset, TiffRotation.Automatic);
        var layout = result.Value;
        layout.Placements.Select(p => (p.XMm, p.YMm, p.WidthMm)).ShouldBe([(0d, 0d, width), (expectedX, 0d, width)]);
        layout.OccupiedWidthMm.ShouldBeLessThanOrEqualTo(570);
        var confirmed = new ExternalTiffLayout([a, b], preset, TiffRotation.Automatic, layout);
        PrnLayoutPlanner.ValidateExternal(confirmed, default).IsSuccess.ShouldBeTrue();
        var moved = layout.Placements[1] with { XMm = expectedX - 0.001 };
        var changed = layout with { Placements = [layout.Placements[0], moved], OccupiedWidthMm = moved.XMm + width };
        PrnLayoutPlanner.ValidateExternal(confirmed with { Layout = changed }, default).IsFailure.ShouldBeTrue();
    }

    [Fact]
    public async Task Preview_reports_only_the_gap_needed_for_the_current_paper_width()
    {
        using TempWorkspace workspace = new();
        var draft = new FileExternalTiffDraft(Path.Combine(workspace.Root, "draft"));
        var source = ProductionTiffFixture.Write(workspace.Root, new(PixelWidth: 3308, PixelHeight: 30));
        draft.Import([source]).ShouldBeEmpty();
        var item = draft.Read().Single();
        draft.Confirm(item.Id, 2, item.WidthMm!.Value, item.HeightMm!.Value);
        var vm = new ExternalTiffDraftViewModel(draft) { Rotation = TiffRotation.Original };
        await vm.LoadAsync();
        await vm.PreviewCommand.ExecuteAsync(null);
        vm.PageSummary.ShouldContain(9.844667.ToString("0.######", System.Globalization.CultureInfo.CurrentCulture));
        vm.Gap.ShouldBe("10");
        await vm.ConfirmLayoutCommand.ExecuteAsync(null);
        vm.ConfirmedLayout.ShouldNotBeNull().Preset.GapMm.ShouldBe(10);
        vm.PaperWidth = "571";
        await vm.PreviewCommand.ExecuteAsync(null);
        vm.Layout!.ReducedHorizontalGapMm.ShouldBeNull();
        vm.PageSummary.ShouldNotContain(Environment.NewLine);
    }

    [Fact]
    public void Paper_rotates_the_artwork_counterclockwise_with_its_placement() => WpfRendering.OnStaThread(() =>
    {
        var id = Guid.NewGuid();
        // Red left half, blue right half. After a counterclockwise turn blue must be above red.
        var source = BitmapSource.Create(2, 1, 96, 96, PixelFormats.Bgra32, null,
            new byte[] { 0, 0, 255, 255, 255, 0, 0, 255 }, 8);
        var paper = new PrnPreviewCanvas
        {
            Layout = new(10, 10, 20, [new(new(id), 1, 0, 0, 10, 20, 90)]),
            Artwork = new Dictionary<Guid, ImageSource> { [id] = source }
        };
        paper.Measure(new Size(106, 206));
        paper.Arrange(new Rect(0, 0, 106, 206));
        var image = new RenderTargetBitmap(106, 206, 96, 96, PixelFormats.Pbgra32);
        image.Render(paper);
        byte[] pixel = new byte[4];
        image.CopyPixels(new Int32Rect(53, 28, 1, 1), pixel, 4, 0);
        pixel[0].ShouldBeGreaterThan(pixel[2]);
        image.CopyPixels(new Int32Rect(53, 178, 1, 1), pixel, 4, 0);
        pixel[2].ShouldBeGreaterThan(pixel[0]);
    });

    [Fact]
    public async Task Full_and_short_rows_preserve_copies_and_report_both_margins()
    {
        var item = new ExternalTiffItem(Guid.NewGuid(), "fern.tif", new string('A', 64), 6, 135, 90, true);
        var result = await PrnLayoutPlanner.PlanExternalAsync([item], new("HS", 570, 10), TiffRotation.Original);
        var places = result.Value.Placements;
        places.Select(p => p.CopyNumber).ShouldBe([1, 2, 3, 4, 5, 6]);
        places.Select(p => p.XMm).ShouldBe([0d, 145, 290, 435, 145, 290]);
        places[4].YMm.ShouldBe(100);
        (570 - places[5].XMm - places[5].WidthMm).ShouldBe(145);
    }

    [Fact]
    public async Task Editing_inputs_or_parameters_withdraws_the_confirmed_layout_until_reconfirmed()
    {
        using TempWorkspace workspace = new();
        var draft = new FileExternalTiffDraft(Path.Combine(workspace.Root, "draft"));
        string a = ProductionTiffFixture.Write(workspace.Root), b = ProductionTiffFixture.Write(workspace.Root);
        draft.Import([a, b]).ShouldBeEmpty();
        foreach (var item in draft.Read()) draft.Confirm(item.Id, 1, 135, 90);
        var vm = new ExternalTiffDraftViewModel(draft);
        await vm.LoadAsync();
        await vm.PreviewCommand.ExecuteAsync(null);
        vm.Layout!.Placements.Select(p => p.XMm).ShouldBe([145d, 290]);
        await vm.ConfirmLayoutCommand.ExecuteAsync(null);
        vm.ConfirmedLayout.ShouldNotBeNull().Inputs.Select(i => i.Id).ShouldBe(draft.Read().Select(i => i.Id));
        vm.Lines[0].Copies = "2";
        vm.ConfirmedLayout.ShouldBeNull();
        vm.Layout.ShouldBeNull();
        await vm.PreviewCommand.ExecuteAsync(null);
        vm.Layout.ShouldBeNull();
        await vm.ConfirmCommand.ExecuteAsync(vm.Lines[0]);
        vm.Rotation = TiffRotation.QuarterTurn;
        await vm.PreviewCommand.ExecuteAsync(null);
        vm.Layout!.Placements.Count.ShouldBe(3);
        vm.Layout.Placements.All(p => p.RotationDegrees == 90 && p.WidthMm == 90 && p.HeightMm == 135).ShouldBeTrue();
        await vm.ConfirmLayoutCommand.ExecuteAsync(null);
        vm.ConfirmedLayout!.Inputs[0].Copies.ShouldBe(2);
        vm.Gap = "15";
        vm.ConfirmedLayout.ShouldBeNull();
        await vm.ConfirmLayoutCommand.ExecuteAsync(null);
        vm.ConfirmedLayout.ShouldBeNull();
        await vm.PreviewCommand.ExecuteAsync(null);
        await vm.ConfirmLayoutCommand.ExecuteAsync(null);
        vm.ConfirmedLayout!.Preset.GapMm.ShouldBe(15);
        vm.PaperWidth = "0";
        await vm.PreviewCommand.ExecuteAsync(null);
        vm.Layout.ShouldBeNull();
        vm.ConfirmedLayout.ShouldBeNull();
    }

    [Fact]
    public async Task Confirmation_rechecks_the_original_that_produced_the_preview()
    {
        using TempWorkspace workspace = new();
        var draft = new FileExternalTiffDraft(Path.Combine(workspace.Root, "draft"));
        draft.Import([ProductionTiffFixture.Write(workspace.Root)]).ShouldBeEmpty();
        var id = draft.Read().Single().Id;
        draft.Confirm(id, 2, 135, 90);
        var vm = new ExternalTiffDraftViewModel(draft);
        await vm.LoadAsync();
        await vm.PreviewCommand.ExecuteAsync(null);
        vm.Layout.ShouldNotBeNull();
        File.WriteAllText(draft.Read().Single().SourcePath, "different input");
        await vm.ConfirmLayoutCommand.ExecuteAsync(null);
        vm.ConfirmedLayout.ShouldBeNull();
        vm.Layout.ShouldBeNull();
    }

    [Fact]
    public async Task Automatic_rotation_fits_a_wide_input_and_a_locked_original_reports_its_name()
    {
        var item = new ExternalTiffItem(Guid.NewGuid(), "wide.tif", new string('B', 64), 1, 600, 135, true);
        var preset = new PrnPreset("HS", 570, 10);
        var refused = await PrnLayoutPlanner.PlanExternalAsync([item], preset, TiffRotation.Original);
        refused.Failure.Context["fileName"].ShouldBe("wide.tif");
        var result = await PrnLayoutPlanner.PlanExternalAsync([item], preset, TiffRotation.Automatic);
        var p = result.Value.Placements.Single();
        p.RotationDegrees.ShouldBe(90);
        p.WidthMm.ShouldBe(135);
        p.HeightMm.ShouldBe(600);
    }
}
