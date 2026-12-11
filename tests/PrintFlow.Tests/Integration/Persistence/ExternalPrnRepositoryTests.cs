using System.IO;
using Microsoft.Data.Sqlite;
using PrintFlow.Domain.Results;
using PrintFlow.Infrastructure.Sqlite;
using PrintFlow.Tests.Fixtures;
using PrintFlow.Workflow.Prn;

namespace PrintFlow.Tests.Integration.Persistence;

[Collection(SqliteCollection.Name)]
public sealed class ExternalPrnRepositoryTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    [Fact]
    public async Task Restart_reads_exact_external_inputs_positions_and_target_without_review_or_session_records()
    {
        using TempDatabase database = new();
        var repository = new SqlitePrnJobRepository(database.Factory);
        var request = await Request();
        Guid jobId = Guid.NewGuid(), requestId = Guid.NewGuid();
        var saved = await Success(repository.SaveExternalAsync(jobId, requestId, request, Ct));
        saved.Mode.ShouldBe(PrnJobMode.ExternalTiff);
        saved.DraftRevision.ShouldBeNull();
        saved.Members.ShouldBeEmpty();
        (await Success(repository.GetDraftAsync(Ct))).Revision.ShouldBe(0);

        var reopened = new SqlitePrnJobRepository(database.Factory);
        var byRequest = (await Success(reopened.FindByRequestAsync(requestId, Ct)))!;
        var byId = (await Success(reopened.FindByIdAsync(jobId, Ct)))!;
        var history = (await Success(reopened.FindHistoryByRequestAsync(requestId, Ct)))!;
        var listed = (await Success(reopened.ListExternalAsync(Ct))).Single();
        foreach (var snapshot in new[] { byRequest, byId, history.Job, listed.Job })
        {
            snapshot.RequestId.ShouldBe(requestId);
            snapshot.JobId.ShouldBe(jobId);
            snapshot.Preset.ShouldBe(request.Confirmed.Preset);
            var external = snapshot.External.ShouldNotBeNull();
            external.TargetPath.ShouldBe(request.TargetPath);
            external.Method.ShouldBe(request.Method);
            foreach (var pair in request.Files!)
                external.Files![pair.Key].ShouldBe(pair.Value);
            external.Confirmed.Inputs.ShouldBe(request.Confirmed.Inputs);
            external.Confirmed.Rotation.ShouldBe(request.Confirmed.Rotation);
            external.Confirmed.Layout.Placements.ShouldBe(request.Confirmed.Layout.Placements);
            external.Confirmed.Layout.HeightMm.ShouldBe(request.Confirmed.Layout.HeightMm);
            external.Confirmed.Layout.OccupiedWidthMm.ShouldBe(request.Confirmed.Layout.OccupiedWidthMm);
        }
        history.TargetPath.ShouldBe(request.TargetPath);
        listed.TargetPath.ShouldBe(request.TargetPath);
        foreach (var progress in new[] { history.Progress, listed.Progress, (await Success(reopened.GetProgressAsync(jobId, Ct)))! })
        {
            progress.Status.ShouldBe(PrnJobStatus.LayoutRecorded);
            progress.Placements.ShouldBe(request.Confirmed.Layout.Placements);
            progress.Attempts.ShouldBeEmpty();
        }
        var failed = new PrnExportAttempt(Guid.NewGuid(), PrnAttemptOutcome.Failed, "stage.partial", null, "disk full");
        await Success(reopened.RecordAttemptAsync(jobId, failed, Ct));
        var attempted = (await Success(repository.ListExternalAsync(Ct))).Single();
        attempted.Progress.Attempts.ShouldBe([failed]);
        attempted.Progress.Placements.ShouldBe(request.Confirmed.Layout.Placements);
        attempted.TargetPath.ShouldBe(request.TargetPath);
        using var db = database.OpenRaw();
        using var sql = db.CreateCommand();
        sql.CommandText = """
            SELECT (SELECT COUNT(*) FROM ProcessingSession) + (SELECT COUNT(*) FROM ReviewDecision)
                 + (SELECT COUNT(*) FROM PrnMember) + (SELECT COUNT(*) FROM pragma_foreign_key_check);
            """;
        sql.ExecuteScalar().ShouldBe(0L);
        sql.CommandText = "UPDATE PrnJob SET ExternalRequest=NULL";
        Should.Throw<SqliteException>(() => sql.ExecuteNonQuery());
    }

    [Fact]
    public async Task Incomplete_input_evidence_is_rejected_before_a_job_is_created()
    {
        using TempDatabase database = new();
        var repository = new SqlitePrnJobRepository(database.Factory);
        var request = await Request();
        Guid jobId = Guid.NewGuid(), key = Guid.NewGuid();
        foreach (var invalid in new[] {
            request with { Files = null },
            request with { Files = request.Files!.Take(1).ToDictionary() },
            request with { Files = request.Files!.ToDictionary(p => p.Key, p => p.Value with { Sha256 = "corrupt" }) } })
            (await repository.SaveExternalAsync(jobId, key, invalid, Ct)).IsFailure.ShouldBeTrue();
        (await Success(repository.FindByRequestAsync(key, Ct))).ShouldBeNull();
        (await Success(repository.SaveExternalAsync(jobId, key, request, Ct))).JobId.ShouldBe(jobId);
    }

    [Fact]
    public async Task Replays_preserve_the_original_job_and_decline_changes_to_the_confirmed_request()
    {
        using TempDatabase database = new();
        var repository = new SqlitePrnJobRepository(database.Factory);
        var request = await Request();
        Guid originalId = Guid.NewGuid(), key = Guid.NewGuid();
        await Success(repository.SaveExternalAsync(originalId, key, request, Ct));
        var replay = request with { Confirmed = request.Confirmed with { Inputs = request.Confirmed.Inputs.ToArray() } };
        (await Success(repository.SaveExternalAsync(Guid.NewGuid(), key, replay, Ct))).JobId.ShouldBe(originalId);
        var changedLayout = request.Confirmed.Layout with { Placements = request.Confirmed.Layout.Placements.Reverse().ToArray() };
        foreach (var changed in new[] {
            request with { Confirmed = request.Confirmed with { Layout = changedLayout } },
            request with { TargetPath = request.TargetPath + ".other.prn" },
            request with { Files = request.Files!.ToDictionary(e => e.Key, e => e.Value with { ByteLength = 40 }) },
            request with { Method = PrnGenerationMethod.OpenSource } })
            (await repository.SaveExternalAsync(Guid.NewGuid(), key, changed, Ct)).IsFailure.ShouldBeTrue();
        (await repository.SubmitAsync(key, PrnJobMode.ExternalTiff, request.Confirmed.Preset, 0, Ct)).IsFailure.ShouldBeTrue();
        (await Success(repository.ListExternalAsync(Ct))).Count.ShouldBe(1);
    }

    private static async Task<ExternalPrnRequest> Request()
    {
        var dir = Path.GetTempPath();
        ExternalTiffItem[] inputs = [
            new(Guid.NewGuid(), Path.Combine(dir, "one.tif"), new string('A', 64), 2, 35.75, 22.3, true),
            new(Guid.NewGuid(), Path.Combine(dir, "two.tif"), new string('B', 64), 1, 84.125, 53.5, true)
        ];
        var preset = new PrnPreset("HS 3200 DTF", 570, 12, "V720x2400 8 Pass");
        var rotation = TiffRotation.QuarterTurn;
        var layout = await Success(PrnLayoutPlanner.PlanExternalAsync(inputs, preset, rotation, Ct));
        return new(new(inputs, preset, rotation, layout), Path.Combine(dir, "two artworks.prn"), PrnGenerationMethod.Maintop,
            inputs.ToDictionary(i => i.Id, i => new ExternalPrnFile(1024, i.Sha256)));
    }

    private static async Task<T> Success<T>(Task<OperationResult<T>> task)
    {
        var result = await task;
        result.IsSuccess.ShouldBeTrue(result.ToString());
        return result.Value;
    }
}
