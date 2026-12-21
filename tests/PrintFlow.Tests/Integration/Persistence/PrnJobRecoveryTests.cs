using System.IO;
using System.Security.Cryptography;
using Dapper;
using PrintFlow.Domain.Files;
using PrintFlow.Domain.Results;
using PrintFlow.Infrastructure.Prn;
using PrintFlow.Infrastructure.Sqlite;
using PrintFlow.Tests.Fixtures;
using PrintFlow.Workflow.Ports;
using PrintFlow.Workflow.Prn;

namespace PrintFlow.Tests.Integration.Persistence;

[Collection(SqliteCollection.Name)]
public sealed class PrnJobRecoveryTests
{
    [Theory]
    [InlineData("missing evidence")]
    [InlineData("direct")]
    [InlineData("direct missing evidence")]
    [InlineData("staged")]
    [InlineData("legacy staged")]
    [InlineData("legacy moved")]
    [InlineData("moved")]
    [InlineData("replaced")]
    [InlineData("collision")]
    [InlineData("input changed")]
    public async Task External_inspection_rechecks_durable_FILE_evidence_before_recovery(string scenario)
    {
        using var h = new SessionServiceHarness();
        using var output = new TempWorkspace();
        var root = Path.Combine(h.Workspace.Root, "PrnJobs");
        var repo = new SqlitePrnJobRepository(h.Database.Factory);
        var draft = new FileExternalTiffDraft(Path.Combine(h.Workspace.Root, "draft"));
        var external = new ExternalPrnJobs(repo, draft, root);
        var inputs = new FilePrnJobInputs(h.FileWorkspace, new PrintFlow.Infrastructure.Delivery.WindowsDeliveryFileSystem(), root);
        var jobs = new PrnJobService(repo, new(new SqliteSessionRepository(h.Database.Factory), inputs), external);
        var source = ProductionTiffFixture.Write(output.Root, new(PixelWidth: 120, PixelHeight: 60));
        draft.Import([source]).ShouldBeEmpty();
        var item = draft.Read().Single();
        draft.Confirm(item.Id, 1, item.WidthMm!.Value, item.HeightMm!.Value);
        var preset = new PrnPreset("HS 3200 DTF", 50, DriverProfile: "V720x2400 8 Pass");
        var plan = (await PrnLayoutPlanner.PlanExternalAsync(draft.Read(), preset, TiffRotation.Original)).Value;
        var request = Guid.NewGuid();
        var target = Path.Combine(output.Root, "original.prn");
        var job = (await external.SubmitAsync(request, new(draft.Read(), preset, TiffRotation.Original, plan), target, default)).Value;
        var driver = new Driver(root, job, jobs);
        var publication = new PrnPublicationService(repo, jobs, driver, h.AutomationLeases, root, [h.Workspace.Root]);
        var id = Guid.NewGuid();
        string folder = PrnAttemptPaths.Folder(root, job.JobId, id);
        string stage = scenario switch
        {
            "direct" or "direct missing evidence" => target,
            "legacy staged" or "legacy moved" => PrnAttemptPaths.LegacyStaging(folder, job.JobId),
            _ => PrnAttemptPaths.LegacyPartial(target, id)
        };
        string doc = Path.Combine(folder, $"PF-{id:N}.tpf");
        Directory.CreateDirectory(folder);
        Directory.CreateDirectory(Path.GetDirectoryName(stage)!);
        File.WriteAllText(Path.Combine(root, job.JobId.ToString("N"), "publish.lock"), "");
        var pending = new PrnPublication(id, job.JobId, stage, target);
        (await repo.BeginPublicationAsync(pending, default)).IsSuccess.ShouldBeTrue();
        int cols = (int)((decimal)plan.PageWidthMm * 720 / 25.4m), rows = (int)((decimal)plan.HeightMm * 2400 / 25.4m);
        int stride = ((cols + 15) / 16) * 4;
        using (var writer = new BinaryWriter(File.Create(stage)))
        {
            int[] header = [0x74667966, 720, 2400, stride, rows, cols,
                BitConverter.SingleToInt32Bits((float)(cols * 0.0254 / 720)), 5, 2, 8, 1, 0];
            foreach (int word in header) writer.Write(word);
            writer.BaseStream.SetLength(48 + (long)stride * rows * 5);
        }
        var file = new PrnOutputFile(stage, new FileInfo(stage).Length, Sha256.FromBytes(SHA256.HashData(File.ReadAllBytes(stage))));
        using (var read = File.OpenRead(stage))
            pending = pending with { Identity = PrintFlow.Infrastructure.Delivery.WindowsDeliveryNative.Identity(read.SafeFileHandle),
                Expected = file with { Path = target } };
        if (scenario is not ("missing evidence" or "direct missing evidence"))
        {
            var rip = new PrnExportEvidence(new(job.JobId, doc, plan.PageWidthMm, plan.HeightMm, []), preset,
                MaintopFileRip.Reference, "FILE", new(Path.GetFileName(doc), 1, "正在发送打印数据... 93% OK", DateTimeOffset.UtcNow),
                new(cols, rows, stride, 5), file, pending.Identity!);
            File.WriteAllText(Path.Combine(folder, "rip.json"), System.Text.Json.JsonSerializer.Serialize(rip));
            (await repo.SavePublishIntentAsync(pending, default)).IsSuccess.ShouldBeTrue();
        }
        (await repo.FlagPublicationAsync(pending, "interrupted")).IsSuccess.ShouldBeTrue();
        using (var writer = File.Open(stage, FileMode.Open, FileAccess.Write, FileShare.Read))
        {
            var busy = (await publication.InspectAsync(request, default)).Value;
            busy.CanRegenerate.ShouldBeFalse();
            busy.CanRecover.ShouldBeFalse();
            (await publication.ExportAsync(request, target, default, id)).IsFailure.ShouldBeTrue();
        }
        if (scenario is "moved" or "legacy moved") File.Move(stage, target);
        if (scenario == "legacy moved") Directory.Delete(Path.GetDirectoryName(stage)!);
        if (scenario == "collision") File.Copy(stage, target);
        if (scenario == "replaced") { File.Move(stage, stage + ".old"); File.Copy(stage + ".old", stage); }
        if (scenario == "input changed")
            File.AppendAllText((await jobs.AcquireInputsAsync(job.JobId, default)).Value.Single().Path, "changed");
        var history = new PrintFlow.App.ViewModels.ExternalTiffDraftViewModel(draft, jobs: external, publication: publication);
        await history.RefreshHistoryCommand.ExecuteAsync(null);
        history.CanInspect.ShouldBeTrue();
        history.CanRetry.ShouldBeFalse();
        history.CanRecover.ShouldBeFalse();
        await history.InspectCommand.ExecuteAsync(null);
        var check = history.Inspection.ShouldNotBeNull();
        history.InspectionText.ShouldContain(stage);
        history.InspectionText.ShouldContain(file.Sha256.Value);
        history.CanRecover.ShouldBe(check.CanRecover);
        history.CanRetry.ShouldBe(check.CanRegenerate);
        check.Raster.ShouldBe(new(cols, rows, stride, 5), check.Detail);
        check.Sha256.ShouldBe(file.Sha256.Value);
        check.CanRecover.ShouldBe(scenario is "direct" or "staged" or "moved" or "legacy staged" or "legacy moved", check.Detail);
        check.CanRegenerate.ShouldBe(scenario == "missing evidence");
        if (scenario == "direct missing evidence")
        {
            check.Detail.ShouldNotBeNull().ShouldContain("请勿重复生成");
            check.CompletedRip.ShouldBeFalse();
            (await publication.ExportAsync(request, target, default, id)).IsFailure.ShouldBeTrue();
            File.Exists(target).ShouldBeTrue();
            driver.Calls.ShouldBe(0);
            return;
        }
        if (scenario == "missing evidence")
        {
            check.CompletedRip.ShouldBeFalse();
            check.HasIntent.ShouldBeFalse();
            (await publication.RecoverAsync(request, id, default)).IsFailure.ShouldBeTrue();
            var retry = (await publication.ExportAsync(request, target, default, id)).Value;
            retry.StagingPath.ShouldNotBe(stage);
            retry.Outcome.ShouldBe(PrnAttemptOutcome.Exported);
            File.Exists(stage).ShouldBeTrue();
            driver.Calls.ShouldBe(1);
            return;
        }
        if (check.CanRecover)
        {
            await Task.WhenAll(history.RecoverCommand.ExecuteAsync(null), history.RecoverCommand.ExecuteAsync(null));
            history.History.Single().Item.Progress.Attempts.Single().Outcome.ShouldBe(PrnAttemptOutcome.Exported, history.Message);
            history.CanRecover.ShouldBeFalse();
            (await publication.RecoverAsync(request, id, default)).IsFailure.ShouldBeTrue();
            Directory.GetFiles(output.Root, "*.prn").ShouldBe([target]);
            File.Exists(stage).ShouldBe(scenario == "direct");
        }
        else
        {
            var result = await publication.RecoverAsync(request, id, default);
            result.Value.Outcome.ShouldBe(PrnAttemptOutcome.NeedsReview);
            File.Exists(stage).ShouldBeTrue();
        }
        driver.Calls.ShouldBe(0);
    }

