using PrintFlow.Domain.Files;
using PrintFlow.Domain.Results;

namespace PrintFlow.Workflow.Ports;

public interface IImportRasterPreparer
{
    Task<OperationResult<FileFacts>> PrepareAsync(
        WorkspaceFileRef source, FileFacts facts, WorkspaceFileRef destination, CancellationToken cancellationToken);
}
