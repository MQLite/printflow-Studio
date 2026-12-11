using Dapper;
using Microsoft.Data.Sqlite;
using PrintFlow.Domain.Files;
using PrintFlow.Domain.Ids;
using PrintFlow.Domain.Results;
using PrintFlow.Workflow.Delivery;
using PrintFlow.Workflow.Prn;

namespace PrintFlow.Infrastructure.Sqlite;

public sealed partial class SqlitePrnJobRepository(SqliteConnectionFactory factory) : IPrnJobRepository
{
    public Task<OperationResult<PrnDraft>> GetDraftAsync(CancellationToken cancellationToken) =>
        Run<PrnDraft>(false, cancellationToken, (db, tx) => ReadDraft(db, tx));

    public Task<OperationResult<PrnDraft>> AddAsync(PrnJobMember member, CancellationToken cancellationToken) =>
        Run<PrnDraft>(true, cancellationToken, (db, tx) =>
        {
            if (member.Key.Kind != ArtifactKind.ApprovedPrintTiff || member.Source.Area != WorkspaceArea.Approved ||
                member.Copies <= 0 || !Positive(member.WidthMm) || !Positive(member.HeightMm))
                return Refuse<PrnDraft>("An approved TIFF with positive dimensions and copies is required.");
            if (!IsCurrent(db, tx, member)) return Stale<PrnDraft>(member);

            var other = ReadMembers(db, tx, null).SingleOrDefault(m => m.ReviewId == member.ReviewId);
            if (other is not null && (other with { Copies = member.Copies } != member ||
                other.Copies > int.MaxValue - member.Copies))
                return Refuse<PrnDraft>("The reviewed input changed or the combined copy count exceeds the limit.");

            db.Execute("""
                INSERT INTO PrnMember(SessionId,PrintOutputId,ReviewId,Sha256,ByteLength,RelativePath,WidthMm,HeightMm,Copies)
                VALUES (@Session,@Output,@Review,@Hash,@ByteLength,@Path,@WidthMm,@HeightMm,@Copies)
                ON CONFLICT (ReviewId) WHERE JobId IS NULL DO UPDATE SET Copies=Copies+excluded.Copies;
                """, MemberParameters(member), tx);
            AdvanceDraft(db, tx);
            return ReadDraft(db, tx);
        });

    public Task<OperationResult<PrnDraft>> RemoveAsync(ArtifactKey key, ReviewId reviewId, long expectedDraftRevision,
        CancellationToken cancellationToken) => Run<PrnDraft>(true, cancellationToken, (db, tx) =>
    {
        if (key.Kind != ArtifactKind.ApprovedPrintTiff || expectedDraftRevision != DraftRevision(db, tx))
            return Refuse<PrnDraft>("Draft changed. Reload it before removing this item.");
        int affected = db.Execute("""
            DELETE FROM PrnMember WHERE JobId IS NULL AND SessionId=@Session AND PrintOutputId=@Output AND ReviewId=@Review;
            """, new { Session = key.SessionId.ToString(), Output = key.ArtifactId.ToString("D"), Review = reviewId.ToString() }, tx);
        if (affected != 1) return Refuse<PrnDraft>("This reviewed item is no longer in the draft.");
        AdvanceDraft(db, tx);
        return ReadDraft(db, tx);
    });

    public Task<OperationResult<PrnJobSnapshot?>> FindByIdAsync(Guid jobId, CancellationToken cancellationToken) =>
        Run<PrnJobSnapshot?>(false, cancellationToken, (db, tx) => ReadJob(db, tx, jobId));

    public Task<OperationResult<PrnJobSnapshot?>> FindByRequestAsync(Guid requestId, CancellationToken cancellationToken) =>
        Run<PrnJobSnapshot?>(false, cancellationToken, (db, tx) => ReadRequest(db, tx, requestId));

