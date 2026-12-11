using PrintFlow.Domain.Ids;
using PrintFlow.Domain.Results;
using PrintFlow.Workflow.Delivery;
using PrintFlow.Workflow.Services;

namespace PrintFlow.Workflow.Prn;

public sealed record PrnJobInput(PrnLayoutInput Geometry, string Path)
{
    public PrnJobMember? Member { get; }

    public PrnJobInput(PrnJobMember member, string path) : this(PrnLayoutInput.From(member), path) => Member = member;
    public PrnJobInput(ExternalTiffItem item, string path) : this(PrnLayoutInput.From(item), path) { }
}

public sealed class PrnJobService(IPrnJobRepository repository, PrnInputResolver inputs, IExternalPrnJobs? externalJobs = null)
{
    public Task<OperationResult<PrnDraft>> GetDraftAsync(CancellationToken cancellationToken) =>
        repository.GetDraftAsync(cancellationToken);

    public async Task<OperationResult<PrnDraft>> AddAsync(
        ArtifactKey key, ReviewId reviewId, int copies, CancellationToken cancellationToken)
    {
        using var gate = await SessionCompletionGate.EnterAsync(key.SessionId, cancellationToken);
        var member = await inputs.ResolveAsync(key, reviewId, copies, cancellationToken);
        if (member.IsFailure) return Identify(member.Failure, key, reviewId);
        return await repository.AddAsync(member.Value, cancellationToken);
    }

    public Task<OperationResult<PrnDraft>> SetCopiesAsync(ArtifactKey key, ReviewId reviewId, int copies,
        long expectedDraftRevision, CancellationToken ct) =>
        repository.SetCopiesAsync(key, reviewId, copies, expectedDraftRevision, ct);

    public Task<OperationResult<PrnJobHistoryItem?>> FindHistoryByRequestAsync(Guid requestId, CancellationToken ct) =>
        repository.FindHistoryByRequestAsync(requestId, ct);

    public Task<OperationResult<IReadOnlyList<PrnJobHistoryItem>>> ListForSessionAsync(SessionId sessionId,
        CancellationToken ct) => repository.ListForSessionAsync(sessionId, ct);

    public async Task<OperationResult<PrnJobMember>> ResolveRowMemberAsync(ArtifactKey key, ReviewId reviewId,
        CancellationToken ct)
    {
        using var gate = await SessionCompletionGate.EnterAsync(key.SessionId, ct);
        var result = await inputs.ResolveAsync(key, reviewId, 1, ct);
        return result.IsFailure ? Identify(result.Failure, key, reviewId) : result;
    }

    public async Task<OperationResult<PrnJobSnapshot>> SubmitRowAsync(Guid requestId, PrnJobMember member,
        PrnPreset preset, CancellationToken ct)
    {
        using var gate = await SessionCompletionGate.EnterAsync(member.Key.SessionId, ct);
        var prior = await repository.FindByRequestAsync(requestId, ct);
        if (prior.IsFailure) return prior.Failure;
        if (prior.Value is { } job)
            return job.Mode == PrnJobMode.ProductionRow && job.DraftRevision is null && job.Preset == preset &&
                job.Members.Count == 1 && job.Members[0] == member ? job :
                OperationResult.Fail<PrnJobSnapshot>(FailureCode.PreconditionNotMet, "Request ID belongs to another PRN job.");
        var verified = await inputs.VerifyAsync(member, ct);
        if (verified.IsFailure) return Identify(verified.Failure, member.Key, member.ReviewId, member.Source.FileName);
        var layout = PrnLayoutPlanner.PlanWorkstationRow(member, preset, member.Copies);
        if (layout.IsFailure) return layout.Failure;
        return await repository.SubmitRowAsync(requestId, member, preset, ct);
    }

    public Task<OperationResult<PrnDraft>> RemoveAsync(
        ArtifactKey key, ReviewId reviewId, long expectedDraftRevision, CancellationToken cancellationToken) =>
        repository.RemoveAsync(key, reviewId, expectedDraftRevision, cancellationToken);