    [Theory]
    [InlineData(300)]
    [InlineData(150)]
    public async Task External_retry_keeps_linked_files_after_draft_removal_and_publication(int dpi)
    {
        using var h = new SessionServiceHarness();
        using var output = new TempWorkspace();
        var root = Path.Combine(h.Workspace.Root, "PrnJobs");
        var repo = new SqlitePrnJobRepository(h.Database.Factory);
        var draft = new FileExternalTiffDraft(Path.Combine(h.Workspace.Root, "draft"));
        var external = new ExternalPrnJobs(repo, draft, root);
        var inputs = new FilePrnJobInputs(h.FileWorkspace, new PrintFlow.Infrastructure.Delivery.WindowsDeliveryFileSystem(), root);
        var jobs = new PrnJobService(repo, new(new SqliteSessionRepository(h.Database.Factory), inputs), external);
        var source = ProductionTiffFixture.Write(output.Root, new(PixelWidth: 120, PixelHeight: 60, Dpi: (uint)dpi));
        var original = File.ReadAllBytes(source);
        draft.Import([source]).ShouldBeEmpty();
        var item = draft.Read().Single();
        draft.Confirm(item.Id, 2, 120 * 25.4 / 300, 60 * 25.4 / 300);
        var preset = new PrnPreset("HS 3200 DTF", DriverProfile: "V720x2400 8 Pass");
        var plan = await PrnLayoutPlanner.PlanExternalAsync(draft.Read(), preset, TiffRotation.QuarterTurn);
        var request = Guid.NewGuid();
        var destination = Directory.CreateDirectory(Path.Combine(output.Root, "destination")).FullName;
        var target = Path.Combine(destination, "external.prn");
        var submission = await external.SubmitAsync(request, new(draft.Read(), preset, TiffRotation.QuarterTurn, plan.Value),
            target, default);
        submission.IsSuccess.ShouldBeTrue(submission.ToString());
        var job = submission.Value;
        var linked = (await jobs.AcquireInputsAsync(job.JobId, default)).Value.Single().Path;
        (linked == source).ShouldBe(dpi == 300);
        File.ReadAllBytes(source).ShouldBe(original);
        draft.Remove(item.Id);
        if (dpi != 300) File.Delete(source);
        var driver = new Driver(root, job, jobs);
        var publication = new PrnPublicationService(repo, jobs, driver, h.AutomationLeases, root.Replace('\\', '/'), [h.Workspace.Root]);
        Directory.Delete(destination);
        var failed = (await publication.ExportAsync(request, target, default)).Value;
        failed.Outcome.ShouldBe(PrnAttemptOutcome.Failed);
        File.Exists(linked).ShouldBeTrue();
        (await publication.ExportAsync(request, Path.Combine(output.Root, "other.prn"), default, failed.AttemptId))
            .IsFailure.ShouldBeTrue();
        Directory.CreateDirectory(destination);
        var clicks = await Task.WhenAll(publication.ExportAsync(request, target, default, failed.AttemptId),
            publication.ExportAsync(request, target, default, failed.AttemptId));
        clicks[0].Value.ShouldBe(clicks[1].Value);
        clicks[0].Value.Outcome.ShouldBe(PrnAttemptOutcome.Exported);
        driver.Stage.ShouldBe(target);
        failed.StagingPath.ShouldBe(target);
        Directory.GetFiles(destination).ShouldBe([target]);
        File.ReadAllBytes(target).ShouldBe(Fixture.Bytes);
        File.Exists(linked).ShouldBeTrue();
        (await jobs.AcquireInputsAsync(job.JobId, default)).Value.Single().Path.ShouldBe(linked);
        var history = (await external.ListAsync(default)).Value.Single();
        history.Progress.Attempts.ShouldBe([failed, clicks[0].Value]);
        history.Progress.Placements.ShouldBe(plan.Value.Placements);
        driver.Calls.ShouldBe(1);
    }

