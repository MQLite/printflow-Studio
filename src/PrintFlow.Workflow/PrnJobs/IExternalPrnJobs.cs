using PrintFlow.Domain.Results;

namespace PrintFlow.Workflow.Prn;

// Older jobs always have a private input, even when its hash equals the original.
public sealed record ExternalPrnFile(long ByteLength, string Sha256, bool LinksOriginal = false);

public sealed record ExternalPrnRequest(ExternalTiffLayout Confirmed, string TargetPath, PrnGenerationMethod Method,
    IReadOnlyDictionary<Guid, ExternalPrnFile>? Files = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string TargetFileName => System.IO.Path.GetFileName(TargetPath);
}

public interface IExternalPrnJobs
{
    Task<OperationResult<PrnJobSnapshot>> SubmitNamedAsync(Guid requestId, ExternalTiffLayout layout,
        string folder, string? fileName, CancellationToken ct);
    Task<OperationResult<PrnJobSnapshot>> SubmitAsync(Guid requestId, ExternalTiffLayout layout,
        string targetPath, CancellationToken ct);
    Task<OperationResult<IReadOnlyList<PrnJobHistoryItem>>> ListAsync(CancellationToken ct);
    Task<OperationResult<T>> WithInputsAsync<T>(PrnJobSnapshot job,
        Func<IReadOnlyList<PrnJobInput>, CancellationToken, Task<OperationResult<T>>> useInputs, CancellationToken ct);
}
