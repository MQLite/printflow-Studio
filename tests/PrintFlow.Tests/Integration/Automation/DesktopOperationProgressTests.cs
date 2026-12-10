using PrintFlow.Domain.Results;
using PrintFlow.Infrastructure.Automation;

namespace PrintFlow.Tests.Integration.Automation;

public sealed class DesktopOperationProgressTests
{
    [Fact]
    public async Task Failure_keeps_the_last_action_and_its_sequence_number()
    {
        var progress = new DesktopOperationProgress();
        await progress.TrackAsync<int>("Maintop", "Layout", async () =>
        {
            for (var i = 1; i <= 7; i++)
                await Task.Run(() => DesktopOperationProgress.Step("Place", i.ToString()));
            return OperationResult.Fail<int>(FailureCode.PreconditionNotMet, "Paper size changed");
        });

        var snapshot = progress.Current!;
        snapshot.Status.ShouldBe("Failed");
        snapshot.Detail.ShouldBe("Paper size changed");
        snapshot.Steps.Length.ShouldBe(4);
        snapshot.Steps[^1].Number.ShouldBe(8);
        snapshot.Steps[^1].Argument.ShouldBe("7");
    }

    [Fact]
    public async Task Fresh_RIP_readings_update_one_step_without_displacing_the_prior_action()
    {
        var progress = new DesktopOperationProgress();
        var result = await progress.TrackAsync<int>("Maintop", "Prn", () =>
        {
            DesktopOperationProgress.Step("WaitRip");
            DesktopOperationProgress.Step("RipProgress", "8%", refresh: true);
            DesktopOperationProgress.Step("RipProgress", "50%", refresh: true);
            var live = progress.Current!;
            live.Status.ShouldBe("Running");
            live.Steps.Select(s => s.Key).ShouldBe(["Check", "WaitRip", "RipProgress"]);
            live.Steps[^1].Argument.ShouldBe("50%");
            return Task.FromResult(OperationResult.Ok(1));
        });
        result.Value.ShouldBe(1);
        progress.Current!.Status.ShouldBe("Completed");
    }

    [Fact]
    public async Task Cancellation_ends_the_overlay_and_still_propagates_to_the_caller()
    {
        var progress = new DesktopOperationProgress();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => progress.TrackAsync<int>(
            "Photoshop", "Psd", () => Task.FromCanceled<OperationResult<int>>(new CancellationToken(true))));
        progress.Current!.Status.ShouldBe("Stopped");
    }
}