    public Task<OperationResult<PrnJobSnapshot>> SubmitAsync(Guid requestId, PrnJobMode mode, PrnPreset preset,
        long expectedDraftRevision, CancellationToken cancellationToken) =>
        Run<PrnJobSnapshot>(true, cancellationToken, (db, tx) =>
        {
            if (mode == PrnJobMode.ExternalTiff)
                return Refuse<PrnJobSnapshot>("External TIFF jobs require a confirmed layout and export destination.");
            if (ReadRequest(db, tx, requestId) is { } existing)
            {
                if (existing.Mode == mode && existing.Preset == preset && existing.DraftRevision == expectedDraftRevision)
                    return existing;
                return Refuse<PrnJobSnapshot>("Request ID already belongs to another PRN submission.");
            }

            PrnDraft draft = ReadDraft(db, tx);
            if (draft.Revision != expectedDraftRevision)
                return Refuse<PrnJobSnapshot>("Draft changed. Reload it before submitting.");
            if (draft.Members.Count == 0 || (mode == PrnJobMode.ProductionRow && draft.Members.Count != 1) ||
                requestId == Guid.Empty || !Enum.IsDefined(mode) || string.IsNullOrWhiteSpace(preset.Name) ||
                !Positive(preset.WidthMm) || !double.IsFinite(preset.GapMm) || preset.GapMm < 0)
                return Refuse<PrnJobSnapshot>("Invalid PRN request, preset, or selection.");

            foreach (var member in draft.Members)
                if (!IsCurrent(db, tx, member)) return Stale<PrnJobSnapshot>(member);

            Guid jobId = Guid.CreateVersion7();
            var header = new { Job = jobId.ToString("D"), Request = requestId.ToString("D"), Revision = draft.Revision,
                Mode = mode.ToString(), preset.Name, preset.WidthMm, preset.GapMm, preset.DriverProfile };
            db.Execute("""
                UPDATE PrnMember SET JobId=@Job WHERE JobId IS NULL;
                INSERT INTO PrnJob(JobId,RequestId,DraftRevision,Mode,PresetName,WidthMm,GapMm,DriverProfile,CenterRows)
                VALUES (@Job,@Request,@Revision,@Mode,@Name,@WidthMm,@GapMm,@DriverProfile,1);
                """, header, tx);
            AdvanceDraft(db, tx);
            return new PrnJobSnapshot(jobId, requestId, mode, preset, draft.Members, draft.Revision);
        });

    public Task<OperationResult<Unit>> RecordPlacementsAsync(Guid jobId, IReadOnlyList<PrnPlacement> placements,
        CancellationToken cancellationToken) => Run<Unit>(true, cancellationToken, (db, tx) =>
    {
        string job = jobId.ToString("D");
        if (Status(db, tx, job) != nameof(PrnJobStatus.LayoutPending))
            return Refuse<Unit>("A layout can only be recorded on a pending PRN job.");

        var members = ReadMembers(db, tx, job).ToDictionary(m => m.ReviewId);
        if (placements.Count != members.Values.Sum(m => (long)m.Copies))
            return Refuse<Unit>("The placement count differs from the number of requested copies.");

        foreach (var p in placements)
        {
            if (!members.TryGetValue(p.ReviewId, out var member) || p.CopyNumber < 1 || p.CopyNumber > member.Copies ||
                !double.IsFinite(p.XMm) || !double.IsFinite(p.YMm) || p.XMm < 0 || p.YMm < 0 ||
                !Positive(p.WidthMm) || !Positive(p.HeightMm) || p.RotationDegrees is not (0 or 90))
                return Refuse<Unit>("Invalid reviewed input, copy number or placement geometry.");
            db.Execute("""
                INSERT INTO PrnPlacement(JobId,ReviewId,CopyNumber,XMm,YMm,WidthMm,HeightMm,RotationDegrees)
                VALUES (@job,@review,@CopyNumber,@XMm,@YMm,@WidthMm,@HeightMm,@RotationDegrees);
                """, new { job, review = p.ReviewId.ToString(), p.CopyNumber, p.XMm, p.YMm, p.WidthMm, p.HeightMm, p.RotationDegrees }, tx);
        }
        db.Execute("UPDATE PrnJob SET Status='LayoutRecorded' WHERE JobId=@job", new { job }, tx);
        return OperationResult.Ok();
    });

    public Task<OperationResult<Unit>> RecordAttemptAsync(Guid jobId, PrnExportAttempt attempt,
        CancellationToken cancellationToken) => RecordAttemptAsync(jobId, attempt, null, cancellationToken);

