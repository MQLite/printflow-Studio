using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using PrintFlow.App.Views;
using System.Security.Cryptography;
using PrintFlow.App.ViewModels;
using PrintFlow.Domain.Files;
using PrintFlow.Domain.Results;
using PrintFlow.Infrastructure.Delivery;
using PrintFlow.Infrastructure.Prn;
using PrintFlow.Infrastructure.Sqlite;
using PrintFlow.Tests.Fixtures;
using PrintFlow.Tests.Integration.Persistence;
using PrintFlow.Workflow.Delivery;
using PrintFlow.Workflow.Ports;
using PrintFlow.Workflow.Prn;

namespace PrintFlow.Tests.Integration.Ui;

[Collection(SqliteCollection.Name)]
public sealed class PrnJobUiTests
{
    [Fact]
    public async Task Confirm_twice_while_lease_is_busy_creates_one_retryable_job_and_opens_only_the_exported_file()
    {
        using SessionServiceHarness h = new();
        using TempWorkspace destination = new();
        var flow = h.CreateService(photoshop: new SyntheticProductionTiffProcessor(h.FileWorkspace));
        var a = await PrnJobServiceTests.ApprovedSize(h, flow, await PrnJobServiceTests.StartDesign(h, flow), 12);
        var jobs = PrnJobServiceTests.NewService(h);
        var root = Path.Combine(h.Workspace.Root, "PrnJobs");
        var repo = new SqlitePrnJobRepository(h.Database.Factory);
        var driver = new SyntheticDriver(root, repo, jobs);
        var publisher = new PrnPublicationService(repo, jobs, driver, h.AutomationLeases, root, [h.Workspace.Root]);
        var shell = new RecordingShell();
        var vm = new PrnLayoutViewModel(jobs, publisher, null, shell);
        await vm.SetContextAsync(a.Key.SessionId, a);
        await vm.AddSampleCommand.ExecuteAsync(null);
        await vm.PreviewSampleCommand.ExecuteAsync(null);
        vm.Preview.ShouldNotBeNull().Placements.Count.ShouldBe(1);
        vm.TargetPath = Path.Combine(destination.Root, "sample.prn");
        var held = (await h.AutomationLeases.TryAcquireAsync(null, default)).Value;
        try
        {
            await Task.WhenAll(vm.ConfirmCommand.ExecuteAsync(null), vm.ConfirmCommand.ExecuteAsync(null));
            vm.History.Count.ShouldBe(1);
            vm.SelectedJob.ShouldNotBeNull().Item.Progress.Attempts.Single().Outcome.ShouldBe(PrnAttemptOutcome.Failed);
            vm.Message.ShouldBe(vm["WorkstationUnavailable"]);
            driver.Calls.ShouldBe(0);
            vm.CanOpenFolder.ShouldBeFalse();
            vm.CanRetry.ShouldBeTrue();
        }
        finally { await held.ReleaseAsync(default); }
        await vm.RetryCommand.ExecuteAsync(null);
        vm.History.Single().Item.Progress.Attempts.Count.ShouldBe(2);
        vm.SelectedJob.ShouldNotBeNull().Item.Progress.Status.ShouldBe(PrnJobStatus.Exported, vm.SelectedJob?.Item.Progress.Attempts.Last().Detail);
        driver.Calls.ShouldBe(1);
        vm.CanRetry.ShouldBeFalse();
        vm.OpenFolderCommand.Execute(null);
        shell.Selected.ShouldBe(vm.TargetPath);
    }

