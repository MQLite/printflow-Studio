using System.IO;
using System.Text.Json;
using Dapper;
using PrintFlow.Domain.Files;
using PrintFlow.Infrastructure.Prn;
using PrintFlow.Domain.Results;
using PrintFlow.Workflow.Prn;

namespace PrintFlow.Infrastructure.Sqlite;

public sealed partial class SqlitePrnJobRepository
{
    public Task<OperationResult<PrnJobSnapshot>> SaveExternalAsync(Guid jobId, Guid requestId,
        ExternalPrnRequest request, CancellationToken ct, DateOnly? automaticDate = null) => Run<PrnJobSnapshot>(true, ct, (db, tx) =>
    {
        if (ReadRequest(db, tx, requestId) is { } previous)
        {
            if (automaticDate.HasValue && previous.External is { } prior &&
                string.Equals(Path.GetDirectoryName(prior.TargetPath), Path.GetDirectoryName(request.TargetPath), StringComparison.OrdinalIgnoreCase))
                request = request with { TargetPath = prior.TargetPath };
            return previous.External is { } stored && SameExternalRequest(stored, request) ? previous :
                Refuse<PrnJobSnapshot>("Request ID already belongs to a different PRN submission.");
        }

        if (jobId == Guid.Empty || requestId == Guid.Empty || !Path.IsPathFullyQualified(request.TargetPath) ||
            request.Method != PrnGenerationMethod.Maintop)
            return Refuse<PrnJobSnapshot>("An external MainTop request requires identifiers and an absolute target path.");
        var confirmed = request.Confirmed;
        if (confirmed.Preset.Name != PrnDeviceProfile.Workstation.Name ||
            confirmed.Preset.DriverProfile != PrnDeviceProfile.WorkstationDriverProfile)
            return Refuse<PrnJobSnapshot>("The external TIFF job requires the verified MainTop device and driver profile.");
        if (confirmed.Inputs.Any(i => string.IsNullOrWhiteSpace(i.SourcePath) || !Sha256.TryParse(i.Sha256, out _)))
            return Refuse<PrnJobSnapshot>("External PRN inputs require their original path and SHA-256.");
        var valid = PrnLayoutPlanner.ValidateExternal(confirmed, ct);
        if (valid.IsFailure) return valid.Failure;
        if (request.Files is not { } files || files.Count != confirmed.Inputs.Count ||
            confirmed.Inputs.Any(i => !files.TryGetValue(i.Id, out var f) || f.ByteLength <= 0 || !Sha256.TryParse(f.Sha256, out _)))
            return Refuse<PrnJobSnapshot>("Prepared TIFF evidence must identify every external input.");

        // BEGIN IMMEDIATE serializes allocation and job insertion across workstation processes.
        var reserved = db.Query<string>("""
            SELECT json_extract(ExternalRequest,'$.TargetPath') FROM PrnJob WHERE Mode='ExternalTiff'
            UNION SELECT TargetPath FROM PrnPublication
            """, transaction: tx).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (automaticDate is { } date)
            request = request with { TargetPath = ExternalPrnName.Resolve(Path.GetDirectoryName(request.TargetPath)!, null, date, reserved) };
        if (reserved.Contains(request.TargetPath) || PrnPublishFiles.Present(request.TargetPath))
            return Refuse<PrnJobSnapshot>("该文件名已存在或已被作业保留，请修改名称。");

        var preset = confirmed.Preset;
        db.Execute("""
            INSERT INTO PrnJob(JobId,RequestId,Mode,PresetName,WidthMm,GapMm,DriverProfile,CenterRows,Status,ExternalRequest)
            VALUES (@id,@key,'ExternalTiff',@Name,@WidthMm,@GapMm,@DriverProfile,1,'LayoutRecorded',@payload)
            """, new { id = jobId.ToString("D"), key = requestId.ToString("D"), preset.Name, preset.WidthMm,
                preset.GapMm, preset.DriverProfile, payload = JsonSerializer.Serialize(request) }, tx);
        return ReadJob(db, tx, jobId)!;
    });

    public Task<OperationResult<IReadOnlyList<PrnJobHistoryItem>>> ListExternalAsync(CancellationToken ct) =>
        Run<IReadOnlyList<PrnJobHistoryItem>>(false, ct, (db, tx) =>
        {
            var ids = db.Query<string>("SELECT JobId FROM PrnJob WHERE Mode='ExternalTiff' ORDER BY rowid DESC", transaction: tx);
            List<PrnJobHistoryItem> items = [];
            foreach (string id in ids)
            {
                ct.ThrowIfCancellationRequested();
                var job = ReadJob(db, tx, Guid.Parse(id))!;
                items.Add(new(job, ReadProgress(db, tx, id, job)!, job.External!.TargetPath));
            }
            return items;
        });

    private static ExternalPrnRequest? ParseExternalRequest(string? json) => json is null ? null :
        JsonSerializer.Deserialize<ExternalPrnRequest>(json) ?? throw new JsonException("Missing external PRN request.");

    private static bool SameExternalRequest(ExternalPrnRequest a, ExternalPrnRequest b)
    {
        var left = a.Confirmed;
        var right = b.Confirmed;
        return string.Equals(a.TargetPath, b.TargetPath, StringComparison.OrdinalIgnoreCase) && a.Method == b.Method &&
            left.Preset == right.Preset && left.Rotation == right.Rotation && left.Inputs.SequenceEqual(right.Inputs) &&
            left.Layout.PageWidthMm == right.Layout.PageWidthMm && left.Layout.HeightMm == right.Layout.HeightMm &&
            left.Layout.OccupiedWidthMm == right.Layout.OccupiedWidthMm && left.Layout.Placements.SequenceEqual(right.Layout.Placements) &&
            a.Files?.Count == b.Files?.Count &&
            (a.Files is null || a.Files.All(pair => b.Files!.TryGetValue(pair.Key, out var file) && file == pair.Value));
    }
}