    internal Task<OperationResult<Unit>> RecordAttemptAsync(Guid jobId, PrnExportAttempt attempt,
        PrnPublication? completedRip, CancellationToken cancellationToken) => Run<Unit>(true, cancellationToken, (db, tx) =>
    {
        string job = jobId.ToString("D");
        if (attempt.AttemptId == Guid.Empty || !Enum.IsDefined(attempt.Outcome) || string.IsNullOrWhiteSpace(attempt.StagingPath) ||
            (attempt.Outcome == PrnAttemptOutcome.Exported) != (attempt.FinalFile is not null) ||
            attempt.FinalFile is { } file && (file.ByteLength <= 0 || string.IsNullOrWhiteSpace(file.Path) || file.Sha256 == default))
            return Refuse<Unit>("An exported attempt requires its final path, byte length and hash.");

        if (ReadOpen(db, tx, job) is { } open && (open.AttemptId != attempt.AttemptId ||
            open.StagingPath != attempt.StagingPath || (attempt.Outcome == PrnAttemptOutcome.Exported &&
            open.Expected != attempt.FinalFile)))
            return Refuse<Unit>("Outcome differs from the open publication.");
        var previous = ReadAttempts(db, tx, job).SingleOrDefault(a => a.AttemptId == attempt.AttemptId);
        if (previous is not null)
            return previous == attempt ? OperationResult.Ok() : Refuse<Unit>("Attempt ID already has a different outcome.");
        if (Status(db, tx, job) is not (nameof(PrnJobStatus.LayoutRecorded) or nameof(PrnJobStatus.NeedsReview)))
            return Refuse<Unit>("An export attempt requires a recorded layout and an unfinished job.");
        string status = attempt.Outcome switch
        {
            PrnAttemptOutcome.Exported => nameof(PrnJobStatus.Exported),
            PrnAttemptOutcome.NeedsReview => nameof(PrnJobStatus.NeedsReview),
            _ => nameof(PrnJobStatus.LayoutRecorded)
        };
        db.Execute("""
            INSERT INTO PrnExportAttempt(AttemptId,JobId,Outcome,StagingPath,FinalPath,FinalLength,FinalSha256,Detail,FailureReason)
            VALUES (@id,@job,@outcome,@StagingPath,@path,@length,@hash,@Detail,@reason);
            UPDATE PrnJob SET Status=@status WHERE JobId=@job;
            """, new { id = attempt.AttemptId.ToString("D"), job, outcome = attempt.Outcome.ToString(), attempt.StagingPath,
                path = attempt.FinalFile?.Path, length = attempt.FinalFile?.ByteLength, hash = attempt.FinalFile?.Sha256.Value,
                attempt.Detail, reason = attempt.FailureReason?.ToString(), status }, tx);
        if (attempt.Outcome != PrnAttemptOutcome.NeedsReview)
        {
            // The close trigger has fired. Persist discard evidence only alongside the terminal outcome:
            // recording it earlier would let crash recovery mistake a cancelled RIP for a publish intent.
            db.Execute("""
                UPDATE PrnPublication SET CleanupPending=1, ByteLength=coalesce(ByteLength,@length),
                    Sha256=coalesce(Sha256,@hash), FileIdentity=coalesce(FileIdentity,@identity)
                WHERE AttemptId=@id AND JobId=@job AND Closed=1
                """, new { id = attempt.AttemptId.ToString("D"), job, length = completedRip?.Expected?.ByteLength,
                    hash = completedRip?.Expected?.Sha256.Value, identity = completedRip?.Identity is { } identity
                        ? System.Text.Json.JsonSerializer.Serialize(identity) : null }, tx);
        }
        return OperationResult.Ok();
    });

    public Task<OperationResult<PrnJobProgress?>> GetProgressAsync(Guid jobId, CancellationToken cancellationToken) =>
        Run<PrnJobProgress?>(false, cancellationToken, (db, tx) =>
            OperationResult.Ok(ReadProgress(db, tx, jobId.ToString("D"))));

