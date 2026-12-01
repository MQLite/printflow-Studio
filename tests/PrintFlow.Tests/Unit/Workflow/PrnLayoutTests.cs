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

    [Fact]
    public async Task Sample_rotates_and_stacks_two_canvases_beside_the_largest()
    {
        var a = SampleMember(1, 320, 140);
        var b = SampleMember(2, 70, 240);
        var c = SampleMember(3, 240, 60);
        var result = await PrnLayoutPlanner.PlanSampleAsync([c, b, a], Preset);
        var layout = result.Value;

        layout.PageWidthMm.ShouldBe(570);
        layout.OccupiedWidthMm.ShouldBe(570);
        layout.HeightMm.ShouldBe(140);
        layout.Placements.ShouldContain(new PrnPlacement(a.ReviewId, 1, 0, 0, 320, 140, 0));
        layout.Placements.ShouldContain(new PrnPlacement(b.ReviewId, 1, 330, 0, 240, 70, 90));
        layout.Placements.ShouldContain(new PrnPlacement(c.ReviewId, 1, 330, 80, 240, 60, 0));
        layout.Placements.Count.ShouldBe(3);
    }

    [Fact]
    public async Task Sample_can_turn_individual_copies_of_the_same_canvas()
    {
        var member = Member(60, 40) with { Copies = 3 };
        var layout = (await PrnLayoutPlanner.PlanSampleAsync([member], new PrnPreset("custom", 100, 0))).Value;

        layout.HeightMm.ShouldBe(80);
        layout.Placements.ShouldBe(new[]
        {
            new PrnPlacement(member.ReviewId, 1, 0, 0, 60, 40, 0),
            new PrnPlacement(member.ReviewId, 2, 60, 0, 40, 60, 90),
            new PrnPlacement(member.ReviewId, 3, 0, 40, 60, 40, 0)
        });
    }

    // Each case has a different shortest complete layout: rows, area, longest edge, then height.
    [Theory]
    [InlineData(70, new int[] { 44, 34, 9, 33, 26, 22, 19, 35 })]
    [InlineData(41, new int[] { 12, 19, 30, 13, 43, 12, 29, 28 })]
    [InlineData(56, new int[] { 36, 27, 21, 17, 28, 26, 30, 24 })]
    [InlineData(37, new int[] { 26, 21, 27, 11, 10, 33, 38, 10 })]
    public async Task Sample_selects_the_lowest_complete_layout(int expectedHeight, int[] dimensions)
    {
        var members = dimensions.Chunk(2).Select((d, i) => SampleMember(i + 1, d[0], d[1])).ToArray();
        var layout = (await PrnLayoutPlanner.PlanSampleAsync(members, new PrnPreset("custom", 57, 1))).Value;

        layout.HeightMm.ShouldBe(expectedHeight);
        layout.Placements.Select(p => p.ReviewId).OrderBy(r => r.Value).ShouldBe(members.Select(m => m.ReviewId));
    }

    [Fact]
    public async Task Sample_is_repeatable_across_input_orders_and_keeps_every_copy_and_gap()
    {
        var members = new[] { Member(100, 80) with { Copies = 3 }, Member(100, 80) with { Copies = 4 },
            Member(140, 110) with { Copies = 2 }, Member(600, 75) };
        var layout = (await PrnLayoutPlanner.PlanSampleAsync(members, Preset)).Value;
        var replay = (await PrnLayoutPlanner.PlanSampleAsync(members.Reverse().ToArray(), Preset)).Value;
        replay.Placements.ShouldBe(layout.Placements);

        foreach (var member in members)
        {
            var copies = layout.Placements.Where(p => p.ReviewId == member.ReviewId).OrderBy(p => p.CopyNumber).ToArray();
            copies.Select(p => p.CopyNumber).ShouldBe(Enumerable.Range(1, member.Copies));
            foreach (var copy in copies)
            {
                (copy.RotationDegrees, copy.WidthMm, copy.HeightMm).ShouldBeOneOf(
                    (0, member.WidthMm, member.HeightMm), (90, member.HeightMm, member.WidthMm));
            }
        }
        layout.Placements.Count.ShouldBe(10);
        layout.HeightMm.ShouldBe(layout.Placements.Max(p => p.YMm + p.HeightMm));
        foreach (var (p, i) in layout.Placements.Select((p, i) => (p, i)))
        {
            p.XMm.ShouldBeGreaterThanOrEqualTo(0);
            p.YMm.ShouldBeGreaterThanOrEqualTo(0);
            (p.XMm + p.WidthMm).ShouldBeLessThanOrEqualTo(Preset.WidthMm);
            foreach (var q in layout.Placements.Skip(i + 1))
                (p.XMm + p.WidthMm + 10 <= q.XMm || q.XMm + q.WidthMm + 10 <= p.XMm ||
                 p.YMm + p.HeightMm + 10 <= q.YMm || q.YMm + q.HeightMm + 10 <= p.YMm).ShouldBeTrue();
        }
    }

    [Theory]
    [InlineData(25.25, 25.25, 0)]
    [InlineData(25.255, 51.01, 25.755)]
    public async Task Sample_respects_fractional_canvas_edges(double side, double height, double secondTop)
    {
        var member = Member(side, side) with { Copies = 2 };
        var layout = (await PrnLayoutPlanner.PlanSampleAsync([member], new PrnPreset("custom", 51, 0.5))).Value;
        layout.HeightMm.ShouldBe(height);
        layout.Placements[1].YMm.ShouldBe(secondTop);
    }

    [Fact]
    public async Task Sample_rejects_the_whole_request_when_a_member_cannot_fit()
    {
        var result = await PrnLayoutPlanner.PlanSampleAsync([Member(30, 40), Member(570.01, 580)], Preset);
        result.Failure.Context["fileName"].ShouldBe("artwork.tif");
        result.Failure.Context["widthMm"].ShouldBe("570.01");
        result.Failure.Context["heightMm"].ShouldBe("580");
    }

    [Fact]
    public async Task Large_sample_calculation_can_be_cancelled()
    {
        using var cancellation = new CancellationTokenSource();
        var planning = PrnLayoutPlanner.PlanSampleAsync([Member(100, 80) with { Copies = 1_000_000 }],
            Preset, cancellation.Token);
        cancellation.CancelAfter(TimeSpan.FromMilliseconds(20));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => planning.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    private static PrnJobMember SampleMember(int id, double width, double height) =>
        Member(width, height) with { ReviewId = new ReviewId(new Guid(id, 0, 0, new byte[8])) };

    private static PrnJobMember Member(double width, double height) => new(
        new ArtifactKey(new SessionId(Guid.NewGuid()), ArtifactKind.ApprovedPrintTiff, Guid.NewGuid()),
        new ReviewId(Guid.NewGuid()), Sha256.Parse(new string('A', 64)), 128,
        WorkspaceFileRef.Create("Approved/artwork.tif", WorkspaceArea.Approved), width, height, 1);
}
