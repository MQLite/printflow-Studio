using System.IO;
using System.Text.Json;
using PrintFlow.Domain.Results;
using PrintFlow.Infrastructure.Workspace;
using PrintFlow.Infrastructure.Automation;
using PrintFlow.Workflow.Ports;
using PrintFlow.Workflow.Prn;

namespace PrintFlow.Infrastructure.Prn;

public sealed class MaintopPrnExporter(PrnJobService jobs, IPrnJobRepository repository,
    IWorkstationAutomationLeaseManager leases, string jobRoot, DesktopOperationProgress? progress = null,
    IAutomationEvidenceSink? evidenceSink = null) : IMaintopPrnExporter
{
    private readonly DesktopOperationProgress _progress = progress ?? new();

    public Task<OperationResult<MaintopLayoutEvidence>> PrepareLayoutAsync(Guid jobId,
        IWorkstationAutomationLease lease, CancellationToken cancellationToken) =>
        _progress.TrackAsync("Maintop", "Layout", () =>
            WithDocumentAsync(jobId, Guid.NewGuid(), lease, (_, layout, _, _) => layout, cancellationToken));

    public Task<OperationResult<PrnExportEvidence>> ExportAsync(Guid jobId, Guid attemptId, string outputPath,
        IWorkstationAutomationLease lease, CancellationToken cancellationToken) =>
        _progress.TrackAsync("Maintop", "Prn", () =>
            WithDocumentAsync(jobId, attemptId, lease, (desktop, page, preset, token) =>
                MaintopFileRip.Export(desktop, page, preset, outputPath, token), cancellationToken));

    private async Task<OperationResult<T>> WithDocumentAsync<T>(Guid jobId, Guid attemptId, IWorkstationAutomationLease lease,
        Func<MaintopDocumentWindow, MaintopLayoutEvidence, PrnPreset, CancellationToken, T> finish,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(lease);
        var found = await repository.FindByIdAsync(jobId, cancellationToken);
        if (found.IsFailure) return found.Failure;
        if (found.Value is not { } job)
            return OperationResult.Fail<T>(FailureCode.PreconditionNotMet, "Unknown PRN job.");
        DesktopOperationProgress.Step("PlanLayout");
        var plan = await PrnLayoutPlanner.PlanForWorkstationAsync(job, cancellationToken);
        if (plan.IsFailure) return plan.Failure;
        DesktopOperationProgress.Step("AcquireInputs");
        // External submissions record their input paths and hashes. Verify them under the layout lease.
        if (job.Mode != PrnJobMode.ExternalTiff)
        {
            var copies = await jobs.AcquireInputsAsync(jobId, cancellationToken);
            if (copies.IsFailure) return copies.Failure;
        }
        var nested = await leases.TryAcquireAsync(lease, cancellationToken);
        if (nested.IsFailure) return nested.Failure;
        OperationResult<T> result;
        OperationResult<Unit> released;
        try
        {
            result = await jobs.WithVerifiedLayoutInputsAsync(jobId, (inputs, token) => Task.Run(() =>
                PrepareDocument(job, attemptId, plan.Value, inputs, nested.Value, finish, token), token), cancellationToken);
        }
        finally { released = await nested.Value.ReleaseAsync(CancellationToken.None); }
        return released.IsFailure ? released.Failure : result;
    }

    private OperationResult<T> PrepareDocument<T>(PrnJobSnapshot job, Guid attemptId, PrnLayout layout,
        IReadOnlyList<PrnJobInput> inputs, IWorkstationAutomationLease lease,
        Func<MaintopDocumentWindow, MaintopLayoutEvidence, PrnPreset, CancellationToken, T> finish, CancellationToken token)
    {
        string attempt = attemptId.ToString("N");
        string folder = PrnAttemptPaths.Folder(Path.GetFullPath(jobRoot), job.JobId, attemptId);
        string path = Path.Combine(folder, $"PF-{attempt}.tpf");
        string stage = "connect";
        MaintopDocumentWindow? desktop = null;
        var connection = new MaintopDocumentWindow.Connection();
        try
        {
            ReparsePointGuard.RefuseAncestry(path);
            Directory.CreateDirectory(folder);
            DesktopOperationProgress.Step("Connect");
            desktop = MaintopDocumentWindow.Connect(lease, token, connection);
            stage = "create independent document";
            // A too-small page silently scales imported TIFFs, even when their final orientation fits.
            double loadWidth = Math.Ceiling(Math.Max(layout.PageWidthMm, inputs.Max(i => i.Geometry.WidthMm))) + 1;
            double loadHeight = Math.Ceiling(Math.Max(layout.HeightMm, inputs.Max(i => i.Geometry.HeightMm))) + 1;
            DesktopOperationProgress.Step("CreatePage");
            desktop.Create(loadWidth, loadHeight);
            var byReview = inputs.ToDictionary(i => i.Geometry.ReviewId);
            int placed = 0;
            foreach (var p in layout.Placements)
            {
                var input = byReview[p.ReviewId];
                stage = $"place {p.ReviewId.Value}/{p.CopyNumber}";
                DesktopOperationProgress.Step("Place", $"{++placed}/{layout.Placements.Count} · {Path.GetFileName(input.Path)}");
                desktop.ImportAndPlace(input, p);
            }
            stage = "set final paper";
            DesktopOperationProgress.Step("SetPaper");
            desktop.SetPaper(layout.PageWidthMm, layout.HeightMm);
            stage = "save layout";
            DesktopOperationProgress.Step("SaveLayout");
            desktop.SaveAs(path);
            stage = "verify saved page and objects";
            DesktopOperationProgress.Step("VerifyLayout");
            var page = MaintopLayoutReadback.Read(path);
            var verified = MaintopLayoutReadback.Verify(inputs, job.Preset, layout, page.Width, page.Height, page.Objects, token);
            desktop.CheckDocument();
            if (verified.IsFailure) throw new InvalidDataException(verified.Failure.TechnicalDetail);
            stage = "reselect saved objects";
            DesktopOperationProgress.Step("SelectObjects");
            desktop.VerifyReselectedObjects(verified.Value);
            var evidence = new MaintopLayoutEvidence(job.JobId, path, page.Width, page.Height, verified.Value);
            using (var record = new FileStream(Path.Combine(folder, "readback.json"), FileMode.CreateNew, FileAccess.Write))
                JsonSerializer.Serialize(record, evidence);
            stage = "verified document handoff";
            return finish(desktop, evidence, job.Preset, token);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidDataException or UnauthorizedAccessException or
            InvalidOperationException or OperationCanceledException or TimeoutException or ArgumentException or
            System.Windows.Automation.ElementNotAvailableException or System.Runtime.InteropServices.COMException)
        {
            stage = desktop?.RipStage ?? stage;
            var context = new Dictionary<string, string> { ["jobId"] = job.JobId.ToString(),
                ["stage"] = stage, ["attemptDirectory"] = folder, ["documentWindow"] = desktop?.DocumentIdentity ?? "" };
            if (desktop is not null) context["monitor"] = desktop.Diagnostics;
            if (stage == "WaitRip" && ex is not OperationCanceledException && desktop?.ConfirmedOutput is { } output)
                context["stagingObservation"] = ObserveInterruptedOutput(output,
                    () => token.WaitHandle.WaitOne(250));
            if (stage == "connect" && ex is not OperationCanceledException)
                connection.RecordFailure(context, evidenceSink);
            if (File.Exists(path)) context["documentPath"] = path;
            var detail = $"{stage}: {ex.Message}";
            if (stage == "WaitRip" && desktop?.ConfirmedOutput is not null)
                detail += " 蒙泰可能仍在写入 PRN。请等待输出结束，在历史记录中选择「核验 PRN」，请勿重复生成。";
            try
            {
                ReparsePointGuard.RefuseAncestry(folder);
                if (Directory.Exists(folder))
                {
                    string report = Path.Combine(folder, "review.json");
                    using var stream = new FileStream(report, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                    JsonSerializer.Serialize(stream, new { job.JobId, stage, detail, document = path, context, layout });
                    context["reviewPath"] = report;
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                context["reviewWriteFailure"] = error.Message;
            }
            return OperationFailure.Create(ex is OperationCanceledException ? FailureCode.Cancelled : FailureCode.PreconditionNotMet,
                detail, context: context);
        }
    }

    // A driver may create the PRN after the monitoring error. Sample metadata only:
    // do not take a file lock or turn file growth into evidence of completion.
    internal static string ObserveInterruptedOutput(string path, Func<bool> waitOrCancelled)
    {
        var samples = new List<string>();
        try
        {
            for (int i = 0; i <= 6; i++)
            {
                if (i != 0 && waitOrCancelled()) break;
                ReparsePointGuard.RefuseAncestry(path);
                var file = new FileInfo(path);
                samples.Add(file.Exists ? file.Length.ToString(System.Globalization.CultureInfo.InvariantCulture) : "missing");
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            samples.Add(error.Message);
        }
        return $"intervalMs=250 bytes=[{string.Join(",", samples)}]";
    }
}
