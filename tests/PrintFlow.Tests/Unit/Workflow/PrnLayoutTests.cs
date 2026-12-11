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
    [InlineData(2, 0, 135, 90, 425, new double[] { 145, 290 })]
    [InlineData(5, 90, 90, 135, 530, new double[] { 40, 140, 240, 340, 440 })]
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
        PrnLayoutValidator.Validate([member with { Copies = leftEdges.Length }], Preset, layout).IsSuccess.ShouldBeTrue();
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
        layout.Placements[^1].ShouldBe(new PrnPlacement(member.ReviewId, 6, 470, 0, 80, 600, 90));
        PrnLayoutValidator.Validate([member with { Copies = 6 }], Preset, layout).IsSuccess.ShouldBeTrue();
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
    [InlineData(25.255, 1, 38.1275)]
    public void Uses_full_precision_and_custom_gap_when_centering(double side, int count, double used)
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

    [Theory]
    [InlineData(570, 0)]
    [InlineData(590, 10)]
    public async Task Sample_centers_nested_canvases_as_one_group(double pageWidth, double margin)
    {
        var a = SampleMember(1, 320, 140);
        var b = SampleMember(2, 70, 240);
        var c = SampleMember(3, 240, 60);
        var preset = Preset with { WidthMm = pageWidth };
        var result = await PrnLayoutPlanner.PlanSampleAsync([c, b, a], preset);
        var layout = result.Value;

        layout.PageWidthMm.ShouldBe(pageWidth);
        layout.OccupiedWidthMm.ShouldBe(570 + margin);
        layout.HeightMm.ShouldBe(140);
        layout.Placements.ShouldContain(new PrnPlacement(a.ReviewId, 1, margin, 0, 320, 140, 0));
        layout.Placements.ShouldContain(new PrnPlacement(b.ReviewId, 1, 330 + margin, 0, 240, 70, 90));
        layout.Placements.ShouldContain(new PrnPlacement(c.ReviewId, 1, 330 + margin, 80, 240, 60, 0));
        layout.Placements.Count.ShouldBe(3);
        PrnLayoutValidator.Validate([b, a, c], preset, layout).IsSuccess.ShouldBeTrue();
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
        PrnLayoutValidator.Validate(members, Preset, replay).IsSuccess.ShouldBeTrue();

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

    [Theory]
    [InlineData(290, true)]
    [InlineData(260, false)]
    [InlineData(289.99, false)]
    [InlineData(290.01, false)]
    public void Transparent_borders_count_towards_spacing_and_page_edges(double x, bool valid)
    {
        var a = Member(280, 120);
        var b = Member(280, 80);
        var layout = new PrnLayout(570, x + 280, 120, [
            new(a.ReviewId, 1, 0, 0, 280, 120, 0), new(b.ReviewId, 1, x, 0, 280, 80, 0)]);
        PrnLayoutValidator.Validate([b, a], Preset, layout).IsSuccess.ShouldBe(valid);
    }

    [Fact]
    public void Independent_validation_checks_identity_original_canvas_angle_page_and_vertical_separation()
    {
        var a = Member(100, 60) with { Copies = 2 };
        var b = Member(100, 60);
        var first = new PrnPlacement(a.ReviewId, 1, 0, 0, 100, 60, 0);
        var second = new PrnPlacement(a.ReviewId, 2, 0, 70, 60, 100, 90);
        var third = first with { ReviewId = b.ReviewId, XMm = 110 };
        var layout = new PrnLayout(570, 210, 170, [third, second, first]);
        bool Valid(PrnLayout candidate) => PrnLayoutValidator.Validate([a, b], Preset, candidate).IsSuccess;

        Valid(layout).ShouldBeTrue();
        Valid(layout with { Placements = [first, second] }).ShouldBeFalse();
        Valid(layout with { PageWidthMm = 571 }).ShouldBeFalse();
        Valid(layout with { HeightMm = 169.99 }).ShouldBeFalse();
        foreach (var bad in new[] { second with { ReviewId = b.ReviewId }, second with { CopyNumber = 1 },
            second with { WidthMm = 59.99999 }, second with { RotationDegrees = 180 }, second with { YMm = 69.99 },
            second with { XMm = -0.01 }, second with { YMm = double.NaN } })
            Valid(layout with { Placements = [first, bad, third] }).ShouldBeFalse();
    }

    [Theory]
    [InlineData(PrnJobMode.Sample)]
    [InlineData(PrnJobMode.ProductionRow)]
    public async Task Workstation_plan_preserves_every_fractional_pitch_and_rounds_page_up_to_whole_raster_rows(PrnJobMode mode)
    {
        var a = Member(134.95866666666667, 90.00066666666667) with { Copies = 4 };
        var job = new PrnJobSnapshot(Guid.NewGuid(), Guid.NewGuid(), mode, Preset, [a], 1);
        var layout = (await PrnLayoutPlanner.PlanForWorkstationAsync(job)).Value;
        layout.Placements.Select(p => p.XMm).ShouldBe(new[] { 0.082, 145.041, 290.000, 434.959 });
        layout.HeightMm.ShouldBe(90.0113); // The saved height is just above 8504 exact raster rows.
        PrnLayoutValidator.Validate([a], Preset, layout).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task Overlength_reports_the_page_required_after_raster_rounding()
    {
        var member = Member(20, 134217.7276);
        var job = new PrnJobSnapshot(Guid.NewGuid(), Guid.NewGuid(), PrnJobMode.Sample, Preset, [member], 1);
        var result = await PrnLayoutPlanner.PlanForWorkstationAsync(job);
        result.Failure.Context["requiredLengthMm"].ShouldBe("134217.7381");
    }

    [Theory]
    [InlineData(PrnJobMode.Sample)]
    [InlineData(PrnJobMode.ProductionRow)]
    public async Task Previously_submitted_jobs_replay_their_left_aligned_layout(PrnJobMode mode)
    {
        var member = Member(135, 90) with { Copies = 2 };
        var job = new PrnJobSnapshot(Guid.NewGuid(), Guid.NewGuid(), mode, Preset, [member], 1, CenterRows: false);
        var layout = (await PrnLayoutPlanner.PlanForWorkstationAsync(job)).Value;
        layout.Placements.Select(p => p.XMm).ShouldBe(new[] { 0d, 145d });
    }

    [Fact]
    public async Task Grid_rounding_changes_row_capacity_and_moves_the_extra_sample_to_a_new_row()
    {
        var a = Member(100.0004, 100.0004) with { Copies = 3 };
        var job = new PrnJobSnapshot(Guid.NewGuid(), Guid.NewGuid(), PrnJobMode.ProductionRow,
            new PrnPreset("custom", 320.0012), [a], 1);
        PrnLayoutPlanner.PlanProductionRow(a, job.Preset, 3).IsSuccess.ShouldBeTrue();
        (await PrnLayoutPlanner.PlanForWorkstationAsync(job)).Failure.Context["maxCopies"].ShouldBe("2");
        var sample = (await PrnLayoutPlanner.PlanForWorkstationAsync(job with { Mode = PrnJobMode.Sample })).Value;
        sample.Placements[^1].YMm.ShouldBe(110.001);
        sample.Placements.Select(p => p.XMm).ShouldBe(new[] { 55.000, 165.001, 110.000 });
    }

    [Theory]
    [InlineData(0, 290)]
    [InlineData(12.5, 291.25)]
    public async Task Workstation_respects_the_larger_of_the_preset_and_minimum_clearance(double gap, double secondX)
    {
        var a = Member(100, 100) with { Copies = 2 };
        var job = new PrnJobSnapshot(Guid.NewGuid(), Guid.NewGuid(), PrnJobMode.ProductionRow, Preset with { GapMm = gap }, [a], 1);
        var layout = (await PrnLayoutPlanner.PlanForWorkstationAsync(job)).Value;
        layout.Placements[1].XMm.ShouldBe(secondX);
        var close = layout.Placements[1] with { XMm = secondX - 0.01 };
        PrnLayoutValidator.Validate([a], job.Preset, layout with {
            OccupiedWidthMm = secondX + 100 - 0.01, Placements = [layout.Placements[0], close]
        }).IsFailure.ShouldBeTrue();
    }

    [Theory]
    [InlineData(PrnJobMode.Sample)]
    [InlineData(PrnJobMode.ProductionRow)]
    public async Task Rotated_plan_fits_after_rounding_the_writable_bottom_anchor(PrnJobMode mode)
    {
        var member = Member(600.0855, 80);
        var job = new PrnJobSnapshot(Guid.NewGuid(), Guid.NewGuid(), mode, Preset, [member], 1);
        var layout = (await PrnLayoutPlanner.PlanForWorkstationAsync(job)).Value;
        layout.Placements.Single().YMm.ShouldBe(0.0005);
        layout.HeightMm.ShouldBe(600.0962);
        PrnLayoutValidator.ValidateWorkstationPlan([member], Preset, layout with {
            Placements = [layout.Placements.Single() with { YMm = 0 }]
        }).IsFailure.ShouldBeTrue();
    }

    [Fact]
    public void Independent_overlength_reports_the_required_canvas_length_even_on_a_short_page()
    {
        var a = Member(20, 134217.7276);
        var layout = new PrnLayout(570, 20, 100, [new(a.ReviewId, 1, 0, 0, 20, a.HeightMm, 0)]);
        PrnLayoutValidator.Validate([a], Preset, layout).Failure.Context["requiredLengthMm"].ShouldBe("134217.7381");
    }

    [Fact]
    public void Last_complete_driver_raster_row_fits_and_a_taller_paper_setting_is_rejected()
    {
        var a = Member(1, 134217.7275);
        var layout = new PrnLayout(570, 1, 134217.7279, [new(a.ReviewId, 1, 0, 0, 1, a.HeightMm, 0)]);
        PrnLayoutValidator.ValidateWorkstationPlan([a], Preset, layout).IsSuccess.ShouldBeTrue();
        PrnLayoutValidator.ValidateWorkstationPlan([a], Preset, layout with { HeightMm = 134217.728 })
            .Failure.Context["requiredLengthMm"].ShouldBe("134217.7275");
    }

    [Fact]
    public void Readback_requires_a_full_last_raster_row_and_the_requested_page_height()
    {
        var a = Member(1, 1);
        MainTopObjectReadback[] objects = [new(a.ReviewId, 1, 1, 0, 1, 1, 0, ExactY: true)];
        PrnLayoutValidator.ValidateReadback([a], Preset, 1, 570, 1, objects).IsFailure.ShouldBeTrue();
        PrnLayoutValidator.ValidateReadback([a], Preset, 1.0055, 570, 1.0055, objects).IsSuccess.ShouldBeTrue();
        PrnLayoutValidator.ValidateReadback([a], Preset, 1.0055, 570, 2, objects).IsFailure.ShouldBeTrue();
    }

    [Fact]
    public void Displayed_coordinates_on_a_critical_edge_require_independent_exact_position_evidence()
    {
        var a = Member(280, 120);
        var b = Member(280, 80);
        var first = new MainTopObjectReadback(a.ReviewId, 1, 0, 0, 280, 120, 0, ExactX: true, ExactY: true);
        var second = new MainTopObjectReadback(b.ReviewId, 1, 290, 0, 280, 80, 0, ExactX: true, ExactY: true);
        bool Valid(MainTopObjectReadback p, MainTopObjectReadback q) =>
            PrnLayoutValidator.ValidateReadback([a, b], Preset, 121, 570, 121, [p, q]).IsSuccess;
        Valid(first, second).ShouldBeTrue();
        Valid(first with { ExactX = false }, second).ShouldBeFalse();
        Valid(first, second with { ExactX = false }).ShouldBeFalse();
    }

    [Theory]
    [InlineData(149.9953, 70.9393, 69.9346, true)]
    [InlineData(140, 70.9393, 69.9346, false)]
    [InlineData(149.9953, 69.9, 69.9346, false)]
    [InlineData(149.9953, 70.9393, 69.934, false)]
    public void MainTop_panel_readback_checks_rotated_anchor_and_uses_approved_full_size(
        double x, double y, double panelWidth, bool valid)
    {
        var a = Member(134.95866666666667, 90.00066666666667);
        var b = Member(69.93466666666667, 59.944);
        PrnLayoutValidator.ValidateReadback([a, b], Preset, 90.0113, 570, 90.0113, [
            new(a.ReviewId, 1, 0, 0, 134.9586, 90.0006, 0, ExactX: true, ExactY: true),
            new(b.ReviewId, 1, x, y, panelWidth, 59.944, 90)]).IsSuccess.ShouldBe(valid);
    }

    private static PrnJobMember Member(double width, double height) => new(
        new ArtifactKey(new SessionId(Guid.NewGuid()), ArtifactKind.ApprovedPrintTiff, Guid.NewGuid()),
        new ReviewId(Guid.NewGuid()), Sha256.Parse(new string('A', 64)), 128,
        WorkspaceFileRef.Create("Approved/artwork.tif", WorkspaceArea.Approved), width, height, 1);
}
