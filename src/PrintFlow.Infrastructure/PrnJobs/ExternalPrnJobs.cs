using System.Buffers;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using PrintFlow.Domain.Results;
using PrintFlow.Infrastructure.Delivery;
using PrintFlow.Infrastructure.Sqlite;
using PrintFlow.Infrastructure.Workspace;
using PrintFlow.Workflow.Prn;

namespace PrintFlow.Infrastructure.Prn;

public sealed class ExternalPrnJobs(SqlitePrnJobRepository repository, IExternalTiffDraft draft, string jobRoot,
    IReadOnlyList<string>? protectedRoots = null)
    : IExternalPrnJobs
{
    private readonly string _root = Path.GetFullPath(jobRoot);
    // There is one workstation draft. Concurrent windows can replay the same click.
    private static readonly SemaphoreSlim Submission = new(1);

    public async Task<OperationResult<IReadOnlyList<PrnJobHistoryItem>>> ListAsync(CancellationToken ct)
    {
        try
        {
            await RecoverCapturesAsync(ct).ConfigureAwait(false);
            return await repository.ListExternalAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsInputError(ex))
        {
            return OperationResult.Fail<IReadOnlyList<PrnJobHistoryItem>>(FailureCode.WorkspaceError, ex.Message);
        }
    }

    private async Task RecoverCapturesAsync(CancellationToken ct)
    {
        if (!Directory.Exists(_root)) return;
        ReparsePointGuard.RefuseAncestry(_root);
        const string prefix = ExternalPrnCaptureJournal.Prefix, suffix = ExternalPrnCaptureJournal.Suffix;
        foreach (string marker in Directory.EnumerateFiles(_root, prefix + "*" + suffix))
        {
            ct.ThrowIfCancellationRequested();
            string name = Path.GetFileName(marker);
            if (name.Length != prefix.Length + 32 + suffix.Length ||
                !Guid.TryParseExact(name[prefix.Length..^suffix.Length], "N", out Guid id)) continue;
            try
            {
                using var journal = new ExternalPrnCaptureJournal(_root, id, create: false);
                var found = await repository.FindByIdAsync(id, ct).ConfigureAwait(false);
                if (found.IsSuccess) journal.Finish(committed: found.Value is not null);
                else Trace.TraceWarning(found.Failure.TechnicalDetail);
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode is 2 or 3 or 32) { } // Active or just completed.
            catch (Exception ex) when (IsInputError(ex)) { Trace.TraceWarning(ex.Message); }
        }
    }

    public Task<OperationResult<PrnJobSnapshot>> SubmitAsync(Guid requestId, ExternalTiffLayout layout,
        string targetPath, CancellationToken ct) => SubmitCoreAsync(requestId, layout, targetPath, null, ct);

    public async Task<OperationResult<PrnJobSnapshot>> SubmitNamedAsync(Guid requestId, ExternalTiffLayout layout,
        string folder, string? fileName, CancellationToken ct)
    {
        if (!Path.IsPathFullyQualified(folder)) return Invalid("Choose an absolute output folder.");
        var date = DateOnly.FromDateTime(DateTime.Now);
        try
        {
            var previous = await repository.FindByRequestAsync(requestId, ct).ConfigureAwait(false);
            if (previous.IsFailure) return previous.Failure;
            if (previous.Value?.External is { } stored)
                return await SubmitAsync(requestId, layout, stored.TargetPath, ct).ConfigureAwait(false);
            string path = ExternalPrnName.Resolve(folder, fileName, date, []);
            return await SubmitCoreAsync(requestId, layout, path, string.IsNullOrWhiteSpace(fileName) ? date : null, ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (IsInputError(ex)) { return Invalid(ex.Message); }
    }

    private async Task<OperationResult<PrnJobSnapshot>> SubmitCoreAsync(Guid requestId, ExternalTiffLayout layout,
        string targetPath, DateOnly? automaticDate, CancellationToken ct)
    {
        if (requestId == Guid.Empty || !Path.IsPathFullyQualified(targetPath))
            return Invalid("An external PRN request requires an identifier and an absolute destination.");

        // Freeze the collections before awaiting a planner, file copy or database operation.
        layout = layout with { Inputs = layout.Inputs.ToArray(),
            Layout = layout.Layout with { Placements = layout.Layout.Placements.ToArray() } };
        await Submission.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await RecoverCapturesAsync(ct).ConfigureAwait(false);
            var request = new ExternalPrnRequest(layout, Path.GetFullPath(targetPath), PrnGenerationMethod.Maintop);
            var prior = await repository.FindByRequestAsync(requestId, ct).ConfigureAwait(false);
            if (prior.IsFailure) return prior.Failure;
            if (prior.Value is { } existing)
                return await repository.SaveExternalAsync(existing.JobId, requestId,
                    request with { Files = existing.External?.Files }, ct, automaticDate).ConfigureAwait(false);

            if (layout.Preset.Name != PrnDeviceProfile.Workstation.Name ||
                layout.Preset.DriverProfile != MaintopFileRip.Reference.Resolution ||
                layout.Inputs.Any(item => item.Id == Guid.Empty) ||
                layout.Inputs.Sum(item => (long)item.Copies) != layout.Layout.Placements.Count ||
                !draft.Read().SequenceEqual(layout.Inputs))
                return Invalid("The confirmed inputs, copy counts or workstation preset have changed.");
            var plan = await PrnLayoutPlanner.PlanExternalAsync(layout.Inputs, layout.Preset, layout.Rotation, ct)
                .ConfigureAwait(false);
            if (plan.IsFailure) return plan.Failure;
            if (layout.Layout.PageWidthMm != plan.Value.PageWidthMm || layout.Layout.HeightMm != plan.Value.HeightMm ||
                layout.Layout.OccupiedWidthMm != plan.Value.OccupiedWidthMm ||
                !layout.Layout.Placements.SequenceEqual(plan.Value.Placements))
                return Invalid("The submitted layout differs from the confirmed TIFF geometry.");
            ReparsePointGuard.RefuseAncestry(_root);
            Directory.CreateDirectory(_root);
            request = request with { TargetPath = PrnPublishFiles.CheckTarget(request.TargetPath,
                [.. protectedRoots ?? [], _root], _root) };
            return await CaptureAsync(requestId, request, automaticDate, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsInputError(ex))
        {
            return OperationResult.Fail<PrnJobSnapshot>(FailureCode.WorkspaceError, ex.Message);
        }
        finally { Submission.Release(); }
    }

    private async Task<OperationResult<PrnJobSnapshot>> CaptureAsync(Guid requestId, ExternalPrnRequest request,
        DateOnly? automaticDate, CancellationToken ct)
    {
        Guid jobId = Guid.CreateVersion7();
        string folder = InputFolder(jobId);
        ReparsePointGuard.RefuseAncestry(folder);
        if (Directory.Exists(Path.GetDirectoryName(folder))) return Invalid("The external job directory is already in use.");
        using var journal = new ExternalPrnCaptureJournal(_root, jobId, create: true);
        List<SafeFileHandle> directories = [];
        List<FileStream> held = [];
        bool saved = false;
        try
        {
            Directory.CreateDirectory(folder);
            WindowsDeliveryFileSystem.HoldChain(folder, directories);
            Dictionary<Guid, ExternalPrnFile> files = [];
            foreach (var item in request.Confirmed.Inputs)
            {
                ct.ThrowIfCancellationRequested();
                string source = draft.InputPath(item);
                ReparsePointGuard.RefuseAncestry(source);
                var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read,
                    1 << 16, FileOptions.Asynchronous | FileOptions.SequentialScan);
                held.Add(input);
                if (source == item.SourcePath && MaintopLayoutReadback.CanStorePath(source))
                {
                    var link = ExternalPrnTiff.CanLink(input, item);
                    if (link.IsFailure) return link.Failure;
                    if (link.Value)
                    {
                        input.Position = 0;
                        string originalHash = Convert.ToHexString(await SHA256.HashDataAsync(input, ct).ConfigureAwait(false));
                        if (!string.Equals(originalHash, item.Sha256, StringComparison.OrdinalIgnoreCase))
                            return Changed(item);
                        files.Add(item.Id, new(input.Length, originalHash, LinksOriginal: true));
                        continue;
                    }
                }
                input.Position = 0;
                var copy = new FileStream(InputPath(folder, item), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                    1 << 16, FileOptions.Asynchronous | FileOptions.SequentialScan);
                held.Add(copy);
                journal.Track(item.Id, copy.SafeFileHandle);
                string hash = await CopyAndHashAsync(input, copy, ct).ConfigureAwait(false);
                if (!string.Equals(hash, item.Sha256, StringComparison.OrdinalIgnoreCase))
                    return Changed(item);
                var prepared = ExternalPrnTiff.ValidateAndPrepare(copy, item);
                if (prepared.IsFailure) return prepared.Failure;
                copy.Position = 0;
                files.Add(item.Id, new(copy.Length,
                    Convert.ToHexString(await SHA256.HashDataAsync(copy, ct).ConfigureAwait(false))));
            }
            if (!draft.Read().SequenceEqual(request.Confirmed.Inputs))
                return Invalid("The TIFF draft changed while the job inputs were being verified.");
            var result = await repository.SaveExternalAsync(jobId, requestId, request with { Files = files }, ct, automaticDate)
                .ConfigureAwait(false);
            // A simultaneous submission in another process may have committed its own directory.
            saved = result.IsSuccess && result.Value.JobId == jobId;
            return result;
        }
        finally
        {
            foreach (var stream in held) stream.Dispose();
            foreach (var handle in directories) handle.Dispose();
            journal.Finish(saved);
            if (!saved)
            {
                ReparsePointGuard.RefuseAncestry(folder);
                RemoveEmpty(folder);
                RemoveEmpty(Path.GetDirectoryName(folder)!);
            }
        }
    }

    public async Task<OperationResult<T>> WithInputsAsync<T>(PrnJobSnapshot job,
        Func<IReadOnlyList<PrnJobInput>, CancellationToken, Task<OperationResult<T>>> useInputs, CancellationToken ct)
    {
        if (job.External is not { Files: { } files } request || files.Count != request.Confirmed.Inputs.Count ||
            files.Count == 0)
            return Invalid("The job has no complete record of its captured external TIFF inputs.");
        string folder = InputFolder(job.JobId);
        List<SafeFileHandle> directories = [];
        List<FileStream> held = [];
        List<PrnJobInput> inputs = [];
        try
        {
            try
            {
                if (files.Values.Any(file => !file.LinksOriginal))
                    WindowsDeliveryFileSystem.HoldChain(folder, directories);
                foreach (var item in request.Confirmed.Inputs)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!files.TryGetValue(item.Id, out var expected)) return Changed(item);
                    string path = expected.LinksOriginal ? item.SourcePath : InputPath(folder, item);
                    ReparsePointGuard.RefuseAncestry(path);
                    // Originals may be on a network share. Keep a read lease for the entire operation.
                    var stream = expected.LinksOriginal
                        ? new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.Asynchronous)
                        : OpenRead(path);
                    held.Add(stream);
                    if (!expected.LinksOriginal)
                    {
                        WindowsDeliveryNative.Identity(stream.SafeFileHandle, out uint links);
                        if (links != 1) return Changed(item);
                    }
                    if (stream.Length != expected.ByteLength ||
                        (expected.LinksOriginal && !string.Equals(item.Sha256, expected.Sha256, StringComparison.OrdinalIgnoreCase)) ||
                        !string.Equals(Convert.ToHexString(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false)),
                            expected.Sha256, StringComparison.OrdinalIgnoreCase))
                        return Changed(item);
                    inputs.Add(new PrnJobInput(item, path));
                }
            }
            catch (Exception ex) when (IsInputError(ex))
            {
                return OperationResult.Fail<T>(FailureCode.OutputUnreadable, ex.Message);
            }
            ct.ThrowIfCancellationRequested();
            return await useInputs(inputs, ct).ConfigureAwait(false);
        }
        finally
        {
            foreach (var stream in held) stream.Dispose();
            foreach (var handle in directories) handle.Dispose();
        }
    }

    private static async Task<string> CopyAndHashAsync(Stream input, Stream output, CancellationToken ct)
    {
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(1 << 20);
        try
        {
            int count;
            while ((count = await input.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false)) > 0)
            {
                digest.AppendData(buffer, 0, count);
                await output.WriteAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
            }
            return Convert.ToHexString(digest.GetHashAndReset());
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static FileStream OpenRead(string path)
    {
        var handle = WindowsDeliveryNative.OpenSource(path);
        try
        {
            if (!Path.GetFullPath(path).Equals(WindowsDeliveryNative.ResolvedPath(handle), StringComparison.OrdinalIgnoreCase))
                throw new IOException($"The external TIFF resolves to a different path: {path}");
            return new FileStream(handle, FileAccess.Read);
        }
        catch { handle.Dispose(); throw; }
    }

    private static void RemoveEmpty(string folder)
    {
        if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
    }
    private string InputFolder(Guid jobId) => Path.Combine(_root, jobId.ToString("N"), "inputs");
    private static string InputPath(string folder, ExternalTiffItem item) => Path.Combine(folder, $"{item.Id:N}.tif");
    private static bool IsInputError(Exception ex) => ex is IOException or InvalidDataException or UnauthorizedAccessException
        or NotSupportedException or ArgumentException or Win32Exception or System.Text.Json.JsonException;
    private static OperationFailure Invalid(string detail) => OperationFailure.Create(FailureCode.PreconditionNotMet, detail);
    private static OperationFailure Changed(ExternalTiffItem item) => OperationFailure.Create(
        FailureCode.RevisionIntegrityMismatch, $"TIFF bytes changed for {item.FileName} ({item.Id:D}).");
}