    [Fact]
    public async Task Double_click_and_restart_return_one_attempt_and_one_file()
    {
        using var f = await Fixture.Create();
        var clicks = await Task.WhenAll(f.Export(), f.Export());
        clicks[0].ShouldBe(clicks[1]);
        var finished = clicks[0];
        finished.Outcome.ShouldBe(PrnAttemptOutcome.Exported, finished.Detail);
        finished.FinalFile!.Sha256.ShouldBe(Fixture.Hash);
        File.ReadAllBytes(f.Target).ShouldBe(Fixture.Bytes);
        f.Exporter.Stage.ShouldBe(f.Target);
        Directory.GetFiles(f.Destination.Root).ShouldBe([f.Target]);
        finished.StagingPath.ShouldBe(f.Target);
        File.Exists(f.Input).ShouldBeFalse();
        File.Exists(f.Source).ShouldBeTrue();
        (await f.Export()).ShouldBe(finished);
        f.Exporter.Calls.ShouldBe(1);
        var progress = await f.Progress();
        progress.Status.ShouldBe(PrnJobStatus.Exported);
        progress.Placements.Count.ShouldBe(1);
        progress.Attempts.ShouldBe([finished]);
    }

    [Theory]
    [InlineData("stage")]
    [InlineData("final")]
    [InlineData("identical foreign final")]
    [InlineData("identical foreign stage")]
    [InlineData("wrong bytes")]
    [InlineData("writer")]
    [InlineData("missing")]
    [InlineData("both")]
    [InlineData("stale approval")]
    public async Task Restart_uses_persisted_identity_and_never_restarts_RIP(string window)
    {
        using var f = await Fixture.Create();
        // Fail the DB commit after verification. SQLite rolls back the outcome and leaves
        // the independently committed intent available to the next service instance.
        f.Sql("CREATE TRIGGER crash BEFORE INSERT ON PrnExportAttempt BEGIN SELECT RAISE(ABORT,'crash after verification'); END");
        var stopped = await f.Service().ExportAsync(f.Request, f.Target, default);
        stopped.IsFailure.ShouldBeTrue();
        stopped.Failure.Code.ShouldBe(FailureCode.PersistenceError);
        f.Sql("DROP TRIGGER crash");
        File.ReadAllBytes(f.Target).ShouldBe(Fixture.Bytes);
        string stage = window is "stage" or "identical foreign stage" or "both" or "stale approval"
            ? f.RestoreLegacyStage() : f.Target;
        if (window.StartsWith("identical foreign"))
        {
            string path = window.EndsWith("stage") ? stage : f.Target;
            File.Move(path, path + ".original");
            File.WriteAllBytes(path, Fixture.Bytes);
        }
        if (window == "both") File.WriteAllBytes(f.Target, Fixture.Bytes);
        if (window == "wrong bytes") File.WriteAllBytes(stage, [1, 2, 3, 4]);
        if (window == "missing") File.Move(stage, stage + ".removed");
        if (window == "stale approval")
        {
            File.SetAttributes(f.Input, FileAttributes.Normal);
            File.AppendAllText(f.Input, "changed");
        }
        using var writer = window == "writer" ? File.Open(stage, FileMode.Open, FileAccess.Write, FileShare.Read) : null;
        (await f.Service().RecoverPendingAsync(default)).IsSuccess.ShouldBeTrue();
        var progress = await f.Progress();
        var attempt = progress.Attempts.Single();
        var expected = window switch {
            "stage" or "final" => PrnAttemptOutcome.Exported,
            "both" or "stale approval" => PrnAttemptOutcome.Failed,
            _ => PrnAttemptOutcome.NeedsReview
        };
        attempt.Outcome.ShouldBe(expected, attempt.Detail);
        if (expected == PrnAttemptOutcome.NeedsReview) progress.Status.ShouldBe(PrnJobStatus.NeedsReview);
        if (File.Exists(f.Target) && window != "writer")
            File.ReadAllBytes(f.Target).ShouldBe(window == "wrong bytes" ? new byte[] { 1, 2, 3, 4 } : Fixture.Bytes);
        if (window == "both") File.Exists(stage).ShouldBeFalse();
        if (window == "stale approval") File.Exists(f.Input).ShouldBeTrue();
        if (expected == PrnAttemptOutcome.NeedsReview) File.Exists(f.Input).ShouldBeTrue();
        if (window == "writer")
        {
            writer!.Dispose();
            (await f.Service().RecoverPendingAsync(default)).IsSuccess.ShouldBeTrue();
            (await f.Progress()).Status.ShouldBe(PrnJobStatus.Exported);
        }
        f.Exporter.Calls.ShouldBe(1);
    }

