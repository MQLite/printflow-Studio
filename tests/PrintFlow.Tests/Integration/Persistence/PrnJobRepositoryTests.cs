using Microsoft.Data.Sqlite;
using PrintFlow.Domain.Files;
using PrintFlow.Domain.Results;
using PrintFlow.Domain.Sessions;
using PrintFlow.Infrastructure.Sqlite;
using PrintFlow.Tests.Fixtures;
using PrintFlow.Workflow.Commands;
using PrintFlow.Workflow.Delivery;
using PrintFlow.Workflow.Prn;

namespace PrintFlow.Tests.Integration.Persistence;

[Collection(SqliteCollection.Name)]
public sealed class PrnJobRepositoryTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly PrnPreset Preset = new("samples", 570, 10, "HS 3200 DTF");

    [Fact]
    public async Task Concurrent_edits_and_replayed_submissions_preserve_all_copies_and_only_one_snapshot()
    {
        using SessionServiceHarness h = new();
        var repo = new SqlitePrnJobRepository(h.Database.Factory);
        var member = await Member(h);
        var edits = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => Task.Run(() => repo.AddAsync(member, Ct))));
        foreach (var edit in edits) edit.IsSuccess.ShouldBeTrue(edit.ToString());
        var draft = await Success(repo.GetDraftAsync(Ct));
        draft.Members.Single().Copies.ShouldBe(8);
        Guid request = Guid.NewGuid();
        var results = await Task.WhenAll(Enumerable.Range(0, 4)
            .Select(_ => Task.Run(() => repo.SubmitAsync(request, PrnJobMode.Sample, Preset, draft.Revision, Ct))));
        foreach (var result in results) result.IsSuccess.ShouldBeTrue(result.ToString());
        results.Select(r => r.Value.JobId).Distinct().Count().ShouldBe(1);
        var job = results[0].Value;
        job.DraftRevision.ShouldBe(draft.Revision);
        job.Members.Single().ShouldBe(member with { Copies = 8 });
        (await Success(repo.GetDraftAsync(Ct))).Members.ShouldBeEmpty();

        var next = await Success(repo.AddAsync(member, Ct));
        (await repo.SubmitAsync(Guid.NewGuid(), PrnJobMode.Sample, Preset, draft.Revision, Ct)).IsFailure.ShouldBeTrue();
        (await repo.SubmitAsync(request, PrnJobMode.Sample, Preset, next.Revision, Ct)).IsFailure.ShouldBeTrue();
        (await repo.RemoveAsync(member.Key, member.ReviewId, draft.Revision, Ct)).IsFailure.ShouldBeTrue();
        (await Success(repo.GetDraftAsync(Ct))).Members.Single().ShouldBe(member);
        (await Success(repo.RemoveAsync(member.Key, member.ReviewId, next.Revision, Ct))).Members.ShouldBeEmpty();
        var recovered = (await Success(repo.FindByRequestAsync(request, Ct))).ShouldNotBeNull();
        recovered.Preset.ShouldBe(Preset);
        recovered.Members.Single().Copies.ShouldBe(8);
    }

    [Fact]
    public async Task Failed_header_insert_restores_all_draft_members_and_revision()
    {
        using SessionServiceHarness h = new();
        var repo = new SqlitePrnJobRepository(h.Database.Factory);
        var member = await Member(h);
        var draft = await Success(repo.AddAsync(member, Ct));
        using var db = h.Database.Factory.Open();
        Execute(db, """
            CREATE TRIGGER InjectPrnFailure BEFORE INSERT ON PrnJob
            BEGIN SELECT RAISE(ABORT,'test failure after binding members'); END;
            """);
        Guid request = Guid.NewGuid();
        (await repo.SubmitAsync(request, PrnJobMode.Sample, Preset, draft.Revision, Ct)).IsFailure.ShouldBeTrue();
        (await Success(repo.FindByRequestAsync(request, Ct))).ShouldBeNull();
        var restored = await Success(repo.GetDraftAsync(Ct));
        restored.Revision.ShouldBe(draft.Revision);
        restored.Members.Single().ShouldBe(member);

        Execute(db, "DROP TRIGGER InjectPrnFailure");
        var job = await Success(repo.SubmitAsync(request, PrnJobMode.Sample, Preset, draft.Revision, Ct));
        Should.Throw<SqliteException>(() => Execute(db, "UPDATE PrnMember SET Copies = 2"));
        Should.Throw<SqliteException>(() => Execute(db, "UPDATE PrnJob SET PresetName = 'edited'"));
        (await Success(repo.FindByIdAsync(job.JobId, Ct)))!.Members.Single().ShouldBe(member);
    }

    [Fact]
    public async Task Placement_batches_and_attempt_evidence_survive_restart()
    {
        using SessionServiceHarness h = new();
        var repo = new SqlitePrnJobRepository(h.Database.Factory);
        var member = (await Member(h)) with { Copies = 2 };
        var draft = await Success(repo.AddAsync(member, Ct));
        var job = await Success(repo.SubmitAsync(Guid.NewGuid(), PrnJobMode.ProductionRow, Preset, draft.Revision, Ct));
        var first = new PrnPlacement(member.ReviewId, 1, 0, 0, member.WidthMm, member.HeightMm, 0);
        var second = first with { CopyNumber = 2, XMm = member.WidthMm + Preset.GapMm };
        (await repo.RecordPlacementsAsync(job.JobId, [first, first], Ct)).IsFailure.ShouldBeTrue();
        var before = (await Success(repo.GetProgressAsync(job.JobId, Ct))).ShouldNotBeNull();
        before.Status.ShouldBe(PrnJobStatus.LayoutPending);
        before.Placements.ShouldBeEmpty();
        await Success(repo.RecordPlacementsAsync(job.JobId, [first, second], Ct));
        var failed = new PrnExportAttempt(Guid.NewGuid(), PrnAttemptOutcome.Failed, "failed.partial", null, "disk full");
        var final = new PrnOutputFile("success.prn", 37, Sha256.Parse(new string('B', 64)));
        var exported = new PrnExportAttempt(Guid.NewGuid(), PrnAttemptOutcome.Exported, "success.partial", final, null);
        await Success(repo.RecordAttemptAsync(job.JobId, failed, Ct));
        await Success(repo.RecordAttemptAsync(job.JobId, exported, Ct));
        await Success(repo.RecordAttemptAsync(job.JobId, exported, Ct));
        (await repo.RecordAttemptAsync(job.JobId, exported with { FinalFile = final with { ByteLength = 12 } }, Ct))
            .IsFailure.ShouldBeTrue();
        var reopened = new SqlitePrnJobRepository(h.Database.Factory);
        var saved = (await Success(reopened.GetProgressAsync(job.JobId, Ct))).ShouldNotBeNull();
        saved.Status.ShouldBe(PrnJobStatus.Exported);
        saved.Placements.ShouldBe([first, second]);
        saved.Attempts.ShouldBe([failed, exported]);
    }

    [Fact]
    public void A_standalone_row_does_not_claim_a_sample_draft_revision()
    {
        using SessionServiceHarness h = new();
        using var db = h.Database.Factory.Open();
        Execute(db, """
            INSERT INTO PrnJob(JobId,RequestId,DraftRevision,Mode,PresetName,WidthMm,GapMm)
            VALUES('row-test','request-test',NULL,'ProductionRow','sample',570,10);
            """);
    }

    [Fact]
    public async Task Production_rows_leave_the_open_sample_intact_and_history_is_session_scoped()
    {
        using SessionServiceHarness h = new();
        var jobs = PrnJobServiceTests.NewService(h);
        var flow = h.CreateService(photoshop: new SyntheticProductionTiffProcessor(h.FileWorkspace));
        async Task<PrnJobMember> Approved()
        {
            var item = await PrnJobServiceTests.ApprovedSize(h, flow, await PrnJobServiceTests.StartDesign(h, flow), 12);
            return await Success(jobs.ResolveRowMemberAsync(item.Key, item.ReviewId, Ct));
        }
        var a = await Approved();
        var b = await Approved();
        var first = await Success(jobs.AddAsync(a.Key, a.ReviewId, 1, Ct));
        var next = await Success(jobs.AddAsync(b.Key, b.ReviewId, 2, Ct));
        (await jobs.SetCopiesAsync(a.Key, a.ReviewId, 3, first.Revision, Ct)).IsFailure.ShouldBeTrue();
        var draft = await Success(jobs.SetCopiesAsync(a.Key, a.ReviewId, 3, next.Revision, Ct));
        var rowMember = a with { Copies = 4 };
        Guid request = Guid.NewGuid();
        var row = await Success(jobs.SubmitRowAsync(request, rowMember, Preset, Ct));
        row.DraftRevision.ShouldBeNull();
        (await Success(jobs.SubmitRowAsync(request, rowMember, Preset, Ct))).JobId.ShouldBe(row.JobId);
        (await jobs.SubmitRowAsync(request, rowMember with { Copies = 2 }, Preset, Ct)).IsFailure.ShouldBeTrue();
        (await jobs.SubmitRowAsync(Guid.NewGuid(), b with { WidthMm = 700 }, Preset, Ct)).IsFailure.ShouldBeTrue();
        var unchanged = await Success(jobs.GetDraftAsync(Ct));
        unchanged.Members.ShouldBe(draft.Members);
        unchanged.Revision.ShouldBe(draft.Revision);
        var sample = await Success(jobs.SubmitAsync(Guid.NewGuid(), PrnJobMode.Sample, Preset, draft.Revision, Ct));
        var reopened = PrnJobServiceTests.NewService(h);
        (await Success(reopened.FindHistoryByRequestAsync(request, Ct)))!.Job.JobId.ShouldBe(row.JobId);
        (await Success(reopened.FindHistoryByRequestAsync(Guid.NewGuid(), Ct))).ShouldBeNull();
        (await Success(reopened.ListForSessionAsync(a.Key.SessionId, Ct))).Select(i => i.Job.JobId)
            .ShouldBe([sample.JobId, row.JobId]);
        (await Success(reopened.ListForSessionAsync(b.Key.SessionId, Ct))).Single().Job.JobId.ShouldBe(sample.JobId);
    }

    private static async Task<PrnJobMember> Member(SessionServiceHarness h)
    {
        var service = FinalSaveFixtures.TiffService(h);
        var waiting = await FinalSaveFixtures.TiffAtFinalReviewAsync(h, service, 12);
        var subject = waiting.CurrentArtefact!;
        await Success(service.ExecuteAsync(waiting.Id, new WorkflowCommand.Approve(
            StepKind.PhotoshopOutput, subject.Sha256), "tester", Ct));
        var key = new ArtifactKey(waiting.Id, ArtifactKind.ApprovedPrintTiff, subject.RevisionId.Value);
        var artifact = ApprovedArtifactResolver.Resolve(await FinalSaveFixtures.LoadAsync(h, waiting.Id), key)
            .Artifact.ShouldNotBeNull();
        return new PrnJobMember(key, artifact.ReviewId, artifact.ApprovedSha256, artifact.ApprovedLength, artifact.File,
            artifact.PhysicalWidthMm!.Value, artifact.PhysicalHeightMm!.Value, 1);
    }

    private static void Execute(SqliteConnection db, string sql)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static async Task<T> Success<T>(Task<OperationResult<T>> task)
    {
        var result = await task;
        result.IsSuccess.ShouldBeTrue(result.ToString());
        return result.Value;
    }
}
