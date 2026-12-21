using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using PrintFlow.Domain.Files;
using PrintFlow.Domain.Results;
using PrintFlow.Infrastructure.Delivery;
using PrintFlow.Infrastructure.Sqlite;
using PrintFlow.Infrastructure.Workspace;
using PrintFlow.Workflow.Prn;

namespace PrintFlow.Infrastructure.Prn;

public sealed partial class PrnPublicationService
{
    public async Task<OperationResult<PrnInspection>> InspectAsync(Guid requestId, CancellationToken cancellationToken)
    {
        var found = await repository.FindByRequestAsync(requestId, cancellationToken);
        if (found.IsFailure) return found.Failure;
        if (found.Value is not { External: not null } job)
            return OperationResult.Fail<PrnInspection>(FailureCode.PreconditionNotMet, "Unknown external job.");
        try
        {
            var path = Path.Combine(_jobRoot, job.JobId.ToString("N"), "publish.lock");
            ReparsePointGuard.RefuseAncestry(path);
            using var owner = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
            var open = await repository.OpenPublicationAsync(job.JobId, cancellationToken);
            if (open.IsFailure) return open.Failure;
            if (open.Value is not { } pending)
                return OperationResult.Fail<PrnInspection>(FailureCode.PreconditionNotMet, "没有待核对的导出记录。");
            return await InspectLockedAsync(job, pending, cancellationToken);
        }
        catch (Exception ex) when (FileError(ex))
        { return OperationResult.Fail<PrnInspection>(FailureCode.WorkspaceError, ex.Message); }
    }

    public async Task<OperationResult<PrnExportAttempt>> RecoverAsync(Guid requestId, Guid attemptId,
        CancellationToken cancellationToken)
    {
        var found = await repository.FindByRequestAsync(requestId, cancellationToken);
        if (found.IsFailure) return found.Failure;
        if (found.Value is not { External: not null } job) return Refuse("Unknown external job.");
        try
        {
            using var owner = await LockJobAsync(job.JobId, cancellationToken);
            var open = await repository.OpenPublicationAsync(job.JobId, cancellationToken);
            if (open.IsFailure) return open.Failure;
            if (open.Value is not { Expected: not null, Identity: not null } pending || pending.AttemptId != attemptId)
                return Refuse("没有匹配的发布意图，请刷新历史。");
            var result = await RecoverExternalAsync(job, pending, cancellationToken);
            if (result.IsSuccess && result.Value.Outcome == PrnAttemptOutcome.Exported)
                await CleanupClosedAsync(job, CancellationToken.None);
            return result;
        }
        catch (Exception ex) when (FileError(ex))
        { return OperationResult.Fail<PrnExportAttempt>(FailureCode.WorkspaceError, ex.Message); }
    }

    private async Task<OperationResult<PrnExportAttempt>> RecoverExternalAsync(PrnJobSnapshot job,
        PrnPublication pending, CancellationToken token)
    {
        var check = await InspectLockedAsync(job, pending, token);
        return check.CanRecover ? await ReconcileAsync(pending, token, preserveForReview: true)
            : await ReviewAsync(pending, check.Detail ?? "请核对完成证据、文件身份及发布意图。");
    }