    [Fact]
    public async Task Row_capacity_and_preview_follow_selection_and_leave_shared_sample_draft_intact()
    {
        using SessionServiceHarness h = new();
        using TempWorkspace destination = new();
        var flow = h.CreateService(photoshop: new SyntheticProductionTiffProcessor(h.FileWorkspace));
        var a = await PrnJobServiceTests.ApprovedSize(h, flow, await PrnJobServiceTests.StartDesign(h, flow), 12);
        var b = await PrnJobServiceTests.ApprovedSize(h, flow, await PrnJobServiceTests.StartDesign(h, flow), 12);
        var jobs = PrnJobServiceTests.NewService(h);
        var repo = new SqlitePrnJobRepository(h.Database.Factory);
        var root = Path.Combine(h.Workspace.Root, "PrnJobs");
        var publisher = new PrnPublicationService(repo, jobs, new SyntheticDriver(root, repo, jobs), h.AutomationLeases, root, [h.Workspace.Root]);
        var vm = new PrnLayoutViewModel(jobs, publisher, null, null);
        await vm.SetContextAsync(a.Key.SessionId, a);
        await vm.AddSampleCommand.ExecuteAsync(null);
        await vm.SetContextAsync(b.Key.SessionId, b);
        await vm.StartRowCommand.ExecuteAsync(null);
        vm.Preview.ShouldNotBeNull().Placements.Count.ShouldBeGreaterThan(1);
        vm.FillRow = false;
        vm.RowCopies = "9999";
        vm.PreviewRowCommand.Execute(null);
        vm.MaxCopies.ShouldNotBeNull();
        vm.CanConfirm.ShouldBeFalse();
        vm.RowCopies = "2";
        vm.PreviewRowCommand.Execute(null);
        var preview = vm.Preview.ShouldNotBeNull();
        preview.Placements.Count.ShouldBe(2);
        var left = preview.Placements[0].XMm;
        var last = preview.Placements[^1];
        var right = preview.PageWidthMm - last.XMm - last.WidthMm;
        Math.Abs(left - right).ShouldBeLessThanOrEqualTo(0.001);
        preview.HeightMm.ShouldBeGreaterThan(0);
        vm.TargetPath = Path.Combine(destination.Root, "row.prn");
        await vm.ConfirmCommand.ExecuteAsync(null);
        vm.History.Single().Item.Job.Mode.ShouldBe(PrnJobMode.ProductionRow);
        vm.History.Single().Item.Progress.Placements.ShouldBe(preview.Placements);
        vm.DraftMembers.Single().Member.Key.ShouldBe(a.Key);

        var reopened = new PrnLayoutViewModel(jobs, publisher, null, null);
        await reopened.SetContextAsync(a.Key.SessionId, a);
        reopened.History.ShouldBeEmpty();
        var line = reopened.DraftMembers.Single();
        line.Copies = "3";
        await reopened.SetCopiesCommand.ExecuteAsync(line);
        await reopened.PreviewSampleCommand.ExecuteAsync(null);
        reopened.Preview.ShouldNotBeNull().Placements.Count.ShouldBe(3);
        reopened.TargetPath = Path.Combine(destination.Root, "sample.prn");
        await reopened.ConfirmCommand.ExecuteAsync(null);
        reopened.History.Single().Item.Job.Mode.ShouldBe(PrnJobMode.Sample);
        await reopened.SetContextAsync(b.Key.SessionId, b);
        reopened.History.Single().Item.Job.Mode.ShouldBe(PrnJobMode.ProductionRow);
        reopened.CanOpenFolder.ShouldBeFalse(); // no shell was injected
    }