    private static PrnJobProgress? ReadProgress(SqliteConnection db, SqliteTransaction tx, string job,
        PrnJobSnapshot? snapshot = null)
    {
        var header = db.QuerySingleOrDefault<(string Status, string? Payload)>("""
            SELECT Status, CASE WHEN @loadExternal THEN ExternalRequest END FROM PrnJob WHERE JobId=@job
            """, new { job, loadExternal = snapshot is null }, tx);
        if (header.Status is null) return null;
        var external = snapshot?.External ?? ParseExternalRequest(header.Payload);
        var placements = external?.Confirmed.Layout.Placements ?? db.Query<(string Review, int Copy, double X, double Y, double W, double H, int Angle)>("""
            SELECT ReviewId,CopyNumber,XMm,YMm,WidthMm,HeightMm,RotationDegrees FROM PrnPlacement
            WHERE JobId=@job ORDER BY rowid;
            """, new { job }, tx)
            .Select(p => new PrnPlacement(new ReviewId(Guid.Parse(p.Review)), p.Copy, p.X, p.Y, p.W, p.H, p.Angle)).ToArray();
        var attempts = ReadAttempts(db, tx, job);
        var open = ReadOpen(db, tx, job);
        if (open is { ReviewDetail: { } reason })
            return new PrnJobProgress(PrnJobStatus.NeedsReview, placements,
                [.. attempts, new(open.AttemptId, PrnAttemptOutcome.NeedsReview, open.StagingPath, null, reason)]);
        return new PrnJobProgress(open is null ? Enum.Parse<PrnJobStatus>(header.Status) : PrnJobStatus.Exporting,
            placements, attempts);
    }

    private static PrnExportAttempt[] ReadAttempts(SqliteConnection db, SqliteTransaction tx, string job) =>
        db.Query<(string Id, string Outcome, string Stage, string? Path, long? Length, string? Hash, string? Detail, string? Reason)>("""
            SELECT AttemptId,Outcome,StagingPath,FinalPath,FinalLength,FinalSha256,Detail,FailureReason FROM PrnExportAttempt
            WHERE JobId=@job ORDER BY rowid;
            """, new { job }, tx)
            .Select(a => new PrnExportAttempt(Guid.Parse(a.Id), Enum.Parse<PrnAttemptOutcome>(a.Outcome), a.Stage,
                a.Path is null ? null : new PrnOutputFile(a.Path, a.Length!.Value, Sha256.Parse(a.Hash!)), a.Detail,
                a.Reason is null ? null : Enum.Parse<PrnAttemptFailure>(a.Reason))).ToArray();

    private static string? Status(SqliteConnection db, SqliteTransaction tx, string job) =>
        db.QuerySingleOrDefault<string>("SELECT Status FROM PrnJob WHERE JobId=@job", new { job }, tx);

    private static void AdvanceDraft(SqliteConnection db, SqliteTransaction tx) =>
        db.Execute("UPDATE PrnDraft SET Revision=Revision+1 WHERE Id=1", transaction: tx);

    private static long DraftRevision(SqliteConnection db, SqliteTransaction tx) =>
        db.QuerySingle<long>("SELECT Revision FROM PrnDraft WHERE Id=1", transaction: tx);

    private static PrnDraft ReadDraft(SqliteConnection db, SqliteTransaction tx) =>
        new(DraftRevision(db, tx), ReadMembers(db, tx, null));

    private static PrnJobSnapshot? ReadRequest(SqliteConnection db, SqliteTransaction tx, Guid requestId)
    {
        string? job = db.QuerySingleOrDefault<string>("SELECT JobId FROM PrnJob WHERE RequestId=@id",
            new { id = requestId.ToString("D") }, tx);
        return job is null ? null : ReadJob(db, tx, Guid.Parse(job));
    }

    private static PrnJobSnapshot? ReadJob(SqliteConnection db, SqliteTransaction tx, Guid jobId)
    {
        string job = jobId.ToString("D");
        var h = db.QuerySingleOrDefault<(string Request, string Mode, string Name, double Width, double Gap, string? Profile, long? Revision, bool CenterRows, string? Payload)>("""
            SELECT RequestId,Mode,PresetName,WidthMm,GapMm,DriverProfile,DraftRevision,CenterRows,ExternalRequest FROM PrnJob WHERE JobId=@job;
            """, new { job }, tx);
        return h.Request is null ? null : new PrnJobSnapshot(jobId, Guid.Parse(h.Request), Enum.Parse<PrnJobMode>(h.Mode),
            new PrnPreset(h.Name, h.Width, h.Gap, h.Profile), h.Payload is null ? ReadMembers(db, tx, job) : [], h.Revision,
            h.CenterRows, ParseExternalRequest(h.Payload));
    }

