using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using PrintFlow.Domain.Attempts;
using PrintFlow.Domain.Files;
using PrintFlow.Domain.Ids;
using PrintFlow.Domain.Outputs;
using PrintFlow.Domain.Results;
using PrintFlow.Domain.Revisions;
using PrintFlow.Domain.Reviews;
using PrintFlow.Domain.Sessions;
using PrintFlow.Infrastructure.Delivery;
using PrintFlow.Infrastructure.Prn;
using PrintFlow.Infrastructure.Sqlite;
using PrintFlow.Tests.Fixtures;
using PrintFlow.Workflow.Commands;
using PrintFlow.Workflow.Delivery;
using PrintFlow.Workflow.Prn;
using PrintFlow.Workflow.Services;

namespace PrintFlow.Tests.Integration.Persistence;

[Collection(SqliteCollection.Name)]
public sealed class PrnJobServiceTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly PrnPreset Preset = new("sample roll", 570, 10);

    [Fact]
    public async Task Restored_draft_distinguishes_equal_names_across_sessions_and_sums_only_the_same_approval()
    {
        using SessionServiceHarness h = new();
        var photoshop = new SyntheticProductionTiffProcessor(h.FileWorkspace);
        var workflow = h.CreateService(photoshop: photoshop);
        ApprovedArtifact first = await ApprovedSize(h, workflow, await StartDesign(h, workflow), 12);
        photoshop.Cmyk = [0x11, 0x92, 0x63, 0x04];
        ApprovedArtifact second = await ApprovedSize(h, workflow, await StartDesign(h, workflow), 12);
        first.File.FileName.ShouldBe(second.File.FileName);
        first.Key.SessionId.ShouldNotBe(second.Key.SessionId);
        first.ApprovedSha256.ShouldNotBe(second.ApprovedSha256);
        var service = NewService(h);
        await Success(service.AddAsync(first.Key, first.ReviewId, 2, Ct));
        await Success(service.AddAsync(second.Key, second.ReviewId, 4, Ct));
        PrnDraft added = await Success(service.AddAsync(first.Key, first.ReviewId, 3, Ct));

        PrnDraft restored = await Success(NewService(h).GetDraftAsync(Ct));

        restored.Revision.ShouldBe(added.Revision);
        restored.Members.Count.ShouldBe(2);
        AssertMember(restored.Members.Single(m => m.Key == first.Key), first, 5);
        AssertMember(restored.Members.Single(m => m.Key == second.Key), second, 4);

        var job = await Success(service.SubmitAsync(Guid.NewGuid(), PrnJobMode.Sample, Preset, restored.Revision, Ct));
        var copies = await Success(NewService(h).AcquireInputsAsync(job.JobId, Ct));
        foreach (var approved in new[] { first, second })
        {
            var copy = copies.Single(i => i.Member!.ReviewId == approved.ReviewId);
            Sha256.FromBytes(SHA256.HashData(File.ReadAllBytes(copy.Path))).ShouldBe(approved.ApprovedSha256);
        }
    }

    [Fact]
    public async Task Two_approved_sizes_of_one_design_keep_their_own_full_canvas_and_job_copy()
    {
        using SessionServiceHarness h = new();
        var workflow = h.CreateService(photoshop: new SyntheticProductionTiffProcessor(h.FileWorkspace));
        SessionId session = await StartDesign(h, workflow);
        ApprovedArtifact first = await ApprovedSize(h, workflow, session, 12);
        await Success(workflow.ExecuteAsync(session, new WorkflowCommand.Complete(), "tester", Ct));
        await Success(workflow.ExecuteAsync(session, new WorkflowCommand.AddAnotherSize(), "tester", Ct));
        ApprovedArtifact second = await ApprovedSize(h, workflow, session, 8);
        first.PhysicalWidthMm.ShouldNotBe(second.PhysicalWidthMm);
        var service = NewService(h);
        await Success(service.AddAsync(first.Key, first.ReviewId, 1, Ct));
        var draft = await Success(service.AddAsync(second.Key, second.ReviewId, 3, Ct));
        var job = await Success(service.SubmitAsync(Guid.NewGuid(), PrnJobMode.Sample, Preset, draft.Revision, Ct));

        var inputs = await Success(NewService(h).AcquireInputsAsync(job.JobId, Ct));

        inputs.Count.ShouldBe(2);
        inputs.Select(i => i.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count().ShouldBe(2);
        foreach (var approved in new[] { first, second })
        {
            var input = inputs.Single(i => i.Member!.Key == approved.Key);
            AssertMember(input.Member.ShouldNotBeNull(), approved, approved.Key == first.Key ? 1 : 3);
            string source = h.FileWorkspace.ResolveAbsolute(approved.File);
            string.Equals(input.Path, source, StringComparison.OrdinalIgnoreCase).ShouldBeFalse();
            input.Path.ShouldStartWith(Path.Combine(h.Workspace.Root, "PrnJobs") + Path.DirectorySeparatorChar);
            byte[] bytes = File.ReadAllBytes(input.Path);
            bytes.LongLength.ShouldBe(approved.ApprovedLength);
            Sha256.FromBytes(SHA256.HashData(bytes)).ShouldBe(approved.ApprovedSha256);
        }
        int published = 0;
        await Success(service.WithVerifiedInputsForPublishAsync(job.JobId, (verified, _) =>
        {
            verified.Select(i => i.Path).Order().ShouldBe(inputs.Select(i => i.Path).Order());
            published++;
            return Task.FromResult(OperationResult.Ok());
        }, Ct));
        published.ShouldBe(1);
    }

    [Fact]
    public async Task Concurrent_submit_and_restart_replay_return_one_snapshot_and_leave_the_next_draft_alone()
    {
        using SessionServiceHarness h = new();
        var workflow = h.CreateService(photoshop: new SyntheticProductionTiffProcessor(h.FileWorkspace));
        ApprovedArtifact approved = await ApprovedSize(h, workflow, await StartDesign(h, workflow), 12);
        var service = NewService(h);
        var draft = await Success(service.AddAsync(approved.Key, approved.ReviewId, 2, Ct));
        var request = Guid.NewGuid();
        var simultaneous = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<PrnJobSnapshot> Submit()
        {
            var instance = NewService(h);
            await simultaneous.Task;
            return await Success(instance.SubmitAsync(request, PrnJobMode.Sample, Preset, draft.Revision, Ct));
        }
        var submissions = new[] { Submit(), Submit() };
        simultaneous.SetResult();
        var jobs = await Task.WhenAll(submissions);
        jobs[0].JobId.ShouldBe(jobs[1].JobId);
        (await Success(service.GetDraftAsync(Ct))).Members.ShouldBeEmpty();

        var next = await Success(service.AddAsync(approved.Key, approved.ReviewId, 7, Ct));
        var replay = await Success(NewService(h).SubmitAsync(request, PrnJobMode.Sample, Preset, draft.Revision, Ct));
        replay.JobId.ShouldBe(jobs[0].JobId);
        replay.Preset.ShouldBe(Preset);
        replay.Members.Single().Copies.ShouldBe(2);
        (await service.SubmitAsync(request, PrnJobMode.ProductionRow, Preset, draft.Revision, Ct))
            .IsFailure.ShouldBeTrue();
        (await service.SubmitAsync(request, PrnJobMode.Sample, Preset, next.Revision, Ct)).IsFailure.ShouldBeTrue();
        (await Success(service.GetDraftAsync(Ct))).Members.Single().Copies.ShouldBe(7);
    }

    [Fact]
    public async Task Pending_rejected_and_invalidated_outputs_cannot_enter_the_draft()
    {
        using SessionServiceHarness h = new();
        var workflow = h.CreateService(photoshop: new SyntheticProductionTiffProcessor(h.FileWorkspace));
        SessionId id = await StartDesign(h, workflow);
        SessionStep pending = await ProduceSize(workflow, id, 12);
        var key = new ArtifactKey(id, ArtifactKind.ApprovedPrintTiff, pending.CurrentRevisionId!.Value.Value);
        var service = NewService(h);
        (await service.AddAsync(key, ReviewId.From(Guid.NewGuid()), 1, Ct)).IsFailure.ShouldBeTrue();
        await Success(workflow.ExecuteAsync(id, new WorkflowCommand.Reject(StepKind.PhotoshopOutput,
            pending.CurrentRevisionSha256!.Value, RejectionReason.DimensionIssue, "change size"), "tester", Ct));
        var rejected = (await Success(h.Repository.LoadAsync(id, Ct)))!.Reviews.Single(r => r.SubjectId == key.ArtifactId);
        (await service.AddAsync(key, rejected.Id, 1, Ct)).IsFailure.ShouldBeTrue();

        ApprovedArtifact approved = await ApprovedSize(h, workflow, await StartDesign(h, workflow), 12);
        await Success(workflow.ExecuteAsync(approved.Key.SessionId, new WorkflowCommand.ReturnToStep(
            StepKind.OriginalConfirmation), "tester", Ct));
        (await service.AddAsync(approved.Key, approved.ReviewId, 1, Ct)).IsFailure.ShouldBeTrue();
        (await Success(service.GetDraftAsync(Ct))).Members.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("submit")]
    [InlineData("acquire")]
    [InlineData("publish")]
    public async Task A_new_approval_for_unchanged_bytes_stops_the_queued_version_at_each_boundary(string boundary)
    {
        using SessionServiceHarness h = new();
        var workflow = h.CreateService(photoshop: new SyntheticProductionTiffProcessor(h.FileWorkspace));
        var service = NewService(h);
        ApprovedArtifact unchanged = await ApprovedSize(h, workflow, await StartDesign(h, workflow), 12);
        ApprovedArtifact stale = await ApprovedSize(h, workflow, await StartDesign(h, workflow), 12);
        await Success(service.AddAsync(unchanged.Key, unchanged.ReviewId, 1, Ct));
        var draft = await Success(service.AddAsync(stale.Key, stale.ReviewId, 1, Ct));
        Guid requestId = Guid.NewGuid();
        Guid jobId = Guid.Empty;
        if (boundary != "submit")
        {
            jobId = (await Success(service.SubmitAsync(requestId, PrnJobMode.Sample, Preset, draft.Revision, Ct))).JobId;
            if (boundary == "publish")
                await Success(service.AcquireInputsAsync(jobId, Ct));
        }
        SessionAggregate aggregate = (await Success(h.Repository.LoadAsync(stale.Key.SessionId, Ct)))!;
        var prior = aggregate.Reviews.Single(r => r.Id == stale.ReviewId);
        var replacement = prior with { Id = ReviewId.From(Guid.NewGuid()), DecidedAtUtc = prior.DecidedAtUtc.AddMinutes(1) };
        await Success(h.Repository.CommitAsync(SessionMutation.Empty(aggregate.Session) with { NewReviews = [replacement] }, Ct));
        (await service.AddAsync(stale.Key, stale.ReviewId, 1, Ct)).IsFailure.ShouldBeTrue();

        OperationFailure failure;
        if (boundary == "submit")
        {
            failure = (await service.SubmitAsync(requestId, PrnJobMode.Sample, Preset, draft.Revision, Ct)).Failure;
            (await Success(service.GetDraftAsync(Ct))).Revision.ShouldBe(draft.Revision);
        }
        else if (boundary == "acquire")
            failure = (await service.AcquireInputsAsync(jobId, Ct)).Failure;
        else
            failure = await PublicationRefused(service, jobId);
        failure.Context["sessionId"].ShouldBe(stale.Key.SessionId.ToString());
        failure.Context["outputId"].ShouldBe(stale.Key.ArtifactId.ToString());
        failure.Context["reviewId"].ShouldBe(stale.ReviewId.ToString());
        failure.Context["fileName"].ShouldBe(stale.File.FileName);
        if (boundary == "submit")
        {
            var repaired = await Success(service.RemoveAsync(stale.Key, stale.ReviewId, draft.Revision, Ct));
            var job = await Success(service.SubmitAsync(requestId, PrnJobMode.ProductionRow, Preset, repaired.Revision, Ct));
            job.Members.Single().Key.ShouldBe(unchanged.Key);
        }
    }

    [Theory]
    [InlineData("add")]
    [InlineData("acquire")]
    [InlineData("publish-source")]
    [InlineData("publish-copy")]
    [InlineData("publish-missing-copy")]
    public async Task Changed_source_or_job_copy_prevents_use_of_the_wrong_bytes(string boundary)
    {
        using SessionServiceHarness h = new();
        var workflow = h.CreateService(photoshop: new SyntheticProductionTiffProcessor(h.FileWorkspace));
        ApprovedArtifact approved = await ApprovedSize(h, workflow, await StartDesign(h, workflow), 12);
        var service = NewService(h);
        string path = h.FileWorkspace.ResolveAbsolute(approved.File);
        Guid jobId = Guid.Empty;
        if (boundary != "add")
        {
            var draft = await Success(service.AddAsync(approved.Key, approved.ReviewId, 1, Ct));
            jobId = (await Success(service.SubmitAsync(Guid.NewGuid(), PrnJobMode.Sample, Preset, draft.Revision, Ct))).JobId;
            if (boundary.StartsWith("publish", StringComparison.Ordinal))
            {
                var input = (await Success(service.AcquireInputsAsync(jobId, Ct))).Single();
                if (boundary != "publish-source")
                    path = input.Path;
            }
        }
        File.SetAttributes(path, FileAttributes.Normal);
        if (boundary == "publish-missing-copy")
            File.Delete(path);
        else
        {
            var bytes = File.ReadAllBytes(path);
            bytes[^1] ^= 0xff;
            File.WriteAllBytes(path, bytes);
        }

        if (boundary == "add")
        {
            (await service.AddAsync(approved.Key, approved.ReviewId, 1, Ct)).IsFailure.ShouldBeTrue();
            (await Success(service.GetDraftAsync(Ct))).Members.ShouldBeEmpty();
        }
        else if (boundary == "acquire")
            (await service.AcquireInputsAsync(jobId, Ct)).IsFailure.ShouldBeTrue();
        else
            await PublicationRefused(service, jobId);
        if (boundary == "publish-missing-copy")
            File.Exists(path).ShouldBeFalse();
    }

    [Fact]
    public async Task Legacy_TIFF_geometry_uses_verified_pixel_dimensions_and_the_resolution_of_each_axis()
    {
        using SessionServiceHarness h = new();
        var workflow = h.CreateService(photoshop: new SyntheticProductionTiffProcessor(h.FileWorkspace));
        ApprovedArtifact approved = await ApprovedSize(h, workflow, await StartDesign(h, workflow), 12);
        SessionAggregate aggregate = (await Success(h.Repository.LoadAsync(approved.Key.SessionId, Ct)))!;
        PrintOutput first = aggregate.Outputs.Single();
        var legacyId = Guid.NewGuid();
        var file = WorkspaceFileRef.Create(approved.File.RelativePath.Replace(
            approved.File.FileName, "legacy.tif", StringComparison.Ordinal), WorkspaceArea.Approved);
        string path = h.FileWorkspace.ResolveAbsolute(file);
        ProductionTiffFixture.WriteAt(path, new(PixelWidth: 120, PixelHeight: 45));
        SetTiffYResolution(path, 150);
        byte[] originalBytes = File.ReadAllBytes(path);
        var sha256 = Sha256.FromBytes(SHA256.HashData(originalBytes));
        var facts = new FileFacts(ImageFormat.Tiff, originalBytes.LongLength, sha256, null, null, null, null,
            ColourMode.Cmyk, false);
        var twin = Revision.Create(RevisionId.From(legacyId), first.SessionId, first.SourceRevisionId,
            OperationKind.PhotoshopOutput, file, facts, h.Clock.GetUtcNow());
        var attempt = ProcessingAttempt.Start(AttemptId.From(Guid.NewGuid()), first.SessionId, StepKind.PhotoshopOutput,
            first.SourceRevisionId, OperationKind.PhotoshopOutput, "legacy", h.Clock.GetUtcNow())
            .Succeed(twin.Id, h.Clock.GetUtcNow());
        var review = ReviewDecision.Approve(ReviewId.From(Guid.NewGuid()), first.SessionId, StepKind.PhotoshopOutput,
            ReviewSubjectKind.PrintOutput, legacyId, sha256, "tester", h.Clock.GetUtcNow());
        var legacy = first with { Id = PrintOutputId.From(legacyId), File = file, ByteLength = originalBytes.LongLength,
            Sha256 = sha256 };
        await Success(h.Repository.CommitAsync(SessionMutation.Empty(aggregate.Session) with
        {
            NewRevisions = [twin], UpsertAttempts = [attempt], NewReviews = [review], UpsertOutputs = [legacy],
        }, Ct));

        var key = new ArtifactKey(first.SessionId, ArtifactKind.ApprovedPrintTiff, legacyId);
        var draft = await Success(NewService(h).AddAsync(key, review.Id, 1, Ct));

        draft.Members.Single().WidthMm.ShouldBe(10.16, 0.0000001); // 120 px at 300 PPI
        draft.Members.Single().HeightMm.ShouldBe(7.62, 0.0000001); // 45 px at 150 PPI
        File.ReadAllBytes(path).ShouldBe(originalBytes);
        var reloaded = (await Success(h.Repository.LoadAsync(first.SessionId, Ct)))!;
        reloaded.Attempts.Single(a => a.Id == attempt.Id).Preparation.ShouldBeNull();
        reloaded.Reviews.Count.ShouldBe(aggregate.Reviews.Count + 1);
    }

    private static void SetTiffYResolution(string path, uint pixelsPerInch)
    {
        // The fixture writes little-endian classic TIFF with a separate RATIONAL value for tag 283.
        using var stream = File.Open(path, FileMode.Open, FileAccess.ReadWrite);
        using var reader = new BinaryReader(stream);
        using var writer = new BinaryWriter(stream);
        stream.Position = 4;
        stream.Position = reader.ReadUInt32();
        int entries = reader.ReadUInt16();
        for (int i = 0; i < entries; i++)
        {
            ushort tag = reader.ReadUInt16();
            stream.Position += 6;
            uint valueOffset = reader.ReadUInt32();
            if (tag == 283)
            {
                stream.Position = valueOffset;
                writer.Write(pixelsPerInch);
                writer.Write(1u);
                return;
            }
        }
        throw new InvalidDataException("Fixture has no YResolution.");
    }

    private static async Task<OperationFailure> PublicationRefused(PrnJobService service, Guid jobId)
    {
        int published = 0;
        var result = await service.WithVerifiedInputsForPublishAsync(jobId, (_, _) =>
        {
            published++;
            return Task.FromResult(OperationResult.Ok());
        }, Ct);
        published.ShouldBe(0);
        result.IsFailure.ShouldBeTrue();
        return result.Failure;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task All_sources_and_job_copies_remain_read_locked_until_the_publish_callback_exits(bool throws)
    {
        using SessionServiceHarness h = new();
        var workflow = h.CreateService(photoshop: new SyntheticProductionTiffProcessor(h.FileWorkspace));
        var service = NewService(h);
        ApprovedArtifact first = await ApprovedSize(h, workflow, await StartDesign(h, workflow), 12);
        ApprovedArtifact second = await ApprovedSize(h, workflow, await StartDesign(h, workflow), 8);
        await Success(service.AddAsync(first.Key, first.ReviewId, 1, Ct));
        var draft = await Success(service.AddAsync(second.Key, second.ReviewId, 1, Ct));
        var job = await Success(service.SubmitAsync(Guid.NewGuid(), PrnJobMode.Sample, Preset, draft.Revision, Ct));
        var copies = await Success(service.AcquireInputsAsync(job.JobId, Ct));
        string[] paths = copies.SelectMany(i => new[] { h.FileWorkspace.ResolveAbsolute(i.Member!.Source), i.Path }).ToArray();
        paths.Distinct(StringComparer.OrdinalIgnoreCase).Count().ShouldBe(4);
        foreach (string path in paths)
            File.SetAttributes(path, FileAttributes.Normal);

        bool called = false;
        var callbackException = new IOException("Simulated publication fault");
        try
        {
            var result = await service.WithVerifiedInputsForPublishAsync(job.JobId, async (_, _) =>
            {
                called = true;
                await Task.Yield();
                foreach (string path in paths)
                {
                    Should.Throw<IOException>(() => OpenForWrite(path)).HResult.ShouldBe(SharingViolation);
                    Should.Throw<IOException>(() => RenameAndRestore(path)).HResult.ShouldBe(SharingViolation);
                }
                if (throws) throw callbackException;
                return OperationResult.Fail<PrintFlow.Domain.Results.Unit>(FailureCode.OutputValidationFailed, "Simulated refusal");
            }, Ct);
            result.IsFailure.ShouldBeTrue();
        }
        catch (IOException ex) when (ReferenceEquals(ex, callbackException)) { }
        called.ShouldBeTrue();
        foreach (string path in paths)
        {
            OpenForWrite(path);
            RenameAndRestore(path);
        }
    }

    [Fact]
    public async Task Acquire_refuses_a_job_copy_hardlinked_to_an_unrelated_identical_TIFF()
    {
        using SessionServiceHarness h = new();
        var workflow = h.CreateService(photoshop: new SyntheticProductionTiffProcessor(h.FileWorkspace));
        var approved = await ApprovedSize(h, workflow, await StartDesign(h, workflow), 12);
        var service = NewService(h);
        var draft = await Success(service.AddAsync(approved.Key, approved.ReviewId, 1, Ct));
        var job = await Success(service.SubmitAsync(Guid.NewGuid(), PrnJobMode.Sample, Preset, draft.Revision, Ct));
        string copy = (await Success(service.AcquireInputsAsync(job.JobId, Ct))).Single().Path;
        string other = Path.Combine(h.Workspace.Root, "unrelated.tif");
        File.Copy(copy, other);
        File.SetAttributes(copy, FileAttributes.Normal);
        File.Delete(copy);
        CreateHardLinkW(copy, other, 0).ShouldBeTrue();

        (await NewService(h).AcquireInputsAsync(job.JobId, Ct)).IsFailure.ShouldBeTrue();
        await PublicationRefused(service, job.JobId);
        Sha256.FromBytes(SHA256.HashData(File.ReadAllBytes(other))).ShouldBe(approved.ApprovedSha256);
    }

    private const int SharingViolation = unchecked((int)0x80070020);

    private static void OpenForWrite(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
    }

    // A rename requires DELETE access and does not change the bytes even if the lock was lost.
    private static void RenameAndRestore(string path)
    {
        string renamed = path + ".probe";
        File.Move(path, renamed);
        File.Move(renamed, path);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string newFile, string existingFile, nint security);

    private static void AssertMember(PrnJobMember member, ApprovedArtifact expected, int copies)
    {
        member.ReviewId.ShouldBe(expected.ReviewId);
        member.Sha256.ShouldBe(expected.ApprovedSha256);
        member.ByteLength.ShouldBe(expected.ApprovedLength);
        member.Source.ShouldBe(expected.File);
        member.WidthMm.ShouldBe(expected.PhysicalWidthMm!.Value);
        member.HeightMm.ShouldBe(expected.PhysicalHeightMm!.Value);
        member.Copies.ShouldBe(copies);
    }

    internal static PrnJobService NewService(SessionServiceHarness h)
    {
        var files = new FilePrnJobInputs(h.FileWorkspace, new WindowsDeliveryFileSystem(),
            Path.Combine(h.Workspace.Root, "PrnJobs"));
        return new(new SqlitePrnJobRepository(h.Database.Factory),
            new PrnInputResolver(new SqliteSessionRepository(h.Database.Factory), files, h.TiffReviewDecoder));
    }

    internal static async Task<SessionId> StartDesign(SessionServiceHarness h, ISessionService workflow)
    {
        string path = h.Workspace.CreateSourceFile("design.png", SyntheticImages.Png(240, 180, alpha: true));
        SessionView imported = await Success(workflow.ImportAsync(WorkflowType.GeneratePrintTiff, path,
            "design", "tester", Ct));
        await Success(workflow.ExecuteAsync(imported.Id, new WorkflowCommand.ConfirmOriginal(), "tester", Ct));
        return imported.Id;
    }

    private static async Task<SessionStep> ProduceSize(ISessionService workflow, SessionId id, int widthMm)
    {
        await Success(workflow.ExecuteAsync(id, new WorkflowCommand.SetPrintDimensions(
            PrintDimensions.FromMillimetres(widthMm, 20, SizePreset.Custom)), "tester", Ct));
        await Success(workflow.ExecuteAsync(id, new WorkflowCommand.SelectWhiteUnderbaseBranch(
            WhiteUnderbaseBranch.W1_1px, "sample design"), "tester", Ct));
        SessionView produced = await Success(workflow.ExecuteAsync(id,
            new WorkflowCommand.StartStep(StepKind.PhotoshopOutput), "tester", Ct));
        return produced.Steps.Single(s => s.Step == StepKind.PhotoshopOutput);
    }

    internal static async Task<ApprovedArtifact> ApprovedSize(
        SessionServiceHarness h, ISessionService workflow, SessionId id, int widthMm)
    {
        SessionStep step = await ProduceSize(workflow, id, widthMm);
        await Success(workflow.ExecuteAsync(id, new WorkflowCommand.Approve(
            StepKind.PhotoshopOutput, step.CurrentRevisionSha256!.Value), "tester", Ct));
        var key = new ArtifactKey(id, ArtifactKind.ApprovedPrintTiff, step.CurrentRevisionId!.Value.Value);
        SessionAggregate aggregate = (await Success(h.Repository.LoadAsync(id, Ct)))!;
        return ApprovedArtifactResolver.Resolve(aggregate, key).Artifact.ShouldNotBeNull();
    }

    private static async Task<T> Success<T>(Task<OperationResult<T>> task)
    {
        var result = await task;
        result.IsSuccess.ShouldBeTrue(result.ToString());
        return result.Value;
    }
}
