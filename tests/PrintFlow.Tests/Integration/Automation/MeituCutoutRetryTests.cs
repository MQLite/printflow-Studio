using PrintFlow.Domain.Attempts;
using PrintFlow.Domain.Files;
using PrintFlow.Domain.Ids;
using PrintFlow.Domain.Results;
using PrintFlow.Domain.Revisions;
using PrintFlow.Domain.Sessions;
using PrintFlow.Domain.Settings;
using PrintFlow.Workflow.Services;

namespace PrintFlow.Tests.Integration.Automation;

public sealed class MeituCutoutRetryTests
{
    [Theory]
    [InlineData("immediate", true)]
    [InlineData("awaiting-selection", true)]
    [InlineData("startup-failed-after-cutout", true)]
    [InlineData("different-revision", false)]
    [InlineData("different-hash", false)]
    [InlineData("broken-chain", false)]
    [InlineData("another-operation", false)]
    [InlineData("other-failure", false)]
    public void Retry_selects_only_a_failed_cutout_on_the_same_chain_and_reviewed_input(string situation, bool eligible)
    {
        var now = DateTimeOffset.UtcNow;
        var sessionId = SessionId.From(Guid.NewGuid());
        var session = new ProcessingSession(sessionId, WorkflowType.PrepareAsset, OutputName.Create("art").Name,
            StepKind.BackgroundRemoval, SessionState.Active, WorkspaceDirRef.Create("Sessions/test"), now, now,
            null, null, null, null, null, null, null);
        var facts = new FileFacts(ImageFormat.Png, 12, Sha256.Parse(new string('A', 64)), 2, 2, 96, 96, ColourMode.Rgb, true);
        var revision = Revision.Create(RevisionId.From(Guid.NewGuid()), sessionId, null, OperationKind.Import,
            WorkspaceFileRef.Create("Sessions/test/Source/art.png", WorkspaceArea.Source), facts, now);
        var id = AttemptId.From(Guid.NewGuid());
        const string adapter = "meitu-xiuxiu-production-v1";
        var cutout = ProcessingAttempt.Start(id, sessionId, StepKind.BackgroundRemoval, revision.Id,
            OperationKind.RemoveBackground, adapter, now) with
        {
            ImageProcessingDetails = new(ImageProcessingMethod.MeituBackgroundRemoval, facts.Sha256),
        };
        cutout = cutout.Fail(FailureEvidence.ForAttempt(FailureEvidence.WithExpectedOutputPath(
            situation == "awaiting-selection"
                ? OperationFailure.Create(FailureCode.PreconditionNotMet, "Select a recognizer",
                    messageKey: "Failure_MeituRecognizerSelectionRequired",
                    context: new Dictionary<string, string> { ["recognizerSelectionRequired"] = "true" })
                : OperationFailure.Create(FailureCode.MeituUnknownState, "Cutout did not start", context:
                new Dictionary<string, string> { ["exported"] = "false", ["phase"] = "Unobserved" }),
            $"D:/test/Sessions/test/Working/{id}/cutout.png"), id), now);
        var retryId = AttemptId.From(Guid.NewGuid());
        var blocked = cutout with
        {
            Id = retryId, RetryOfAttemptId = id, RetrySequence = 1,
            Failure = FailureEvidence.ForAttempt(OperationFailure.Create(FailureCode.MeituUnknownState, "Startup refused",
                context: new Dictionary<string, string> { ["state"] = "Unknown", ["launchedByPrintFlow"] = "false" }), retryId),
        };
        switch (situation)
        {
            case "different-revision": cutout = cutout with { InputRevisionId = RevisionId.From(Guid.NewGuid()) }; break;
            case "different-hash": cutout = cutout with { ImageProcessingDetails = new(ImageProcessingMethod.MeituBackgroundRemoval, Sha256.Parse(new string('B', 64))) }; break;
            case "broken-chain": blocked = blocked with { RetryOfAttemptId = null }; break;
            case "another-operation": blocked = blocked with { Operation = OperationKind.ManualResultImport }; break;
            case "other-failure": blocked = blocked with { Failure = OperationFailure.Create(FailureCode.Timeout, "Timeout") }; break;
        }
        var aggregate = new SessionAggregate(session, null, [], [revision], situation == "immediate" ? [cutout] : [cutout, blocked], [], []);
        var candidate = SessionService.FindFailedCutoutForRetry(aggregate, revision, adapter);
        (candidate is not null).ShouldBe(eligible);
        if (eligible)
        {
            candidate!.WorkingCopy.RelativePath.ShouldBe($"Sessions/test/Working/{id}/PF-Meitu-{id}.png");
            candidate.InputHash.ShouldBe(revision.Sha256);
        }
    }
}