    [Theory]
    [InlineData("collision", PrnAttemptOutcome.Failed)]
    [InlineData("cancel", PrnAttemptOutcome.Cancelled)]
    [InlineData("disk full", PrnAttemptOutcome.Failed)]
    [InlineData("unknown RIP", PrnAttemptOutcome.NeedsReview)]
    [InlineData("delayed output", PrnAttemptOutcome.NeedsReview)]
    [InlineData("wrong document", PrnAttemptOutcome.NeedsReview)]
    [InlineData("replaced after RIP", PrnAttemptOutcome.NeedsReview)]
    public async Task Only_an_explicit_retry_uses_a_new_attempt_and_preserves_originals(string fault, PrnAttemptOutcome outcome)
    {
        using var f = await Fixture.Create();
        if (fault == "collision") File.WriteAllBytes(f.Target, [9,8,7]);
        f.Exporter.Fault = fault;
        var failed = await f.Export();
        failed.Outcome.ShouldBe(outcome, failed.Detail);
        (await f.Export()).AttemptId.ShouldBe(failed.AttemptId);
        if (fault == "collision") File.ReadAllBytes(f.Target).ShouldBe(new byte[]{9,8,7});
        else if (fault is "unknown RIP" or "wrong document" or "replaced after RIP")
            File.ReadAllBytes(f.Target).ShouldBe(Fixture.Bytes);
        else File.Exists(f.Target).ShouldBeFalse();
        if (outcome == PrnAttemptOutcome.NeedsReview)
        {
            (await f.Service().ExportAsync(f.Request, f.Target, default, failed.AttemptId)).IsFailure.ShouldBeTrue();
            f.Exporter.Calls.ShouldBe(1);
        }
        f.Target = Path.Combine(f.Destination.Root, "retry.prn");
        f.Exporter.Fault = null;
        var retry = await f.Export(failed.AttemptId);
        retry.Outcome.ShouldBe(PrnAttemptOutcome.Exported, retry.Detail);
        retry.StagingPath.ShouldNotBe(failed.StagingPath);
        (await f.Export(failed.AttemptId)).ShouldBe(retry);
        (await f.Progress()).Attempts.Count.ShouldBe(2);
        if (fault == "collision") File.ReadAllBytes(Path.Combine(f.Destination.Root, "job.prn")).ShouldBe(new byte[]{9,8,7});
        if (fault is "unknown RIP" or "wrong document") File.Exists(failed.StagingPath).ShouldBeTrue();
    }

