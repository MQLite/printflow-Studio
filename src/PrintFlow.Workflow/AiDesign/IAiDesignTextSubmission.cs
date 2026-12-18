using PrintFlow.Domain.AiDesign;
using PrintFlow.Domain.AiDesign.Authoring;
using PrintFlow.Domain.Results;
using PrintFlow.Workflow.Services;

namespace PrintFlow.Workflow.AiDesign;

/// <summary>Submits the saved prompt and its required attachments to the configured Work trial.</summary>
public interface IAiDesignTextSubmission
{
    Task<OperationResult<AiDesignWorkSubmission>> SubmitAsync(AiAuthoringDraft draft, CancellationToken cancellationToken);
    Task<OperationResult<AiDesignWorkSubmission>> SubmitAsync(AiAuthoringDraft draft, ChatGptSelection? selection,
        CancellationToken ct) => selection is null ? SubmitAsync(draft, ct) :
        Task.FromResult(OperationResult.Fail<AiDesignWorkSubmission>(FailureCode.AdapterUnavailable, "WorkModelUnavailable"));
    Task<OperationResult<Unit>> StopReceivingAsync(Guid requestId, CancellationToken cancellationToken);
    Task<OperationResult<AiDesignWorkSubmission>> SubmitFollowUpAsync(Guid sourceRequestId, string prompt, CancellationToken cancellationToken) =>
        Task.FromResult(OperationResult.Fail<AiDesignWorkSubmission>(FailureCode.AdapterUnavailable, "WorkFollowUpUnavailable"));
    Task<OperationResult<AiDesignWorkSubmission>> SubmitFollowUpAsync(Guid sourceRequestId, string prompt,
        ChatGptSelection? selection, CancellationToken ct) => selection is null ? SubmitFollowUpAsync(sourceRequestId, prompt, ct) :
        Task.FromResult(OperationResult.Fail<AiDesignWorkSubmission>(FailureCode.AdapterUnavailable, "WorkModelUnavailable"));
    Task<OperationResult<ChatGptDiagnostics>> CheckChatGptAsync(Guid? conversationId, CancellationToken ct) =>
        Task.FromResult(OperationResult.Fail<ChatGptDiagnostics>(FailureCode.AdapterUnavailable, "WorkCheckUnavailable"));
}

public sealed record AiDesignWorkSubmission(Guid RequestId, Guid WorkConversationId, Task<OperationResult<SessionView>>? Result);
public sealed record ChatGptDiagnostics(string Page, bool SignedIn, bool Composer, bool Attachments, bool? Plugin,
    string Receiver, ChatGptSelection? Current, IReadOnlyList<ChatGptSelection> Options);