    [Theory]
    [InlineData("en", "Add to sample layout", "Create production row")]
    [InlineData("zh-CN", "加入样品拼版", "生成成品单排")]
    public async Task Approved_TIFF_completion_binds_both_localised_entry_commands_and_real_preview(string culture, string add, string row)
    {
        using OperatorCultureScope language = new(culture);
        using SessionServiceHarness h = new();
        var flow = h.CreateService(photoshop: new SyntheticProductionTiffProcessor(h.FileWorkspace));
        var a = await PrnJobServiceTests.ApprovedSize(h, flow, await PrnJobServiceTests.StartDesign(h, flow), 12);
        var jobs = PrnJobServiceTests.NewService(h);
        var repo = new SqlitePrnJobRepository(h.Database.Factory);
        var root = Path.Combine(h.Workspace.Root, "PrnJobs");
        var publisher = new PrnPublicationService(repo, jobs, new SyntheticDriver(root, repo, jobs), h.AutomationLeases, root, [h.Workspace.Root]);
        var prn = new PrnLayoutViewModel(jobs, publisher, null, null);
        var session = new SessionViewModel(flow, h.Previews, h.TiffReviews, new RecordingNavigation(),
            finalSave: new FinalSaveCoordinator(flow, FinalSaveFixtures.Delivery(h), "tester"), prnLayout: prn);
        session.Open((await flow.LoadAsync(a.Key.SessionId, default)).Value);
        await session.PreviewsLoaded;
        await session.FinalSaveFactsLoaded;
        await prn.ContextLoaded;
        session.ShowsPrnLayout.ShouldBeTrue();
        prn.HasApproval.ShouldBeTrue();
        await prn.AddSampleCommand.ExecuteAsync(null);
        await prn.StartRowCommand.ExecuteAsync(null);
        prn.TargetPath = @"C:\PrintFlow-Samples\production-row.prn";
        WpfRendering.RenderExpectingNoBindingErrors(() => new SessionScreenView { DataContext = session },
            new Size(1000, 700), tree =>
            {
                var buttons = tree.OfType<Button>().ToArray();
                var first = buttons.Single(b => AutomationProperties.GetAutomationId(b) == "Session.Prn.AddSample");
                var second = buttons.Single(b => AutomationProperties.GetAutomationId(b) == "Session.Prn.StartRow");
                first.Command.ShouldBeSameAs(prn.AddSampleCommand);
                second.Command.ShouldBeSameAs(prn.StartRowCommand);
                new ButtonAutomationPeer(first).GetName().ShouldBe(add);
                new ButtonAutomationPeer(second).GetName().ShouldBe(row);
                tree.OfType<PrnPreviewCanvas>().Single().Layout.ShouldBeSameAs(prn.Preview);
                return 0;
            });
        if (culture == "zh-CN" && Environment.GetEnvironmentVariable("PRINTFLOW_PRN_UI_CAPTURE") is { Length: > 0 } path)
            WpfRendering.CapturePng(() => new PrnLayoutView { DataContext = prn, FontSize = 16, FontFamily = new("Microsoft YaHei UI") },
                new Size(680, 760), path);
    }


    [Fact]
    public async Task Sample_from_other_sessions_opens_its_own_receipt_and_new_previews_require_a_fresh_target()
    {
        using SessionServiceHarness h = new();
        using TempWorkspace destination = new();
        var flow = h.CreateService(photoshop: new SyntheticProductionTiffProcessor(h.FileWorkspace));
        async Task<ApprovedArtifact> Make() =>
            await PrnJobServiceTests.ApprovedSize(h, flow, await PrnJobServiceTests.StartDesign(h, flow), 12);
        var a = await Make(); var b = await Make(); var c = await Make();
        var jobs = PrnJobServiceTests.NewService(h);
        var repo = new SqlitePrnJobRepository(h.Database.Factory);
        var root = Path.Combine(h.Workspace.Root, "PrnJobs");
        var pub = new PrnPublicationService(repo, jobs, new SyntheticDriver(root, repo, jobs), h.AutomationLeases, root, [h.Workspace.Root]);
        var shell = new RecordingShell();
        var vm = new PrnLayoutViewModel(jobs, pub, null, shell);
        await vm.SetContextAsync(c.Key.SessionId, c);
        await vm.StartRowCommand.ExecuteAsync(null);
        var oldTarget = Path.Combine(destination.Root, "old-row.prn");
        vm.TargetPath = oldTarget;
        await vm.ConfirmCommand.ExecuteAsync(null);
        vm.RecordedTarget.ShouldBe(oldTarget);
        await vm.StartRowCommand.ExecuteAsync(null);
        vm.TargetPath.ShouldBeEmpty();
        await vm.SetContextAsync(a.Key.SessionId, a);
        await vm.AddSampleCommand.ExecuteAsync(null);
        await vm.SetContextAsync(b.Key.SessionId, b);
        await vm.AddSampleCommand.ExecuteAsync(null);
        await vm.SetContextAsync(c.Key.SessionId, c);
        vm.TargetPath.ShouldBe(oldTarget);
        await vm.PreviewSampleCommand.ExecuteAsync(null);
        vm.TargetPath.ShouldBeEmpty();
        vm.DraftMembers.Select(l => l.Label).Distinct().Count().ShouldBe(2);
        vm.Legend.Distinct().Count().ShouldBe(2);
        var samplePath = Path.Combine(destination.Root, "fresh-sample.prn");
        vm.TargetPath = samplePath;
        await vm.ConfirmCommand.ExecuteAsync(null);
        vm.History.Single().Item.Job.Mode.ShouldBe(PrnJobMode.ProductionRow);
        vm.ShowsExternalResult.ShouldBeTrue();
        vm.SelectedJob.ShouldNotBeNull().Item.Job.Mode.ShouldBe(PrnJobMode.Sample);
        vm.RecordedTarget.ShouldBe(samplePath);
        vm.OpenFolderCommand.Execute(null);
        shell.Selected.ShouldBe(samplePath);
        await vm.SetContextAsync(a.Key.SessionId, a);
        vm.ShowsExternalResult.ShouldBeFalse();
        vm.History.Single().Item.Job.Mode.ShouldBe(PrnJobMode.Sample);
    }