    [Fact]
    public async Task Full_database_before_intent_preserves_the_target_for_review()
    {
        using var f = await Fixture.Create();
        // A failed SQLite write is atomic even when the preceding RIP has completed.
        f.Sql("CREATE TRIGGER full BEFORE UPDATE OF FileIdentity ON PrnPublication BEGIN SELECT RAISE(ABORT,'simulated disk full'); END");
        var result = await f.Service().ExportAsync(f.Request, f.Target, default);
        result.Failure.Code.ShouldBe(FailureCode.PersistenceError);
        string oldStage = f.Exporter.Stage!;
        File.ReadAllBytes(oldStage).ShouldBe(Fixture.Bytes);
        oldStage.ShouldBe(f.Target);
        f.Sql("DROP TRIGGER full");
        (await f.Service().RecoverPendingAsync(default)).IsSuccess.ShouldBeTrue();
        var interrupted = (await f.Progress()).Attempts.Single();
        interrupted.Outcome.ShouldBe(PrnAttemptOutcome.NeedsReview);
        f.Target = Path.Combine(f.Destination.Root, "retry.prn");
        var retry = await f.Export(interrupted.AttemptId);
        retry.Outcome.ShouldBe(PrnAttemptOutcome.Exported, retry.Detail);
        retry.StagingPath.ShouldNotBe(oldStage);
        File.ReadAllBytes(oldStage).ShouldBe(Fixture.Bytes);
    }

