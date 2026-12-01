using PrintFlow.Domain.Files;
using PrintFlow.Domain.Ids;
using PrintFlow.Workflow.Delivery;
using PrintFlow.Workflow.Prn;

namespace PrintFlow.Tests.Unit.Workflow;

public sealed class PrnLayoutTests
{
    private static readonly PrnPreset Preset = new("production");

    [Theory]
    [InlineData(null, 0, 135, 90, 570, new double[] { 0, 145, 290, 435 })]
    [InlineData(2, 0, 135, 90, 280, new double[] { 0, 145 })]
    [InlineData(5, 90, 90, 135, 490, new double[] { 0, 100, 200, 300, 400 })]
    public void Production_row_honours_the_count_then_minimises_height(int? requested, int angle,
        double width, double height, double occupiedWidth, double[] leftEdges)
    {
        var member = Member(135, 90);
        var layout = PrnLayoutPlanner.PlanProductionRow(member, Preset, requested).Value;

        layout.PageWidthMm.ShouldBe(570);
        layout.OccupiedWidthMm.ShouldBe(occupiedWidth);
        layout.HeightMm.ShouldBe(height);
        layout.Placements.ShouldBe(leftEdges.Select((x, index) =>
            new PrnPlacement(member.ReviewId, index + 1, x, 0, width, height, angle)));
    }

    [Fact]
    public void Excess_request_reports_the_larger_capacity_across_both_orientations()
    {
        var result = PrnLayoutPlanner.PlanProductionRow(Member(135, 90), Preset, 6);

        result.Failure.Context["maxCopies"].ShouldBe("5");
    }

    [Fact]
    public void Fifteen_fractional_canvases_fit_exactly_but_any_extra_width_is_rejected()
    {
        var preset = new PrnPreset("custom", 374, 10);
        var layout = PrnLayoutPlanner.PlanProductionRow(Member(15.6, 15.6), preset, 15).Value;

        layout.Placements[^1].XMm.ShouldBe(358.4);
        layout.OccupiedWidthMm.ShouldBe(374);
        double wider = Math.BitIncrement(15.6);
        var refused = PrnLayoutPlanner.PlanProductionRow(Member(wider, wider), preset, 15);
        refused.Failure.Context["maxCopies"].ShouldBe("14");
    }

    [Fact]
    public void Rotates_a_canvas_that_only_fits_sideways()
    {
        var member = Member(600, 80);
        var layout = PrnLayoutPlanner.PlanProductionRow(member, Preset).Value;

        layout.HeightMm.ShouldBe(600);
        layout.Placements.Count.ShouldBe(6);
        layout.Placements[^1].ShouldBe(new PrnPlacement(member.ReviewId, 6, 450, 0, 80, 600, 90));
    }

    [Fact]
    public void Oversize_reports_the_file_and_both_measured_dimensions()
    {
        var result = PrnLayoutPlanner.PlanProductionRow(Member(580, 590), Preset);

        result.Failure.Context["fileName"].ShouldBe("artwork.tif");
        result.Failure.Context["widthMm"].ShouldBe("580");
        result.Failure.Context["heightMm"].ShouldBe("590");
    }

    [Theory]
    [InlineData(25.25, 2, 51)]
    [InlineData(25.255, 1, 25.255)]
    public void Uses_full_precision_and_custom_gap_with_no_outer_margin(double side, int count, double used)
    {
        var layout = PrnLayoutPlanner.PlanProductionRow(Member(side, side), new PrnPreset("narrow", 51, 0.5)).Value;

        layout.OccupiedWidthMm.ShouldBe(used);
        layout.Placements.Count.ShouldBe(count);
        layout.Placements.ShouldAllBe(p => p.RotationDegrees == 0);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Explicit_nonpositive_counts_do_not_select_fill_mode(int requested)
    {
        PrnLayoutPlanner.PlanProductionRow(Member(135, 90), Preset, requested).IsFailure.ShouldBeTrue();
    }

    private static PrnJobMember Member(double width, double height) => new(
        new ArtifactKey(new SessionId(Guid.NewGuid()), ArtifactKind.ApprovedPrintTiff, Guid.NewGuid()),
        new ReviewId(Guid.NewGuid()), Sha256.Parse(new string('A', 64)), 128,
        WorkspaceFileRef.Create("Approved/artwork.tif", WorkspaceArea.Approved), width, height, 1);
}