    [Fact]
    public async Task Refresh_outside_the_sample_member_sessions_reads_the_original_receipt_after_another_page_retries()
    {
        using SessionServiceHarness h = new();
        using TempWorkspace destination = new();
        var flow = h.CreateService(photoshop: new SyntheticProductionTiffProcessor(h.FileWorkspace));
        async Task<ApprovedArtifact> Make() =>
            await PrnJobServiceTests.ApprovedSize(h, flow, await PrnJobServiceTests.StartDesign(h, flow), 12);
        var a = await Make(); var b = await Make(); var c = await Make();
        var jobs = PrnJobServiceTests.NewService(h);
        var repo = new SqlitePrnJobRepository(h.Database.Factory);
        var root = Path.Combine(h.Workspace.Root, "PrnJobs");
        var publisher = new PrnPublicationService(repo, jobs, new SyntheticDriver(root, repo, jobs), h.AutomationLeases,
            root, [h.Workspace.Root]);
        var shell = new RecordingShell();
        var outside = new PrnLayoutViewModel(jobs, publisher, null, shell);
        await outside.SetContextAsync(a.Key.SessionId, a);
        await outside.AddSampleCommand.ExecuteAsync(null);
        await outside.SetContextAsync(b.Key.SessionId, b);
        await outside.AddSampleCommand.ExecuteAsync(null);
        await outside.SetContextAsync(c.Key.SessionId, c);
        await outside.PreviewSampleCommand.ExecuteAsync(null);
        outside.TargetPath = Path.Combine(destination.Root, "first.prn");
        var lease = (await h.AutomationLeases.TryAcquireAsync(null, default)).Value;
        try { await outside.ConfirmCommand.ExecuteAsync(null); }
        finally { await lease.ReleaseAsync(default); }
        var receipt = outside.SelectedJob.ShouldNotBeNull().Item.Job.RequestId;
        outside.CanRetry.ShouldBeTrue();

        var memberPage = new PrnLayoutViewModel(jobs, publisher, null, shell);
        await memberPage.SetContextAsync(a.Key.SessionId, a);
        var retriedPath = Path.Combine(destination.Root, "retry.prn");
        memberPage.TargetPath = retriedPath;
        await memberPage.RetryCommand.ExecuteAsync(null);
        memberPage.SelectedJob.ShouldNotBeNull().Item.Progress.Status.ShouldBe(PrnJobStatus.Exported);
        await outside.RefreshCommand.ExecuteAsync(null);
        var refreshed = outside.SelectedJob.ShouldNotBeNull().Item;
        refreshed.Job.RequestId.ShouldBe(receipt);
        refreshed.Progress.Status.ShouldBe(PrnJobStatus.Exported);
        outside.RecordedTarget.ShouldBe(retriedPath);
        outside.History.ShouldBeEmpty();
        outside.DisplayedJobs.Count.ShouldBe(1);
        outside.CanRetry.ShouldBeFalse();
        outside.OpenFolderCommand.Execute(null);
        shell.Selected.ShouldBe(retriedPath);
    }

