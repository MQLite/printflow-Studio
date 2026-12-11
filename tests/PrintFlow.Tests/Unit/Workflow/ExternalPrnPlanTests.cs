using PrintFlow.Workflow.Prn;

namespace PrintFlow.Tests.Unit.Workflow;

public sealed class ExternalPrnPlanTests
{
    [Fact]
    public async Task Workstation_replays_the_confirmed_quarter_turn_and_short_row()
    {
        var item = new ExternalTiffItem(Guid.NewGuid(), "fern.tif", new string('A', 64), 2, 135, 90, true);
        var preset = new PrnPreset("HS 3200 DTF", DriverProfile: "V720x2400 8 Pass");
        var planned = await PrnLayoutPlanner.PlanExternalAsync([item], preset, TiffRotation.QuarterTurn);
        var confirmed = new ExternalTiffLayout([item], preset, TiffRotation.QuarterTurn, planned.Value);
        var request = new ExternalPrnRequest(confirmed, @"D:\output\fern.prn", PrnGenerationMethod.Maintop);
        var job = new PrnJobSnapshot(Guid.NewGuid(), Guid.NewGuid(), PrnJobMode.ExternalTiff, preset, [], null, External: request);
        var replay = await PrnLayoutPlanner.PlanForWorkstationAsync(job);
        replay.IsSuccess.ShouldBeTrue();
        replay.Value.Placements.Select(p => (p.XMm, p.WidthMm, p.RotationDegrees))
            .ShouldBe([(190d, 90d, 90), (290d, 90d, 90)]);
    }
}