    private static PrnJobMember[] ReadMembers(SqliteConnection db, SqliteTransaction tx, string? job) =>
        db.Query<(string Session, string Output, string Review, string Hash, long Length, string Path, double Width, double Height, int Copies)>("""
            SELECT SessionId,PrintOutputId,ReviewId,Sha256,ByteLength,RelativePath,WidthMm,HeightMm,Copies FROM PrnMember
            WHERE JobId IS @job ORDER BY MemberId;
            """, new { job }, tx)
            .Select(m => new PrnJobMember(new ArtifactKey(new SessionId(Guid.Parse(m.Session)), ArtifactKind.ApprovedPrintTiff,
                Guid.Parse(m.Output)), new ReviewId(Guid.Parse(m.Review)), Sha256.Parse(m.Hash), m.Length,
                WorkspaceFileRef.Create(m.Path, WorkspaceArea.Approved), m.Width, m.Height, m.Copies)).ToArray();

    // Anchor the service's lineage and file checks to the exact output and latest review while holding the write lock.
    private static bool IsCurrent(SqliteConnection db, SqliteTransaction tx, PrnJobMember member) =>
        db.ExecuteScalar<bool>("""
            SELECT EXISTS (
                SELECT 1 FROM PrintOutput o JOIN ReviewDecision r ON r.Id=@Review
                WHERE o.Id=@Output AND o.SessionId=@Session AND o.ReviewState='APPROVED' AND o.IsValid=1
                    AND o.RecycledAtUtc IS NULL AND o.PromotionReservedPath IS NULL AND o.RelativePath=@Path
                    AND o.Sha256=@Hash AND o.ByteLength=@ByteLength
                    AND r.SessionId=o.SessionId AND r.SubjectKind='PRINT_OUTPUT' AND r.SubjectId=o.Id
                    AND r.Decision='APPROVED' AND r.ReviewedSha256=o.Sha256
                    AND r.Id = (SELECT Id FROM ReviewDecision WHERE SessionId=o.SessionId
                        AND SubjectKind='PRINT_OUTPUT' AND SubjectId=o.Id ORDER BY DecidedAtUtc DESC, Id DESC LIMIT 1)
            );
            """, MemberParameters(member), tx);

    private static object MemberParameters(PrnJobMember m) => new
    {
        Session = m.Key.SessionId.ToString(), Output = m.Key.ArtifactId.ToString("D"), Review = m.ReviewId.ToString(),
        Hash = m.Sha256.Value, m.ByteLength, Path = m.Source.RelativePath, m.WidthMm, m.HeightMm, m.Copies
    };

    private static bool Positive(double value) => double.IsFinite(value) && value > 0;
    private static OperationResult<T> Refuse<T>(string message) =>
        OperationResult.Fail<T>(FailureCode.PreconditionNotMet, message);
    private static OperationResult<T> Stale<T>(PrnJobMember member) =>
        Refuse<T>($"PRN input {member.Key.ArtifactId:D} ({member.Source.FileName}, review {member.ReviewId}) is no longer approved.");

    private Task<OperationResult<T>> Run<T>(bool write, CancellationToken cancellationToken,
        Func<SqliteConnection, SqliteTransaction, OperationResult<T>> operation)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            using var db = factory.Open();
            using var tx = db.BeginTransaction(deferred: !write);
            var result = operation(db, tx);
            cancellationToken.ThrowIfCancellationRequested();
            if (result.IsSuccess) tx.Commit();
            return Task.FromResult(result);
        }
        catch (Exception ex) when (ex is SqliteException or System.Text.Json.JsonException)
        {
            return Task.FromResult(OperationResult.Fail<T>(FailureCode.PersistenceError, ex.Message));
        }
    }
}