    [Fact]
    public async Task Cannot_issue_another_RIP_while_the_published_identity_is_unresolved()
    {
        using var f = await Fixture.Create();
        f.Sql("CREATE TRIGGER crash BEFORE INSERT ON PrnExportAttempt BEGIN SELECT RAISE(ABORT,'crash'); END");
        (await f.Service().ExportAsync(f.Request, f.Target, default)).IsFailure.ShouldBeTrue();
        f.Sql("DROP TRIGGER crash");
        File.Move(f.Target, f.Target + ".other");
        File.WriteAllBytes(f.Target, Fixture.Bytes);
        var unknown = await f.Export();
        unknown.Outcome.ShouldBe(PrnAttemptOutcome.NeedsReview);
        (await f.Export(unknown.AttemptId)).Outcome.ShouldBe(PrnAttemptOutcome.NeedsReview);
        f.Exporter.Calls.ShouldBe(1);
    }

    [Fact]
    public async Task Cancellation_after_RIP_preserves_the_final_name_for_review()
    {
        using var f = await Fixture.Create();
        using var cancel = new CancellationTokenSource();
        f.Exporter.AfterRip = cancel.Cancel;
        var result = (await f.Service().ExportAsync(f.Request, f.Target, cancel.Token)).Value;
        result.Outcome.ShouldBe(PrnAttemptOutcome.NeedsReview, result.Detail);
        result.StagingPath.ShouldBe(f.Target);
        File.Exists(f.Input).ShouldBeTrue();
        File.Exists(f.Source).ShouldBeTrue();
        File.ReadAllBytes(f.Target).ShouldBe(Fixture.Bytes);
        (await f.Progress()).Attempts.Single().ShouldBe(result);
    }

