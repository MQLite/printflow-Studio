using System.IO;
using System.Text.Json;
using PrintFlow.Domain.Files;
using PrintFlow.Domain.Results;
using PrintFlow.Infrastructure.Automation;
using PrintFlow.Infrastructure.Workspace;
using PrintFlow.Workflow.Ports;

namespace PrintFlow.Infrastructure.Adapters.Meitu;

public sealed partial class ProductionMeituProcessor
{
    // This evidence belongs to this workspace. Both live verification and normal processing
    // use the same directory, including after Studio restarts.
    internal Func<uint?> ReadInputTick { get; init; } = ExternalAppFocusHandoff.ReadLastInputTick;

    private string? CleanupReceiptPath => CleanupReceiptDirectory is null ? null :
        Path.Combine(CleanupReceiptDirectory, "meitu-pending-working-copy-v2.json");

    private sealed record CleanupReceipt(int ProcessId, DateTimeOffset StartedUtc, long EditorHandle,
        string Source, string SourceHash, string? Output, string? OutputHash,
        string Stage, uint? LastInput, DateTimeOffset RecordedUtc);

    private static bool ReceiptError(Exception error) =>
        error is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException or InvalidOperationException;

    private void RecordValidatedExport(MeituTarget target, WorkspaceFileRef source, Sha256 sourceHash,
        WorkspaceFileRef output, Sha256 outputHash) =>
        RecordCleanupReceipt(target, source, sourceHash, output, outputHash, "validated-export", null);

    private bool PristineEditor(MeituBaseline baseline, MeituTarget target, MeituStateSnapshot state, uint? tick) =>
        tick.HasValue && ReadInputTick() == tick &&
        state.State is MeituStartingState.Unknown or MeituStartingState.KnownEditorWithExpectedWorkingCopy &&
        MeituDocumentIdentityRule.ClassifyIdentityProbeSurface(baseline, state.Observation) == MeituDocumentSurfacePhase.LoadedEditor &&
        baseline.Enhancement is { } enhancement &&
        MeituEnhancementRule.Classify(enhancement, state.Observation) == MeituEnhancementPhase.Unobserved &&
        baseline.BackgroundRemoval is { } cutout &&
        MeituBackgroundRemovalRule.Classify(cutout, state.Observation) == MeituBackgroundRemovalPhase.Unobserved &&
        _driver.HasPristineHistory(target);

    private async Task RecordUnprocessedCopyAsync(MeituBaseline baseline, MeituOpenedWorkingCopy opened,
        WorkspaceFileRef source, uint? inputAtOpen, Sha256? knownSourceHash, CancellationToken token)
    {
        if (CleanupReceiptPath is null || !MeituWorkingCopyName.IdentifiesAttempt(source) ||
            !string.Equals(opened.Target.OpenedWorkingFileName, source.FileName, StringComparison.OrdinalIgnoreCase) ||
            opened.Load is not { PhaseAtOpen: MeituEnhancementPhase.Unobserved, Busy: null, Completion: null,
                AutoStartedEnhancement: false, ModuleToClear: null, LoadedCutoutResult: false } ||
            !PristineEditor(baseline, opened.Target, opened.State, inputAtOpen)) return;
        // The normal producing path already inspected the source. Direct foundation calls
        // have no prior facts and must establish the digest themselves.
        if (knownSourceHash is null)
        {
            var facts = await InspectManagedFileAsync(source, token).ConfigureAwait(false);
            if (facts.IsFailure) return;
            knownSourceHash = facts.Value.Sha256;
        }
        if (ReadInputTick() == inputAtOpen)
            RecordCleanupReceipt(opened.Target, source, knownSourceHash.Value, null, null, "unprocessed", inputAtOpen);
    }