    private async Task<PrnInspection> InspectLockedAsync(PrnJobSnapshot job, PrnPublication p, CancellationToken token)
    {
        var request = job.External!;
        var layout = request.Confirmed.Layout;
        var folder = PrnAttemptPaths.Folder(_jobRoot, job.JobId, p.AttemptId);
        var result = new PrnInspection(job.JobId, p.AttemptId, p.StagingPath,
            HasIntent: p.Expected is not null && p.Identity is not null);
        try
        {
            bool direct = SamePath(p.StagingPath, p.TargetPath);
            if (!SamePath(p.TargetPath, request.TargetPath) ||
                (!direct && !IsLegacyStage(job.JobId, p.AttemptId, p.StagingPath, p.TargetPath)))
                return result with { Detail = "记录路径与原作业不符。" };
            var inputs = await jobs.WithVerifiedInputsForPublishAsync(job.JobId,
                (_, _) => Task.FromResult(OperationResult.Ok()), token);
            result = result with { InputsVerified = inputs.IsSuccess, Detail = inputs.IsFailure ? inputs.Failure.TechnicalDetail : null };
            var target = PrnPublishFiles.CheckTarget(request.TargetPath, protectedRoots);
            if (!SamePath(target, request.TargetPath)) return result with { Detail = "原目标目录已变更。" };
            ReparsePointGuard.RefuseAncestry(p.StagingPath);
            bool staged = !direct && PrnPublishFiles.Present(p.StagingPath);
            bool delivered = PrnPublishFiles.Present(target);
            bool retry = inputs.IsSuccess && p.Expected is null && p.Identity is null && !delivered && p.ReviewDetail is not null;
            if (!staged && (!delivered || (!direct && !result.HasIntent)))
                return result with { CanRegenerate = retry && !MayHaveDispatched(p),
                    Detail = delivered ? "原目标已存在，请核对归属。" : "未找到 PRN 文件，请核对蒙泰是否仍在输出。" };

            string path = staged ? p.StagingPath : target;
            using var stream = new FileStream(WindowsDeliveryNative.OpenFinal(path, false, exclusive: true), FileAccess.Read);
            var id = WindowsDeliveryNative.Identity(stream.SafeFileHandle, out uint links);
            if (links != 1 || !SamePath(path, WindowsDeliveryNative.ResolvedPath(stream.SafeFileHandle)))
                return result with { Detail = "文件路径或身份异常。" };
            var hash = Sha256.FromBytes(await SHA256.HashDataAsync(stream, token));
            result = result with { Length = stream.Length, Sha256 = hash.Value, CanRegenerate = retry };
            stream.Position = 0;
            string doc = Path.Combine(folder, $"PF-{p.AttemptId:N}.tpf");
            var page = new MaintopLayoutEvidence(job.JobId, doc, layout.PageWidthMm, layout.HeightMm, []);
            var raster = MaintopFileRip.VerifyRaster(stream, page);
            result = result with { Raster = raster };
            string report = Path.Combine(folder, "rip.json");
            ReparsePointGuard.RefuseAncestry(report);
            if (!PrnPublishFiles.Present(report))
                return result with { Detail = direct
                    ? "目标 PRN 已存在，光栅结构与排版尺寸相符，但缺少 RIP 完成记录。请勿重复生成，请核对蒙泰输出和文件归属。"
                    : delivered && staged ? "原目标已存在，缺少 RIP 完成记录。" : "缺少 RIP 完成记录。" };
            using var evidence = File.OpenRead(report);
            var rip = JsonSerializer.Deserialize<PrnExportEvidence>(evidence, ReportOptions);
            if (rip is not { Layout: not null, CompletedRip: { Page: 1, LastProgress: not null }, StagedFile: not null } ||
                rip.OutputRoute != "FILE" || rip.RequestedPreset != job.Preset || rip.Settings != MaintopFileRip.Reference ||
                rip.Layout.JobId != job.JobId || !SamePath(rip.Layout.DocumentPath, doc) ||
                rip.Layout.PageWidthMm != page.PageWidthMm || rip.Layout.PageHeightMm != page.PageHeightMm ||
                rip.Raster != raster || rip.CompletedRip.ReturnedAt == default ||
                !MaintopDocumentWindow.ObserveRip(Path.GetFileName(doc), rip.CompletedRip.DocumentName, "1", rip.CompletedRip.LastProgress) ||
                rip.StagedFile != new PrnOutputFile(p.StagingPath, stream.Length, hash) || rip.StagedIdentity != id)
                return result with { CanRegenerate = false, Detail = "RIP 记录与作业或文件身份不符。" };
            result = result with { CompletedRip = true };
            if (staged && delivered) return result with { Detail = "目标同名冲突，请核对两个文件。" };
            if (p.Identity != id || p.Expected != new PrnOutputFile(target, stream.Length, hash))
                return result with { Detail = "发布意图缺失或与文件身份不符。" };
            return result with { CanRecover = inputs.IsSuccess };
        }
        catch (Exception ex) when (FileError(ex) || ex is JsonException or InvalidOperationException or KeyNotFoundException)
        { return result with { Detail = ex.Message }; }
    }

    // Existing rip.json files store the digest as { Value, ShortForm }. Sha256 has a private constructor.
    private static readonly JsonSerializerOptions ReportOptions = new() { Converters = { new DigestReader() } };
    private sealed class DigestReader : JsonConverter<Sha256>
    {
        public override Sha256 Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            using var value = JsonDocument.ParseValue(ref reader);
            return Sha256.Parse(value.RootElement.GetProperty("Value").GetString()!);
        }

        public override void Write(Utf8JsonWriter writer, Sha256 value, JsonSerializerOptions options) =>
            throw new NotSupportedException();
    }
}
