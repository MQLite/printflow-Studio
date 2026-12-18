using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using PrintFlow.App.ViewModels;
using PrintFlow.Domain.Results;
using PrintFlow.Infrastructure.Prn;
using PrintFlow.Infrastructure.Sqlite;
using PrintFlow.Tests.Fixtures;
using PrintFlow.Workflow.Prn;
using ResultUnit = PrintFlow.Domain.Results.Unit;

namespace PrintFlow.Tests.Integration.Persistence;

[Collection(SqliteCollection.Name)]
public sealed class ExternalPrnJobsTests : IDisposable
{
    private readonly TempDatabase _db = new();
    private readonly string _root = Directory.CreateTempSubdirectory("PrintFlowExternalJob-").FullName;
    private string JobRoot => Path.Combine(_root, "jobs");
    private string Target => Path.Combine(_root, "output.prn");
    private FileExternalTiffDraft Draft => new(Path.Combine(_root, "draft"));
    private ExternalPrnJobs Open() => new(new SqlitePrnJobRepository(_db.Factory), Draft, JobRoot);

    [Fact]
    public async Task Layout_uses_original_TIFF_through_workstation_import()
    {
        var layout = await ConfirmedLayout();
        var item = layout.Inputs.Single();
        var job = await Success(Open().SubmitAsync(Guid.NewGuid(), layout, Target, default));
        var path = await Success(Open().WithInputsAsync(job,
            (inputs, _) => Task.FromResult(OperationResult.Ok(inputs.Single().Path)), default));
        path.ShouldBe(item.SourcePath);
        Draft.InputPath(item).ShouldBe(item.SourcePath);
        Directory.GetFiles(_root, "*.tif", SearchOption.AllDirectories).ShouldBe([item.SourcePath]);
        Draft.Remove(item.Id);
        File.Exists(item.SourcePath).ShouldBeTrue();
    }

    [Fact]
    public async Task Named_submissions_reserve_once_across_restarts_and_competing_requests()
    {
        var layout = await ConfirmedLayout();
        var date = DateOnly.FromDateTime(DateTime.Now);
        var first = ExternalPrnName.Resolve(_root, "  ", date, []);
        ExternalPrnName.Resolve(_root, "", date, []).ShouldBe(first);
        File.WriteAllText(first, "existing");
        var requests = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
        var saved = await Task.WhenAll(requests.Append(requests[0]).Select(id =>
            Task.Run(() => Success(Open().SubmitNamedAsync(id, layout, _root, "", default)))));
        saved[0].JobId.ShouldBe(saved[3].JobId);
        var names = saved.Select(job => job.External!.TargetPath).Distinct().Order().ToArray();
        names.ShouldBe(new[] { 2, 3, 4 }.Select(n => first.Replace("#1.prn", $"#{n}.prn")));
        (await Success(Open().SubmitNamedAsync(Guid.NewGuid(), layout, _root, null, default)))
            .External!.TargetPath.ShouldBe(first.Replace("#1.prn", "#5.prn"));
        File.ReadAllText(first).ShouldBe("existing");
        var custom = await Success(Open().SubmitNamedAsync(Guid.NewGuid(), layout, _root, "订单A.PRN", default));
        custom.External!.TargetPath.ShouldBe(Path.Combine(_root, "订单A.prn"));
        (await Open().SubmitNamedAsync(Guid.NewGuid(), layout, _root, "订单a", default)).IsFailure.ShouldBeTrue();
        File.WriteAllText(Target, "");
        (await Open().SubmitNamedAsync(Guid.NewGuid(), layout, _root, "output", default)).IsFailure.ShouldBeTrue();
    }