    public async Task<OperationResult<PrnJobSnapshot>> SubmitAsync(
        Guid requestId, PrnJobMode mode, PrnPreset preset, long expectedDraftRevision, CancellationToken cancellationToken)
    {
        if (requestId == Guid.Empty || mode is not (PrnJobMode.Sample or PrnJobMode.ProductionRow) || expectedDraftRevision < 0 ||
            string.IsNullOrWhiteSpace(preset.Name) || !double.IsFinite(preset.WidthMm) || preset.WidthMm <= 0 ||
            !double.IsFinite(preset.GapMm) || preset.GapMm < 0)
            return OperationResult.Fail<PrnJobSnapshot>(FailureCode.PreconditionNotMet, "Invalid PRN job request or preset.");

        var draft = await repository.GetDraftAsync(cancellationToken);
        if (draft.IsFailure) return draft.Failure;
        // A retry may arrive after the accepted draft was consumed or another draft was started.
        // Only lock the sessions whose approvals this invocation may need to check.
        var members = draft.Value.Members;
        using var gates = await SessionCompletionGate.EnterAllAsync(
            draft.Value.Revision == expectedDraftRevision ? members.Select(m => m.Key.SessionId) : [], cancellationToken);
        var prior = await repository.FindByRequestAsync(requestId, cancellationToken);
        if (prior.IsFailure) return prior.Failure;
        if (prior.Value is { } job)
        {
            if (job.DraftRevision == expectedDraftRevision && job.Mode == mode && job.Preset == preset) return job;
            return OperationResult.Fail<PrnJobSnapshot>(FailureCode.PreconditionNotMet, "Request ID belongs to a different PRN request.");
        }
        if (draft.Value.Revision != expectedDraftRevision)
            return OperationResult.Fail<PrnJobSnapshot>(FailureCode.PreconditionNotMet, "The PRN draft changed. Reload it before submitting.");
        if (members.Count == 0 || (mode == PrnJobMode.ProductionRow && members.Count != 1))
            return OperationResult.Fail<PrnJobSnapshot>(FailureCode.PreconditionNotMet, "Select one member for a production row or at least one for a sample.");
        foreach (var member in members)
        {
            var verified = await inputs.VerifyAsync(member, cancellationToken);
            if (verified.IsFailure) return Identify(verified.Failure, member.Key, member.ReviewId, member.Source.FileName);
        }
        return await repository.SubmitAsync(requestId, mode, preset, expectedDraftRevision, cancellationToken);
    }

    public Task<OperationResult<IReadOnlyList<PrnJobInput>>> AcquireInputsAsync(Guid jobId, CancellationToken cancellationToken) =>
        WithInputsAsync<IReadOnlyList<PrnJobInput>>(jobId, prepareCopies: true,
            (copies, _) => Task.FromResult(OperationResult.Ok(copies)), cancellationToken);

    /// <summary>Hold all member sessions and their verified source and job files through publication.</summary>
    public Task<OperationResult<Unit>> WithVerifiedInputsForPublishAsync(Guid jobId,
        Func<IReadOnlyList<PrnJobInput>, CancellationToken, Task<OperationResult<Unit>>> publish,
        CancellationToken cancellationToken) =>
        WithInputsAsync(jobId, prepareCopies: false, publish, cancellationToken);

    public Task<OperationResult<T>> WithVerifiedLayoutInputsAsync<T>(Guid jobId,
        Func<IReadOnlyList<PrnJobInput>, CancellationToken, Task<OperationResult<T>>> prepare,
        CancellationToken cancellationToken) =>
        WithInputsAsync(jobId, prepareCopies: false, prepare, cancellationToken);

    private async Task<OperationResult<T>> WithInputsAsync<T>(Guid jobId, bool prepareCopies,
        Func<IReadOnlyList<PrnJobInput>, CancellationToken, Task<OperationResult<T>>> useInputs,
        CancellationToken cancellationToken)
    {
        var found = await repository.FindByIdAsync(jobId, cancellationToken);
        if (found.IsFailure) return found.Failure;
        if (found.Value is not { } job)
            return OperationResult.Fail<T>(FailureCode.PreconditionNotMet, "Unknown PRN job.");

        if (job.Mode == PrnJobMode.ExternalTiff)
            return externalJobs is null ? OperationResult.Fail<T>(FailureCode.PreconditionNotMet, "External TIFF storage unavailable.") :
                await externalJobs.WithInputsAsync(job, useInputs, cancellationToken);

        using var gates = await SessionCompletionGate.EnterAllAsync(job.Members.Select(m => m.Key.SessionId), cancellationToken);
        List<PrnJobInput> copies = [];
        List<IPrnJobInputLease> leases = new(job.Members.Count);
        try
        {
            foreach (var member in job.Members)
            {
                if (prepareCopies)
                {
                    var copy = await inputs.CopyVerifiedAsync(member, jobId, cancellationToken);
                    if (copy.IsFailure) return Identify(copy.Failure, member.Key, member.ReviewId, member.Source.FileName);
                    copies.Add(new PrnJobInput(member, copy.Value));
                }
                else
                {
                    var held = await inputs.HoldVerifiedAsync(member, jobId, cancellationToken);
                    if (held.IsFailure) return Identify(held.Failure, member.Key, member.ReviewId, member.Source.FileName);
                    leases.Add(held.Value);
                    copies.Add(new PrnJobInput(member, held.Value.Path));
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            return await useInputs(copies, cancellationToken);
        }
        finally
        {
            foreach (var lease in leases) lease.Dispose();
        }
    }

    private static OperationFailure Identify(OperationFailure failure, ArtifactKey key, ReviewId reviewId, string? fileName = null)
    {
        var context = new Dictionary<string, string>(failure.Context)
        {
            ["sessionId"] = key.SessionId.Value.ToString("D"),
            ["outputId"] = key.ArtifactId.ToString("D"),
            ["reviewId"] = reviewId.Value.ToString("D"),
        };
        if (fileName is not null) context["fileName"] = fileName;
        return failure with { Context = context };
    }
}