    [Fact]
    public void History_shows_a_running_retry_ahead_of_the_previous_failure()
    {
        using OperatorCultureScope culture = new("zh-CN");
        var previous = new PrnExportAttempt(Guid.NewGuid(), PrnAttemptOutcome.Failed, "staging.prn", null,
            "lease not acquired", PrnAttemptFailure.WorkstationUnavailable);
        var job = new PrnJobSnapshot(Guid.NewGuid(), Guid.NewGuid(), PrnJobMode.Sample, new("HS 3200 DTF"), [], 1);
        var progress = new PrnJobProgress(PrnJobStatus.Exporting, [], [previous]);
        new PrnHistoryRow(new(job, progress, null)).Outcome.ShouldBe("正在导出 PRN");
    }
    [Fact]
    public void Preview_tracks_the_original_top_edge_after_counterclockwise_rotation()
    {
        var box = new Rect(100, 20, 50, 30);
        PrnPreviewCanvas.OriginalTopEdge(box, 0).ShouldBe(new Point(125, 20));
        PrnPreviewCanvas.OriginalTopEdge(box, 90).ShouldBe(new Point(100, 35));
    }


    [Fact]
    public async Task A_confirmed_export_finishes_for_its_original_session_after_navigation()
    {
        using SessionServiceHarness h = new();
        using TempWorkspace destination = new();
        var flow = h.CreateService(photoshop: new SyntheticProductionTiffProcessor(h.FileWorkspace));
        var a = await PrnJobServiceTests.ApprovedSize(h, flow, await PrnJobServiceTests.StartDesign(h, flow), 12);
        var b = await PrnJobServiceTests.ApprovedSize(h, flow, await PrnJobServiceTests.StartDesign(h, flow), 12);
        var jobs = PrnJobServiceTests.NewService(h);
        var repo = new SqlitePrnJobRepository(h.Database.Factory);
        var root = Path.Combine(h.Workspace.Root, "PrnJobs");
        var gate = new PausingPublisher(new PrnPublicationService(repo, jobs, new SyntheticDriver(root, repo, jobs),
            h.AutomationLeases, root, [h.Workspace.Root]));
        var vm = new PrnLayoutViewModel(jobs, gate, null, null);
        await vm.SetContextAsync(a.Key.SessionId, a);
        await vm.StartRowCommand.ExecuteAsync(null);
        var target = Path.Combine(destination.Root, "a.prn");
        vm.TargetPath = target;
        var confirm = vm.ConfirmCommand.ExecuteAsync(null);
        try
        {
            await gate.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await vm.SetContextAsync(b.Key.SessionId, b);
        }
        finally { gate.Resume.TrySetResult(); }
        await confirm;
        vm.History.ShouldBeEmpty();
        vm.SelectedJob.ShouldBeNull();
        vm.TargetPath.ShouldBeEmpty();
        await vm.SetContextAsync(a.Key.SessionId, a);
        vm.History.Single().Item.Progress.Status.ShouldBe(PrnJobStatus.Exported);
        vm.RecordedTarget.ShouldBe(target);
    }

