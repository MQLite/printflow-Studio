using System.Text.Json;
using Dapper;
using Microsoft.Data.Sqlite;
using PrintFlow.Domain.Files;
using PrintFlow.Domain.Results;
using PrintFlow.Workflow.Delivery;
using PrintFlow.Workflow.Prn;

namespace PrintFlow.Infrastructure.Sqlite;

internal sealed record PrnPublication(Guid AttemptId, Guid JobId, string StagingPath, string TargetPath,
    PrnOutputFile? Expected = null, DeliveryFileIdentity? Identity = null, string? ReviewDetail = null);

public sealed partial class SqlitePrnJobRepository
{
    internal Task<OperationResult<Guid[]>> OpenRequestsAsync(CancellationToken token) =>
        Run<Guid[]>(false, token, (db, tx) => db.Query<string>("""
            SELECT j.RequestId FROM PrnJob j JOIN PrnPublication p USING (JobId) WHERE p.Closed=0 ORDER BY p.rowid
            """, transaction: tx).Select(Guid.Parse).ToArray());

    internal Task<OperationResult<PrnPublication?>> OpenPublicationAsync(Guid jobId, CancellationToken token) =>
        Run<PrnPublication?>(false, token, (db, tx) => OperationResult.Ok(ReadOpen(db, tx, jobId.ToString("D"))));

    private static PrnPublication? ReadOpen(SqliteConnection db, SqliteTransaction tx, string job)
    {
        var p = db.QuerySingleOrDefault<(string Id, string Stage, string Target, long? Length, string? Hash, string? Identity, string? Reason)>("""
            SELECT AttemptId,StagingPath,TargetPath,ByteLength,Sha256,FileIdentity,ReviewDetail
            FROM PrnPublication WHERE JobId=@job AND Closed=0
            """, new { job }, tx);
        return p.Id is null ? null : new(Guid.Parse(p.Id), Guid.Parse(job), p.Stage, p.Target,
            p.Hash is null ? null : new(p.Target, p.Length!.Value, Sha256.Parse(p.Hash)),
            p.Identity is null ? null : JsonSerializer.Deserialize<DeliveryFileIdentity>(p.Identity), p.Reason);
    }

    internal Task<OperationResult<Unit>> BeginPublicationAsync(PrnPublication p, CancellationToken token) =>
        Run<Unit>(true, token, (db, tx) =>
        {
            string job = p.JobId.ToString("D");
            if (Status(db, tx, job) is not (nameof(PrnJobStatus.LayoutRecorded) or nameof(PrnJobStatus.NeedsReview)))
                return Refuse<Unit>("Publication requires a recorded layout.");
            db.Execute("""
                INSERT INTO PrnPublication(AttemptId,JobId,StagingPath,TargetPath) VALUES (@id,@job,@StagingPath,@TargetPath)
                """, new { id = p.AttemptId.ToString("D"), job, p.StagingPath, p.TargetPath }, tx);
            return OperationResult.Ok();
        });

    internal Task<OperationResult<Unit>> SavePublishIntentAsync(PrnPublication p, CancellationToken token) =>
        Run<Unit>(true, token, (db, tx) => db.Execute("""
            UPDATE PrnPublication SET ByteLength=@ByteLength,Sha256=@hash,FileIdentity=@identity
            WHERE AttemptId=@id AND Closed=0 AND FileIdentity IS NULL
            """, new { id = p.AttemptId.ToString("D"), p.Expected!.ByteLength, hash = p.Expected.Sha256.Value,
                identity = JsonSerializer.Serialize(p.Identity) }, tx) == 1
            ? OperationResult.Ok() : Refuse<Unit>("This attempt no longer accepts a publish intent."));

    internal Task<OperationResult<Unit>> FlagPublicationAsync(PrnPublication p, string reason) =>
        Run<Unit>(true, CancellationToken.None, (db, tx) =>
        {
            string job = p.JobId.ToString("D");
            if (db.Execute("UPDATE PrnPublication SET ReviewDetail=@reason WHERE AttemptId=@id AND Closed=0",
                new { id = p.AttemptId.ToString("D"), reason }, tx) != 1) return Refuse<Unit>("Attempt already closed.");
            db.Execute("UPDATE PrnJob SET Status='NeedsReview' WHERE JobId=@job", new { job }, tx);
            return OperationResult.Ok();
        });
}
