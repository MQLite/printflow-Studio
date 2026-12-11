using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using PrintFlow.Infrastructure.Delivery;
using PrintFlow.Workflow.Delivery;
using PrintFlow.Workflow.Prn;

namespace PrintFlow.Infrastructure.Prn;

public sealed partial class PrnPublicationService
{
    private async Task RecoverCleanupAsync(CancellationToken token)
    {
        var queued = await repository.CleanupJobsAsync(token);
        if (queued.IsFailure) { Trace.TraceWarning(queued.Failure.TechnicalDetail); return; }
        foreach (var jobId in queued.Value)
        {
            var found = await repository.FindByIdAsync(jobId, token);
            if (found.IsFailure) { Trace.TraceWarning(found.Failure.TechnicalDetail); continue; }
            if (found.Value is not { } job) continue;
            try
            {
                using var owner = TryLockJob(JobLockPath(jobId));
                if (owner is not null) await CleanupClosedAsync(job, token);
            }
            catch (Exception ex) when (FileError(ex)) { Trace.TraceWarning(ex.Message); }
        }
    }

    // Caller owns publish.lock. An unresolved publication may still need both the RIP and its TIFFs.
    private async Task CleanupClosedAsync(PrnJobSnapshot job, CancellationToken token)
    {
        var queued = await repository.CleanupAttemptsAsync(job.JobId, token);
        if (queued.IsFailure) { Trace.TraceWarning(queued.Failure.TechnicalDetail); return; }
        if (queued.Value.Length == 0) return;
        bool inputsDone = true;
        if (job.External?.Files is { } externalFiles && queued.Value.Any(a => a.Outcome == PrnAttemptOutcome.Exported))
        {
            foreach (var (id, file) in externalFiles)
            {
                string input = Path.Combine(_jobRoot, job.JobId.ToString("N"), "inputs", $"{id:N}.tif");
                inputsDone &= await RemoveVerifiedAsync(input, file.ByteLength, file.Sha256, null, token);
            }
        }
        foreach (var member in job.Members)
        {
            string input = PrnAttemptPaths.Input(_jobRoot, job.JobId, member);
            inputsDone &= await RemoveVerifiedAsync(input, member.ByteLength, member.Sha256.Value, null, token);
        }
        foreach (var attempt in queued.Value)
        {
            bool stageDone = true;
            if (attempt.Outcome is PrnAttemptOutcome.Failed or PrnAttemptOutcome.Cancelled &&
                attempt.Identity is { } id && attempt.Length is { } length && attempt.Hash is { } hash)
            {
                string folder = PrnAttemptPaths.Folder(_jobRoot, job.JobId, attempt.AttemptId);
                string stage = PrnAttemptPaths.Staging(folder, job.JobId);
                if (SamePath(stage, attempt.StagingPath) && !SamePath(stage, attempt.TargetPath))
                    stageDone = await RemoveVerifiedAsync(stage, length, hash, id, token);
            }
            if (inputsDone && stageDone)
            {
                var done = await repository.CompleteCleanupAsync(attempt.AttemptId, token);
                if (done.IsFailure) Trace.TraceWarning(done.Failure.TechnicalDetail);
            }
        }
    }

    private static async Task<bool> RemoveVerifiedAsync(string path, long length, string hash,
        DeliveryFileIdentity? expectedId, CancellationToken token)
    {
        List<SafeFileHandle> directories = [];
        try
        {
            token.ThrowIfCancellationRequested();
            WindowsDeliveryFileSystem.HoldChain(Path.GetDirectoryName(path)!, directories);
            using var file = new FileStream(WindowsDeliveryNative.OpenFinal(path, false, forRename: true, exclusive: true),
                FileAccess.Read);
            var id = WindowsDeliveryNative.Identity(file.SafeFileHandle, out uint links);
            if (links != 1 || (expectedId is not null && id != expectedId) || file.Length != length ||
                !SamePath(path, WindowsDeliveryNative.ResolvedPath(file.SafeFileHandle)) ||
                !string.Equals(Convert.ToHexString(await SHA256.HashDataAsync(file, token)), hash, StringComparison.OrdinalIgnoreCase))
            {
                Trace.TraceWarning($"Preserving changed PRN job intermediate: {path}");
                return true;
            }
            WindowsDeliveryNative.DeleteHeldFile(file.SafeFileHandle);
            return true;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode is 2 or 3) { return true; }
        catch (Exception ex) when (FileError(ex))
        {
            Trace.TraceWarning($"PRN cleanup deferred for {path}: {ex.Message}");
            return false;
        }
        finally { foreach (var handle in directories) handle.Dispose(); }
    }
}