    [Fact]
    public void Preview_scopes_numbers_to_local_date_and_folder_and_rejects_non_leaf_names()
    {
        DateOnly day = new(2026, 12, 15);
        var first = ExternalPrnName.Resolve(_root, null, day, []);
        Path.GetFileName(first).ShouldBe("15122026#1.prn");
        Path.GetFileName(ExternalPrnName.Resolve(_root, "", day.AddDays(1), [first])).ShouldBe("16122026#1.prn");
        Path.GetFileName(ExternalPrnName.Resolve(JobRoot, "", day, [first])).ShouldBe("15122026#1.prn");
        foreach (var name in new[] { "..", "../x", @"..\x", "CON", "nul.prn", "a:", "a?", ".prn", "a.", "x " })
            Should.Throw<ArgumentException>(() => ExternalPrnName.Resolve(_root, name, day, []));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rounded_width_uses_real_canvas_from_preview_through_job_replay(bool existingDraft)
    {
        string source = ProductionTiffFixture.Write(_root, new(PixelWidth: 4252, PixelHeight: 30));
        var draft = Draft;
        draft.Import([source]).ShouldBeEmpty();
        if (existingDraft)
        {
            var item = draft.Read().Single();
            var saved = new { item.Id, item.SourcePath, item.Sha256, item.Copies, WidthMm = 360, item.HeightMm, Confirmed = true };
            File.WriteAllText(Path.Combine(_root, "draft", "draft.json"), JsonSerializer.Serialize(new[] { saved }));
        }
        var vm = new ExternalTiffDraftViewModel(Draft);
        await vm.LoadAsync();
        var line = vm.Lines.Single();
        if (!existingDraft)
        {
            line.Width = "360";
            await vm.ConfirmCommand.ExecuteAsync(line);
        }
        vm.Rotation = TiffRotation.Original;
        vm.PaperWidth = "360";
        await vm.PreviewCommand.ExecuteAsync(null);
        vm.Layout.ShouldBeNull(); // A rounded-down width must not hide overflow.
        vm.PaperWidth = "570";
        await vm.PreviewCommand.ExecuteAsync(null);
        await vm.ConfirmLayoutCommand.ExecuteAsync(null);
        var layout = vm.ConfirmedLayout.ShouldNotBeNull();
        layout.Inputs.Single().WidthMm.ShouldBe(360);
        double actualWidth = 4252 * 25.4 / 300;
        layout.Layout.Placements.Single().WidthMm.ShouldBe(actualWidth);
        var job = await Success(Open().SubmitAsync(Guid.NewGuid(), layout, Target, default));
        var replay = await Success(PrnLayoutPlanner.PlanForWorkstationAsync(job));
        replay.Placements.Single().WidthMm.ShouldBe(actualWidth);
        var geometry = await Success(Open().WithInputsAsync(job,
            (inputs, _) => Task.FromResult(OperationResult.Ok(inputs.Single().Geometry)), default));
        geometry.WidthMm.ShouldBe(actualWidth);
    }

    [Fact]
    public async Task Reopened_job_holds_verified_originals_after_the_draft_is_removed()
    {
        var layout = await ConfirmedLayout();
        var item = layout.Inputs.Single();
        Guid request = Guid.NewGuid();
        var job = await Success(Open().SubmitAsync(request, layout, Target, default));
        Draft.Remove(item.Id);

        var reopened = Open();
        var replay = await Success(reopened.SubmitAsync(request, layout, Target, default));
        replay.JobId.ShouldBe(job.JobId);
        var failed = await reopened.WithInputsAsync<ResultUnit>(replay, (inputs, _) =>
        {
            string path = inputs.Single().Path;
            path.ShouldBe(item.SourcePath);
            Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ShouldBe(item.Sha256);
            Should.Throw<IOException>(() => File.WriteAllText(path, "overwrite"));
            Should.Throw<IOException>(() => File.Delete(path));
            return Task.FromResult(OperationResult.Fail<ResultUnit>(FailureCode.WorkspaceError, "workstation offline"));
        }, default);
        failed.IsFailure.ShouldBeTrue();

        string retryPath = await Success(reopened.WithInputsAsync(replay,
            (inputs, _) => Task.FromResult(OperationResult.Ok(inputs.Single().Path)), default));
        var bytes = File.ReadAllBytes(retryPath);
        bytes[^1] ^= 1;
        File.WriteAllBytes(retryPath, bytes);
        var changed = await reopened.WithInputsAsync<ResultUnit>(replay,
            (_, _) => throw new InvalidOperationException("Changed inputs reached the exporter."), default);
        changed.Failure.Code.ShouldBe(FailureCode.RevisionIntegrityMismatch);
        File.Delete(retryPath);
        var missing = await reopened.WithInputsAsync<ResultUnit>(replay,
            (_, _) => throw new InvalidOperationException("Missing input reached the exporter."), default);
        missing.Failure.Code.ShouldBe(FailureCode.OutputUnreadable);
    }

    [Fact]
    public async Task Concurrent_requests_share_one_snapshot_and_reject_conflicting_reuse()
    {
        var layout = await ConfirmedLayout();
        Guid request = Guid.NewGuid();
        var submissions = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ =>
            Task.Run(() => Success(Open().SubmitAsync(request, layout, Target, default)))));
        var jobId = submissions.Select(s => s.JobId).Distinct().Single();
        (await Success(Open().ListAsync(default))).Single().Job.JobId.ShouldBe(jobId);
        Directory.GetDirectories(JobRoot).Select(Path.GetFileName).Single().ShouldBe(jobId.ToString("N"));

