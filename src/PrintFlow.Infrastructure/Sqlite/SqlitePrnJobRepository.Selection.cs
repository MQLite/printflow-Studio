using Dapper;
using PrintFlow.Domain.Ids;
using PrintFlow.Domain.Results;
using PrintFlow.Workflow.Delivery;
using PrintFlow.Workflow.Prn;

namespace PrintFlow.Infrastructure.Sqlite;

public sealed partial class SqlitePrnJobRepository
{
    public Task<OperationResult<PrnDraft>> SetCopiesAsync(ArtifactKey key, ReviewId reviewId, int copies,
        long expectedDraftRevision, CancellationToken ct) => Run<PrnDraft>(true, ct, (db, tx) =>
    {
        if (copies < 1 || key.Kind != ArtifactKind.ApprovedPrintTiff || expectedDraftRevision != DraftRevision(db, tx))
            return Refuse<PrnDraft>("Reload the draft and choose a positive quantity.");
        int changed = db.Execute("""
            UPDATE PrnMember SET Copies=@copies
            WHERE JobId IS NULL AND ReviewId=@review AND SessionId=@session AND PrintOutputId=@output
            """, new { copies, review = reviewId.ToString(), session = key.SessionId.ToString(), output = key.ArtifactId.ToString("D") }, tx);
        if (changed != 1) return Refuse<PrnDraft>("The reviewed input is no longer in the sample draft.");
        AdvanceDraft(db, tx);
        return ReadDraft(db, tx);
    });

    public Task<OperationResult<PrnJobSnapshot>> SubmitRowAsync(Guid requestId, PrnJobMember member, PrnPreset preset,
        CancellationToken ct) => Run<PrnJobSnapshot>(true, ct, (db, tx) =>
    {
        if (ReadRequest(db, tx, requestId) is { } previous)
            return previous.DraftRevision is null && previous.Mode == PrnJobMode.ProductionRow && previous.Preset == preset &&
                previous.Members.Count == 1 && previous.Members[0] == member ? previous :
                Refuse<PrnJobSnapshot>("Request ID already belongs to a different PRN submission.");
        if (requestId == Guid.Empty || string.IsNullOrWhiteSpace(preset.Name) || !Positive(preset.WidthMm) ||
            !double.IsFinite(preset.GapMm) || preset.GapMm < 0 || member.Key.Kind != ArtifactKind.ApprovedPrintTiff ||
            member.Copies < 1 || !Positive(member.WidthMm) || !Positive(member.HeightMm))
            return Refuse<PrnJobSnapshot>("Invalid production row.");
        if (!IsCurrent(db, tx, member)) return Stale<PrnJobSnapshot>(member);
        var id = Guid.CreateVersion7();
        var args = new DynamicParameters(MemberParameters(member));
        args.Add("job", id.ToString("D"));
        db.Execute("""
            INSERT INTO PrnMember(JobId,SessionId,PrintOutputId,ReviewId,Sha256,ByteLength,RelativePath,WidthMm,HeightMm,Copies)
            VALUES (@job,@Session,@Output,@Review,@Hash,@ByteLength,@Path,@WidthMm,@HeightMm,@Copies)
            """, args, tx);
        db.Execute("""
            INSERT INTO PrnJob(JobId,RequestId,DraftRevision,Mode,PresetName,WidthMm,GapMm,DriverProfile,CenterRows)
            VALUES (@job,@request,NULL,'ProductionRow',@Name,@WidthMm,@GapMm,@DriverProfile,1)
            """, new { job = id.ToString("D"), request = requestId.ToString("D"), preset.Name, preset.WidthMm,
                preset.GapMm, preset.DriverProfile }, tx);
        return new PrnJobSnapshot(id, requestId, PrnJobMode.ProductionRow, preset, [member], null);
    });

    public Task<OperationResult<PrnJobHistoryItem?>> FindHistoryByRequestAsync(Guid requestId, CancellationToken ct) =>
        Run<PrnJobHistoryItem?>(false, ct, (db, tx) =>
        {
            if (ReadRequest(db, tx, requestId) is not { } job) return OperationResult.Ok<PrnJobHistoryItem?>(null);
            string id = job.JobId.ToString("D");
            var target = job.External?.TargetPath ?? db.QuerySingleOrDefault<string>(
                "SELECT TargetPath FROM PrnPublication WHERE JobId=@id ORDER BY rowid DESC LIMIT 1", new { id }, tx);
            var progress = ReadProgress(db, tx, id, job)!;
            return new PrnJobHistoryItem(job, progress, target ?? progress.Attempts.LastOrDefault()?.FinalFile?.Path);
        });

    public Task<OperationResult<IReadOnlyList<PrnJobHistoryItem>>> ListForSessionAsync(SessionId sessionId, CancellationToken ct) =>
        Run<IReadOnlyList<PrnJobHistoryItem>>(false, ct, (db, tx) =>
        {
            var rows = db.Query<(string Job, string? Target)>("""
                SELECT j.JobId,(SELECT TargetPath FROM PrnPublication p WHERE p.JobId=j.JobId ORDER BY p.rowid DESC LIMIT 1)
                FROM PrnJob j WHERE j.JobId IN (SELECT JobId FROM PrnMember WHERE SessionId=@session AND JobId IS NOT NULL)
                ORDER BY j.rowid DESC
                """, new { session = sessionId.ToString() }, tx);
            List<PrnJobHistoryItem> items = [];
            foreach (var (id, target) in rows)
            {
                ct.ThrowIfCancellationRequested();
                var job = ReadJob(db, tx, Guid.Parse(id))!;
                var progress = ReadProgress(db, tx, id, job)!;
                items.Add(new(job, progress, target ?? progress.Attempts.LastOrDefault()?.FinalFile?.Path));
            }
            return items;
        });
}