    private void RecordCleanupReceipt(MeituTarget target, WorkspaceFileRef source, Sha256 sourceHash,
        WorkspaceFileRef? output, Sha256? outputHash, string stage, uint? inputTick)
    {
        if (CleanupReceiptPath is not { } path || !MeituWorkingCopyName.IdentifiesAttempt(source)) return;
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        bool createdTemp = false;
        try
        {
            ReparsePointGuard.RefuseAncestry(path);
            Directory.CreateDirectory(CleanupReceiptDirectory!);
            var receipt = new CleanupReceipt(target.Process.ProcessId, target.Process.StartedUtc,
                target.Window.Handle.Value.ToInt64(), source.RelativePath, sourceHash.Value,
                output?.RelativePath, outputHash?.Value, stage, inputTick, _clock.GetUtcNow());
            using (FileStream stream = new(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                createdTemp = true;
                JsonSerializer.Serialize(stream, receipt);
            }
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ReceiptError(ex))
        {
            // A cleanup diagnostic must never replace a validated output.
            System.Diagnostics.Trace.TraceWarning("Could not record Meitu startup cleanup evidence: {0}", ex.Message);
        }
        finally
        {
            if (createdTemp)
            {
                try { File.Delete(temp); } catch (Exception ex) when (ReceiptError(ex)) { }
            }
        }
    }

    private bool ForgetCleanupReceipt(bool claim = false)
    {
        if (CleanupReceiptPath is not { } path) return !claim;
        try
        {
            ReparsePointGuard.RefuseAncestry(path);
            if (claim)
            {
                // Only one caller may spend the receipt, even when OS-level verification
                // and adapter objects were composed separately.
                string claimed = path + "." + Guid.NewGuid().ToString("N") + ".claimed";
                File.Move(path, claimed);
                File.Delete(claimed);
            }
            else File.Delete(path);
            return true;
        }
        catch (DirectoryNotFoundException) when (!claim) { return true; }
        catch (Exception ex) when (ReceiptError(ex)) { return false; }
    }

    // Meitu can leave the welcome window alive behind its editor. A welcome window
    // cannot establish that the other window is empty. Never select by size or Z order.
    private async Task<OperationResult<MeituTarget>> SelectStartingWindowAsync(
        ExternalProcessRef process, IReadOnlyList<ExternalWindowRef> windows, CancellationToken cancellationToken)
    {
        var visible = windows.Where(w => w.IsVisible).ToArray();
        var baseline = _baselines.GetVerifiedBaseline();
        if (baseline.IsFailure) return OperationResult.Fail<MeituTarget>(baseline.Failure);
        if (visible is [var only] && only.OwningProcessId == process.ProcessId)
            return OperationResult.Ok(new MeituTarget(process, only));
        if (visible.Length == 2 && visible.All(w => w.OwningProcessId == process.ProcessId && w.OwnerHandle.IsNone))
        {
            var welcomes = visible.Where(w => w.Title == baseline.Value.WelcomeWindowTitle).ToArray();
            var editors = visible.Where(w => w.Title == baseline.Value.DocumentIdentity?.Editor.WindowTitle).ToArray();
            if (welcomes is [var welcome] && editors is [var editor] && welcome.Handle != editor.Handle)
            {
                var inspected = await _driver.InspectStateAsync(new(process, welcome), null, cancellationToken)
                    .ConfigureAwait(false);
                if (inspected.IsSuccess && inspected.Value.State == MeituStartingState.KnownWelcome)
                    return OperationResult.Ok(new MeituTarget(process, editor));
            }
        }
        return OperationResult.Fail<MeituTarget>(FailureCode.MeituUnknownState,
            "Meitu's visible windows do not identify a unique editor or welcome page. No window was selected.");
    }

    private async Task<OperationResult<MeituReadiness>?> TryClosePreviousWorkingCopyAsync(
        MeituTarget target, MeituStateSnapshot state, CancellationToken cancellationToken)
    {
        if (CleanupReceiptPath is not { } path || !File.Exists(path)) return null;
        var baseline = _baselines.GetVerifiedBaseline();
        if (baseline.IsFailure || MeituDocumentIdentityRule.ClassifyIdentityProbeSurface(
                baseline.Value, state.Observation) is not (MeituDocumentSurfacePhase.LoadedEditor or
                MeituDocumentSurfacePhase.EnhancementResult or MeituDocumentSurfacePhase.BackgroundRemovalResult))
            return null;

        WorkspaceFileRef source;
        uint? pristineTick = null;
        try
        {
            ReparsePointGuard.RefuseAncestry(path);
            using FileStream stream = File.OpenRead(path);
            if (stream.Length > 16 * 1024) return null;
            var receipt = JsonSerializer.Deserialize<CleanupReceipt>(stream);
            if (receipt is null || receipt.ProcessId != target.Process.ProcessId ||
                receipt.StartedUtc != target.Process.StartedUtc || receipt.EditorHandle != target.Window.Handle.Value ||
                !Sha256.TryParse(receipt.SourceHash, out var sourceHash)) return null;
            source = WorkspaceFileRef.Create(receipt.Source, WorkspaceArea.Working);
            if (!MeituWorkingCopyName.IdentifiesAttempt(source)) return null;
            ReparsePointGuard.RefuseAncestry(_workspace.ResolveAbsolute(source));
            var currentSource = await InspectManagedFileAsync(source, cancellationToken).ConfigureAwait(false);
            if (currentSource.IsFailure || currentSource.Value.Sha256 != sourceHash) return null;
            if (receipt.Stage == "validated-export" && receipt.Output is { } outputPath &&
                Sha256.TryParse(receipt.OutputHash, out var outputHash))
            {
                var output = WorkspaceFileRef.Create(outputPath, WorkspaceArea.Working);
                if (!string.Equals(Path.GetDirectoryName(source.RelativePath), Path.GetDirectoryName(output.RelativePath),
                        StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(source.RelativePath, output.RelativePath, StringComparison.OrdinalIgnoreCase)) return null;
                ReparsePointGuard.RefuseAncestry(_workspace.ResolveAbsolute(output));
                var exported = await InspectManagedFileAsync(output, cancellationToken).ConfigureAwait(false);
                if (exported.IsFailure || exported.Value.Sha256 != outputHash) return null;
            }
            else if (receipt.Stage == "unprocessed" && receipt.Output is null && receipt.OutputHash is null)
            {
                var age = _clock.GetUtcNow() - receipt.RecordedUtc;
                // The Win32 input timestamp wraps every 49 days. A brief interrupted job
                // cannot span that interval, and a clock change does not grant authority.
                if (age < TimeSpan.Zero || age > TimeSpan.FromHours(24) ||
                    !PristineEditor(baseline.Value, target, state, receipt.LastInput)) return null;
                pristineTick = receipt.LastInput;
            }
            else return null;
        }
        catch (Exception ex) when (ReceiptError(ex)) { return null; }

        if (!await StillUniqueEditorAsync(target, cancellationToken).ConfigureAwait(false)) return null;
        var activated = await _driver.ActivateAsync(target, cancellationToken).ConfigureAwait(false);
        if (activated.IsFailure) return OperationResult.Fail<MeituReadiness>(activated.Failure);
        var identity = await _driver.ConfirmWorkingCopyIdentityAsync(activated.Value, source.FileName, cancellationToken)
            .ConfigureAwait(false);
        if (identity.IsFailure) return Capture<MeituReadiness>(target, identity.Failure, "startup-identity");
        if (identity.Value.State != MeituStartingState.KnownEditorWithExpectedWorkingCopy ||
            !await StillUniqueEditorAsync(target, cancellationToken).ConfigureAwait(false) ||
            (pristineTick.HasValue && !PristineEditor(baseline.Value, activated.Value, identity.Value, pristineTick)) ||
            !ForgetCleanupReceipt(claim: true) || (pristineTick.HasValue && ReadInputTick() != pristineTick))
            return OperationResult.Fail<MeituReadiness>(FailureCode.MeituUnknownState,
                "Startup cleanup could not confirm one disposable working document. No close was sent.");

        return await CloseToEmptyEditorAsync(activated.Value, cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> StillUniqueEditorAsync(MeituTarget target, CancellationToken token)
    {
        var windows = _locator.FindTopLevelWindows(target.Process);
        if (windows.IsFailure) return false;
        var editor = await SelectStartingWindowAsync(target.Process, windows.Value, token).ConfigureAwait(false);
        return editor.IsSuccess && editor.Value.Window.Handle == target.Window.Handle &&
               editor.Value.Window.IsEnabled && editor.Value.Window.OwnerHandle.IsNone;
    }

    private async Task<OperationResult<MeituReadiness>> CloseFailedCutoutForRetryAsync(
        MeituTarget target, MeituCutoutRetry prior, CancellationToken token)
    {
        OperationResult<MeituReadiness> Refuse() => OperationResult.Fail<MeituReadiness>(FailureCode.MeituUnknownState,
            "The prior cutout working copy or its neutral editor could not be verified. No close was sent.");
        if (!MeituWorkingCopyName.IdentifiesAttempt(prior.WorkingCopy)) return Refuse();
        try
        {
            var source = _workspace.ResolveAbsolute(prior.WorkingCopy);
            ReparsePointGuard.RefuseAncestry(source);
            var output = Path.GetFullPath(prior.ExpectedOutputPath);
            if (!Path.IsPathFullyQualified(prior.ExpectedOutputPath) ||
                !string.Equals(Path.GetDirectoryName(source), Path.GetDirectoryName(output), StringComparison.OrdinalIgnoreCase) ||
                string.Equals(source, output, StringComparison.OrdinalIgnoreCase)) return Refuse();
            ReparsePointGuard.RefuseAncestry(output);
            if (Path.Exists(output)) return Refuse();
            var facts = await InspectManagedFileAsync(prior.WorkingCopy, token).ConfigureAwait(false);
            if (facts.IsFailure || facts.Value.Sha256 != prior.InputHash) return Refuse();
        }
        catch (Exception ex) when (ReceiptError(ex)) { return Refuse(); }

        uint? tick = ReadInputTick();
        if (!tick.HasValue || !await StillUniqueEditorAsync(target, token).ConfigureAwait(false)) return Refuse();
        var active = await _driver.ActivateAsync(target, token).ConfigureAwait(false);
        if (active.IsFailure) return OperationResult.Fail<MeituReadiness>(active.Failure);
        var identity = await _driver.ConfirmWorkingCopyIdentityAsync(active.Value, prior.WorkingCopy.FileName, token)
            .ConfigureAwait(false);
        if (identity.IsFailure) return Capture<MeituReadiness>(target, identity.Failure, "retry-identity");
        var baseline = _baselines.GetVerifiedBaseline();
        if (baseline.IsFailure || baseline.Value.DocumentIdentity is not { } signature ||
            identity.Value.State != MeituStartingState.KnownEditorWithExpectedWorkingCopy ||
            !MeituDocumentIdentityRule.MatchesExpectedWorkingCopy(signature, prior.WorkingCopy.FileName,
                identity.Value.Observation.ObservedDocumentIdentity) ||
            !await StillUniqueEditorAsync(target, token).ConfigureAwait(false) ||
            !_driver.IsNeutralCutoutEditor(active.Value, identity.Value.Observation) || ReadInputTick() != tick)
            return Refuse();
        // Cancelling Save can leave focus on a transient Qt window. Reacquire the
        // identified editor before resolving Close and guard the final UIA dispatch.
        var foreground = await _driver.ActivateAsync(active.Value, token).ConfigureAwait(false);
        if (foreground.IsFailure) return OperationResult.Fail<MeituReadiness>(foreground.Failure);
        OperationFailure? StopBeforeClose() =>
            _driver.IsNeutralCutoutEditor(foreground.Value, identity.Value.Observation) && ReadInputTick() == tick
                ? null : Refuse().Failure;
        return await CloseToEmptyEditorAsync(foreground.Value, token, StopBeforeClose).ConfigureAwait(false);
    }

    private async Task<OperationResult<MeituReadiness>> CloseToEmptyEditorAsync(MeituTarget target, CancellationToken cancellationToken,
        Func<OperationFailure?>? stopBeforeClose = null)
    {
        var closed = await _driver.CloseDocumentAsync(target, cancellationToken, stopBeforeClose).ConfigureAwait(false);
        if (closed.IsFailure) return Capture<MeituReadiness>(target, closed.Failure, "startup-close");
        var empty = await _driver.InspectStateAsync(closed.Value, null, cancellationToken).ConfigureAwait(false);
        if (empty.IsFailure) return OperationResult.Fail<MeituReadiness>(empty.Failure);
        if (empty.Value.State != MeituStartingState.KnownEditorEmpty)
            return Capture<MeituReadiness>(closed.Value, UnsafeState(empty.Value, false), "startup-not-empty");
        ExternalAppFocusHandoff.MarkEmptyEditor(closed.Value.Window);
        return OperationResult.Ok(new MeituReadiness(closed.Value, empty.Value, WasLaunched: false));
    }
}


public sealed partial class GuardedMeituUiDriver
{
    public bool HasPristineHistory(MeituTarget target)
    {
        if (RefreshOwnedWindow(target).IsFailure) return false;
        var adjust = FindKnownElement(target, KnownMeituElement.EditorBackgroundRemovalReturn);
        if (adjust.IsFailure) return false;
        var selected = _elements.Describe(adjust.Value);
        if (selected.IsFailure || selected.Value.IsSelected != true) return false;
        var undo = ReadHistoryButton(target, MeituHistoryButton.Undo);
        var redo = ReadHistoryButton(target, MeituHistoryButton.Redo);
        return undo.IsSuccess && !undo.Value.Identity.IsEnabled && redo.IsSuccess && !redo.Value.Identity.IsEnabled;
    }
}