        var conflict = await Open().SubmitAsync(request, layout, Path.Combine(_root, "different.prn"), default);
        conflict.Failure.Code.ShouldBe(FailureCode.PreconditionNotMet);
        (await Open().SubmitAsync(request, layout with { Rotation = TiffRotation.QuarterTurn }, Target, default))
            .IsFailure.ShouldBeTrue();
    }

    [Fact]
    public async Task A_changed_confirmation_or_changed_TIFF_leaves_no_job_or_partial_input()
    {
        var layout = await ConfirmedLayout();
        var item = layout.Inputs.Single();
        var invalid = layout with { Layout = layout.Layout with { HeightMm = layout.Layout.HeightMm + 10 } };
        (await Open().SubmitAsync(Guid.NewGuid(), invalid, Target, default)).IsFailure.ShouldBeTrue();
        var noDriver = layout with { Preset = layout.Preset with { DriverProfile = null } };
        (await Open().SubmitAsync(Guid.NewGuid(), noDriver, Target, default)).IsFailure.ShouldBeTrue();
        Draft.Confirm(item.Id, item.Copies + 1, item.WidthMm!.Value, item.HeightMm!.Value);
        (await Open().SubmitAsync(Guid.NewGuid(), layout, Target, default)).IsFailure.ShouldBeTrue();
        Draft.Confirm(item.Id, item.Copies, item.WidthMm.Value, item.HeightMm.Value);
        File.AppendAllText(item.SourcePath, "changed after confirmation");
        (await Open().SubmitAsync(Guid.NewGuid(), layout, Target, default)).IsFailure.ShouldBeTrue();
        (await Success(Open().ListAsync(default))).ShouldBeEmpty();
        if (Directory.Exists(JobRoot)) Directory.GetFileSystemEntries(JobRoot).ShouldBeEmpty();
    }

    [Fact]
    public async Task History_recovers_interrupted_capture_files_by_identity_and_preserves_replaced_files()
    {
        Guid job = Guid.NewGuid(), partial = Guid.NewGuid(), replaced = Guid.NewGuid();
        string folder = Directory.CreateDirectory(Path.Combine(JobRoot, job.ToString("N"), "inputs")).FullName;
        string interrupted = Path.Combine(folder, $"{partial:N}.tif");
        string replacement = Path.Combine(folder, $"{replaced:N}.tif");
        using (var journal = new ExternalPrnCaptureJournal(JobRoot, job, create: true))
        {
            using (var file = File.Create(interrupted))
            {
                journal.Track(partial, file.SafeFileHandle);
                file.Write(new byte[4096]);
            }
            using (var file = File.Create(replacement)) journal.Track(replaced, file.SafeFileHandle);
            // An active capture must survive a concurrent history refresh.
            (await Success(Open().ListAsync(default))).ShouldBeEmpty();
            File.Exists(interrupted).ShouldBeTrue();
        }
        string bystander = Path.Combine(folder, $"{Guid.NewGuid():N}.tif");
        File.WriteAllText(bystander, "unrelated");
        File.Move(replacement, replacement + ".original");
        File.WriteAllText(replacement, "replacement");
        (await Success(Open().ListAsync(default))).ShouldBeEmpty();
        File.Exists(interrupted).ShouldBeFalse();
        File.ReadAllText(replacement).ShouldBe("replacement");
        File.ReadAllText(bystander).ShouldBe("unrelated");
        Directory.EnumerateFiles(JobRoot, "*.capture").ShouldBeEmpty();
    }

    private async Task<ExternalTiffLayout> ConfirmedLayout()
    {
        string source = ProductionTiffFixture.Write(_root, new(PixelWidth: 120, PixelHeight: 60));
        var draft = Draft;
        draft.Import([source]).ShouldBeEmpty();
        var item = draft.Read().Single();
        draft.Confirm(item.Id, 2, item.WidthMm!.Value, item.HeightMm!.Value);
        var inputs = draft.Read();
        var preset = new PrnPreset(PrnDeviceProfile.Workstation.Name, DriverProfile: MaintopFileRip.Reference.Resolution);
        var layout = await Success(PrnLayoutPlanner.PlanExternalAsync(inputs, preset, TiffRotation.Original));
        return new(inputs, preset, TiffRotation.Original, layout);
    }

    private static async Task<T> Success<T>(Task<OperationResult<T>> task)
    {
        var result = await task;
        result.IsSuccess.ShouldBeTrue(result.ToString());
        return result.Value;
    }

    public void Dispose()
    {
        _db.Dispose();
        Directory.Delete(_root, recursive: true);
    }
}