    [Fact]
    public async Task Changed_approved_source_blocks_confirmation_and_names_the_affected_draft_member()
    {
        using SessionServiceHarness h = new();
        using TempWorkspace destination = new();
        var flow = h.CreateService(photoshop: new SyntheticProductionTiffProcessor(h.FileWorkspace));
        var a = await PrnJobServiceTests.ApprovedSize(h, flow, await PrnJobServiceTests.StartDesign(h, flow), 12);
        var jobs = PrnJobServiceTests.NewService(h);
        var repo = new SqlitePrnJobRepository(h.Database.Factory);
        var root = Path.Combine(h.Workspace.Root, "PrnJobs");
        var driver = new SyntheticDriver(root, repo, jobs);
        var vm = new PrnLayoutViewModel(jobs, new PrnPublicationService(repo, jobs, driver, h.AutomationLeases, root,
            [h.Workspace.Root]), null, null);
        await vm.SetContextAsync(a.Key.SessionId, a);
        await vm.AddSampleCommand.ExecuteAsync(null);
        await vm.PreviewSampleCommand.ExecuteAsync(null);
        var source = h.FileWorkspace.ResolveAbsolute(a.File);
        File.SetAttributes(source, FileAttributes.Normal);
        File.AppendAllText(source, "changed");
        vm.TargetPath = Path.Combine(destination.Root, "refused.prn");
        await vm.ConfirmCommand.ExecuteAsync(null);
        vm.Message.ShouldContain(a.File.FileName);
        vm.Message.ShouldContain(a.ReviewId.Value.ToString("N")[^8..]);
        driver.Calls.ShouldBe(0);
        File.Exists(vm.TargetPath).ShouldBeFalse();
    }

    private sealed class PausingPublisher(IPrnPublicationService wrapped) : IPrnPublicationService
    {
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<OperationResult<PrnExportAttempt>> ExportAsync(Guid requestId, string finalPath,
            CancellationToken token, Guid? retryAfter = null)
        {
            Started.TrySetResult();
            await Resume.Task;
            return await wrapped.ExportAsync(requestId, finalPath, token, retryAfter);
        }
        public Task<OperationResult<PrintFlow.Domain.Results.Unit>> RecoverPendingAsync(CancellationToken token) => wrapped.RecoverPendingAsync(token);
    }

    private sealed class RecordingShell : ICorrectionFolderShell
    {
        public string? Selected;
        public ShellDispatchResult Open(string absoluteFolder, string? preferredFileName, string? fallbackFileName)
        {
            Selected = Path.Combine(absoluteFolder, preferredFileName!);
            return new(true);
        }
    }

    private sealed class SyntheticDriver(string root, SqlitePrnJobRepository repo, PrnJobService jobs) : IMaintopPrnExporter
    {
        public int Calls;
        public async Task<OperationResult<PrnExportEvidence>> ExportAsync(Guid jobId, IWorkstationAutomationLease lease,
            CancellationToken cancellationToken, Guid? attemptId = null)
        {
            Calls++;
            (await jobs.AcquireInputsAsync(jobId, cancellationToken)).IsSuccess.ShouldBeTrue();
            var job = (await repo.FindByIdAsync(jobId, cancellationToken)).Value!;
            var folder = Path.Combine(root, jobId.ToString("N"), "layouts", attemptId!.Value.ToString("N"));
            var doc = Path.Combine(folder, $"PF-{attemptId:N}.tpf");
            var stage = Path.Combine(folder, "staging", $"{jobId:N}-{attemptId:N}.prn");
            Directory.CreateDirectory(Path.GetDirectoryName(stage)!);
            byte[] bytes = [4, 3, 2, 1];
            File.WriteAllBytes(stage, bytes);
            using var read = File.OpenRead(stage);
            return new PrnExportEvidence(new(jobId, doc, 570, 20, []), job.Preset, MaintopFileRip.Reference,
                "FILE", new(Path.GetFileName(doc), 1, "100%", DateTimeOffset.UtcNow), new(1, 1, 1, 5),
                new(stage, bytes.Length, Sha256.FromBytes(SHA256.HashData(bytes))),
                WindowsDeliveryNative.Identity(read.SafeFileHandle));
        }
        public Task<OperationResult<MaintopLayoutEvidence>> PrepareLayoutAsync(Guid jobId, IWorkstationAutomationLease lease,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