    [Fact]
    public async Task Startup_retries_locked_input_cleanup_without_touching_unrelated_files_or_repeating_RIP()
    {
        using var f = await Fixture.Create();
        string sibling = Path.Combine(Path.GetDirectoryName(f.Input)!, "keep.tif");
        File.Copy(f.Input, sibling);
        using (File.Open(f.Input, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            (await f.Export()).Outcome.ShouldBe(PrnAttemptOutcome.Exported);
            File.Exists(f.Input).ShouldBeTrue();
        }
        string jobLock = Path.Combine(f.H.Workspace.Root, "PrnJobs", f.Job.ToString("N"), "publish.lock");
        using (File.Open(jobLock, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        {
            (await f.Service().RecoverPendingAsync(timeout.Token)).IsSuccess.ShouldBeTrue();
            File.Exists(f.Input).ShouldBeTrue();
        }
        (await f.Service().RecoverPendingAsync(default)).IsSuccess.ShouldBeTrue();
        File.Exists(f.Input).ShouldBeFalse();
        File.Exists(sibling).ShouldBeTrue();
        File.Exists(f.Source).ShouldBeTrue();
        File.ReadAllBytes(f.Target).ShouldBe(Fixture.Bytes);
        f.Exporter.Calls.ShouldBe(1);
    }

    [Fact]
    public async Task Deferred_cleanup_preserves_a_replacement_PRN_even_with_identical_bytes()
    {
        using var f = await Fixture.Create();
        string replacement = Path.Combine(f.Destination.Root, "replacement.prn");
        File.WriteAllBytes(replacement, Fixture.Bytes);
        f.Sql("CREATE TRIGGER crash BEFORE INSERT ON PrnExportAttempt BEGIN SELECT RAISE(ABORT,'crash'); END");
        (await f.Service().ExportAsync(f.Request, f.Target, default)).IsFailure.ShouldBeTrue();
        f.Sql("DROP TRIGGER crash");
        string stage = f.RestoreLegacyStage();
        File.WriteAllBytes(f.Target, [9]);
        using (File.OpenRead(f.Input))
        {
            (await f.Export()).Outcome.ShouldBe(PrnAttemptOutcome.Failed);
            File.Exists(stage).ShouldBeFalse();
            File.Move(replacement, stage);
        }
        (await f.Service().RecoverPendingAsync(default)).IsSuccess.ShouldBeTrue();
        File.ReadAllBytes(stage).ShouldBe(Fixture.Bytes);
        File.Exists(f.Input).ShouldBeFalse();
        File.ReadAllBytes(f.Target).ShouldBe(new byte[] { 9 });
        f.Exporter.Calls.ShouldBe(1);
    }

    [Fact]
    public async Task Protected_destination_is_rejected_before_RIP()
    {
        using var f = await Fixture.Create();
        var invalid = Path.Combine(f.H.Workspace.Root, "internal.prn");
        (await f.Service().ExportAsync(f.Request, invalid, default)).IsFailure.ShouldBeTrue();
        f.Exporter.Calls.ShouldBe(0);
        File.Exists(invalid).ShouldBeFalse();
    }

    [Fact]
    public async Task Busy_workstation_never_runs_RIP_and_allows_explicit_retry()
    {
        using var f = await Fixture.Create();
        var owner = (await f.H.AutomationLeases.TryAcquireAsync(null, default)).Value;
        PrnExportAttempt refused;
        try
        {
            refused = await f.Export();
            refused.Outcome.ShouldBe(PrnAttemptOutcome.Failed);
            refused.FailureReason.ShouldBe(PrnAttemptFailure.WorkstationUnavailable);
            (await f.Progress()).Attempts.Single().FailureReason.ShouldBe(refused.FailureReason);
            f.Exporter.Calls.ShouldBe(0);
        }
        finally { (await owner.ReleaseAsync(default)).IsSuccess.ShouldBeTrue(); }
        (await f.Export(refused.AttemptId)).Outcome.ShouldBe(PrnAttemptOutcome.Exported);
    }

    [Fact]
    public async Task Another_local_NTFS_volume_can_receive_the_RIP_directly_if_present()
    {
        using var f = await Fixture.Create();
        var other = DriveInfo.GetDrives().FirstOrDefault(d => d.DriveType == DriveType.Fixed && d.IsReady &&
            d.DriveFormat == "NTFS" && !string.Equals(d.Name, Path.GetPathRoot(f.Target), StringComparison.OrdinalIgnoreCase));
        if (other is null) return; // Single-volume workstations cannot exercise a real cross-volume target.
        var directory = Directory.CreateDirectory(Path.Combine(other.Name, $"PrintFlow-volume-check-{Guid.NewGuid():N}"));
        string target = Path.Combine(directory.FullName, "job.prn");
        try
        {
            new PrnExportFolder([f.H.Workspace.Root]).Check(directory.FullName).IsSuccess.ShouldBeTrue();
            var result = await f.Service().ExportAsync(f.Request, target, default);
            result.IsSuccess.ShouldBeTrue(result.ToString());
            result.Value.Outcome.ShouldBe(PrnAttemptOutcome.Exported, result.Value.Detail);
            f.Exporter.Stage.ShouldBe(target);
            File.ReadAllBytes(target).ShouldBe(Fixture.Bytes);
            directory.GetFiles().Single().FullName.ShouldBe(target);
        }
        finally
        {
            File.Delete(target);
            directory.Delete();
        }
    }

    private sealed class Fixture : IDisposable
    {
        internal static readonly byte[] Bytes = [4,3,2,1];
        internal static readonly Sha256 Hash = Sha256.FromBytes(SHA256.HashData(Bytes));
        internal readonly SessionServiceHarness H = new();
        internal readonly TempWorkspace Destination = new();
        internal Guid Request = Guid.NewGuid();
        internal Guid Job;
        internal string Input = null!, Source = null!, Target = null!;
        internal Driver Exporter = null!;
        internal static async Task<Fixture> Create()
        {
            var f = new Fixture();
            var jobs = PrnJobServiceTests.NewService(f.H);
            var flow = f.H.CreateService(photoshop: new SyntheticProductionTiffProcessor(f.H.FileWorkspace));
            var approved = await PrnJobServiceTests.ApprovedSize(f.H, flow, await PrnJobServiceTests.StartDesign(f.H, flow), 12);
            f.Source = f.H.FileWorkspace.ResolveAbsolute(approved.File);
            var draft = (await jobs.AddAsync(approved.Key, approved.ReviewId, 1, default)).Value;
            var job = (await jobs.SubmitAsync(f.Request, PrnJobMode.Sample, new("sample"), draft.Revision, default)).Value;
            f.Job = job.JobId;
            f.Input = (await jobs.AcquireInputsAsync(job.JobId, default)).Value.Single().Path;
            f.Exporter = new Driver(Path.Combine(f.H.Workspace.Root, "PrnJobs"), job, jobs);
            f.Target = Path.Combine(f.Destination.Root, "job.prn");
            return f;
        }

        internal PrnPublicationService Service() => new(new(H.Database.Factory), PrnJobServiceTests.NewService(H),
            Exporter, H.AutomationLeases, Path.Combine(H.Workspace.Root, "PrnJobs"), [H.Workspace.Root]);
        internal async Task<PrnExportAttempt> Export(Guid? after = null) =>
            (await Service().ExportAsync(Request, Target, default, after)).Value;
        internal async Task<PrnJobProgress> Progress() =>
            (await new SqlitePrnJobRepository(H.Database.Factory).GetProgressAsync(Job, default)).Value!;
        internal void Sql(string sql) { using var db = H.Database.Factory.Open(); db.Execute(sql); }
        internal string RestoreLegacyStage()
        {
            using var db = H.Database.Factory.Open();
            var id = Guid.Parse(db.QuerySingle<string>("SELECT AttemptId FROM PrnPublication WHERE Closed=0"));
            string stage = PrnAttemptPaths.LegacyPartial(Target, id);
            db.Execute("UPDATE PrnPublication SET StagingPath=@stage WHERE Closed=0", new { stage });
            File.Move(Target, stage);
            return stage;
        }
        public void Dispose() { H.Dispose(); Destination.Dispose(); }
    }

    private sealed class Driver(string root, PrnJobSnapshot job, PrnJobService jobs) : IMaintopPrnExporter
    {
        internal string? Fault, Stage;
        internal int Calls;
        internal Action? AfterRip;
        public async Task<OperationResult<PrnExportEvidence>> ExportAsync(Guid jobId, Guid attemptId, string outputPath,
            IWorkstationAutomationLease lease, CancellationToken ct)
        {
            Calls++;
            await Task.Yield();
            lease.IsActive.ShouldBeTrue();
            (await jobs.AcquireInputsAsync(jobId, ct)).IsSuccess.ShouldBeTrue();
            if (Fault is "cancel" or "disk full")
                return OperationResult.Fail<PrnExportEvidence>(Fault == "cancel" ? FailureCode.Cancelled : FailureCode.WorkspaceError,
                    Fault == "cancel" ? "User cancelled" : new IOException("Disk full", unchecked((int)0x80070070)).Message);
            string folder = PrnAttemptPaths.Folder(root, jobId, attemptId);
            string doc = Path.Combine(folder, $"PF-{attemptId:N}.tpf");
            Stage = outputPath;
            if (Fault == "delayed output")
            {
                Directory.CreateDirectory(folder);
                File.WriteAllText(PrnAttemptPaths.RipMarker(folder), "");
                return OperationResult.Fail<PrnExportEvidence>(FailureCode.OutputUnreadable, "RIP not yet visible");
            }
            File.WriteAllBytes(Stage, Fixture.Bytes);
            PrintFlow.Workflow.Delivery.DeliveryFileIdentity identity;
            using (var read = File.OpenRead(Stage))
                identity = PrintFlow.Infrastructure.Delivery.WindowsDeliveryNative.Identity(read.SafeFileHandle);
            if (Fault == "replaced after RIP")
            {
                File.Move(Stage, Stage + ".actual");
                File.WriteAllBytes(Stage, Fixture.Bytes);
            }
            if (Fault == "unknown RIP") return OperationResult.Fail<PrnExportEvidence>(FailureCode.OutputUnreadable, "RIP interrupted");
            AfterRip?.Invoke();
            return new PrnExportEvidence(new(jobId, doc, 570, 20, []), job.Preset, MaintopFileRip.Reference, "FILE",
                new(Fault == "wrong document" ? "other.tpf" : Path.GetFileName(doc), 1, "100%", DateTimeOffset.UtcNow),
                new(1,1,1,5), new(Stage, Fixture.Bytes.Length, Fixture.Hash), identity);
        }
        public Task<OperationResult<MaintopLayoutEvidence>> PrepareLayoutAsync(Guid jobId, IWorkstationAutomationLease lease,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
