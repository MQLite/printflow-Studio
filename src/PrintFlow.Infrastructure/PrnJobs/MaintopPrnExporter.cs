using System.IO;
using System.Text.Json;
using PrintFlow.Domain.Results;
using PrintFlow.Infrastructure.Workspace;
using PrintFlow.Workflow.Ports;
using PrintFlow.Workflow.Prn;

namespace PrintFlow.Infrastructure.Prn;

public sealed class MaintopPrnExporter(PrnJobService jobs, IPrnJobRepository repository,
    IWorkstationAutomationLeaseManager leases) : IMaintopPrnExporter
{
    public async Task<OperationResult<MaintopLayoutEvidence>> PrepareLayoutAsync(Guid jobId,
        IWorkstationAutomationLease lease, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(lease);
        var found = await repository.FindByIdAsync(jobId, cancellationToken);
        if (found.IsFailure) return found.Failure;
        if (found.Value is not { } job)
            return OperationResult.Fail<MaintopLayoutEvidence>(FailureCode.PreconditionNotMet, "Unknown PRN job.");
        var plan = await PrnLayoutPlanner.PlanForWorkstationAsync(job, cancellationToken);
        if (plan.IsFailure) return plan.Failure;
        var copies = await jobs.AcquireInputsAsync(jobId, cancellationToken);
        if (copies.IsFailure) return copies.Failure;
        var nested = await leases.TryAcquireAsync(lease, cancellationToken);
        if (nested.IsFailure) return nested.Failure;
        OperationResult<MaintopLayoutEvidence> result;
        OperationResult<Unit> released;
        try
        {
            result = await jobs.WithVerifiedLayoutInputsAsync(jobId, (inputs, token) => Task.Run(() =>
                PrepareDocument(job, plan.Value, inputs, nested.Value, token), token), cancellationToken);
        }
        finally { released = await nested.Value.ReleaseAsync(CancellationToken.None); }
        return released.IsFailure ? released.Failure : result;
    }

    internal static OperationResult<MaintopLayoutEvidence> PrepareDocument(PrnJobSnapshot job, PrnLayout layout,
        IReadOnlyList<PrnJobInput> inputs, IWorkstationAutomationLease lease, CancellationToken token)
    {
        string attempt = Guid.NewGuid().ToString("N");
        string folder = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(inputs[0].Path)!, "..", "layouts", attempt));
        string path = Path.Combine(folder, $"PF-{attempt}.tpf");
        string stage = "connect";
        MaintopDocumentWindow? desktop = null;
        try
        {
            ReparsePointGuard.RefuseAncestry(path);
            Directory.CreateDirectory(folder);
            desktop = MaintopDocumentWindow.Connect(lease, token);
            stage = "create independent document";
            // A too-small page silently scales imported TIFFs, even when their final orientation fits.
            double loadWidth = Math.Ceiling(Math.Max(layout.PageWidthMm, inputs.Max(i => i.Member.WidthMm))) + 1;
            double loadHeight = Math.Ceiling(Math.Max(layout.HeightMm, inputs.Max(i => i.Member.HeightMm))) + 1;
            desktop.Create(loadWidth, loadHeight);
            var byReview = inputs.ToDictionary(i => i.Member.ReviewId);
            foreach (var p in layout.Placements)
            {
                var input = byReview[p.ReviewId];
                stage = $"place {p.ReviewId.Value}/{p.CopyNumber}";
                desktop.ImportAndPlace(input, p);
            }
            stage = "set final paper";
            desktop.SetPaper(layout.PageWidthMm, layout.HeightMm);
            stage = "save layout";
            desktop.SaveAs(path);
            stage = "verify saved page and objects";
            var page = MaintopLayoutReadback.Read(path);
            var verified = MaintopLayoutReadback.Verify(inputs, job.Preset, layout, page.Width, page.Height, page.Objects, token);
            desktop.CheckDocument();
            if (verified.IsFailure) throw new InvalidDataException(verified.Failure.TechnicalDetail);
            stage = "reselect saved objects";
            desktop.VerifyReselectedObjects(verified.Value);
            var evidence = new MaintopLayoutEvidence(job.JobId, path, page.Width, page.Height, verified.Value);
            using var record = new FileStream(Path.Combine(folder, "readback.json"), FileMode.CreateNew, FileAccess.Write);
            JsonSerializer.Serialize(record, evidence);
            return evidence;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
            InvalidOperationException or OperationCanceledException or TimeoutException or ArgumentException or
            System.Windows.Automation.ElementNotAvailableException or System.Runtime.InteropServices.COMException)
        {
            var context = new Dictionary<string, string> { ["jobId"] = job.JobId.ToString(),
                ["stage"] = stage, ["documentWindow"] = desktop?.DocumentIdentity ?? "" };
            if (File.Exists(path)) context["documentPath"] = path;
            var detail = $"{stage}: {ex.Message}";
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
}
