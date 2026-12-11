using System.Collections.Immutable;
using PrintFlow.Domain.Results;
using PrintFlow.Domain.Sessions;
using PrintFlow.Infrastructure.Automation;
using PrintFlow.Workflow.Ports;

namespace PrintFlow.Infrastructure.Adapters.Meitu;

public sealed partial class GuardedMeituUiDriver
{
    private async Task<OperationResult<MeituTarget>> WaitForBackgroundRemovalReturnAsync(
        MeituTarget target, string fileName, string identity, MeituBackgroundRemovalSignature signature,
        IAutomationStopSignal stop, CancellationToken cancellationToken)
    {
        var baseline = _baselines.GetVerifiedBaseline();
        if (baseline.IsFailure) return OperationResult.Fail<MeituTarget>(baseline.Failure);
        DateTimeOffset deadline = _clock.GetUtcNow() + _options.DialogTimeout;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (StopBeforeExport(stop) is { } stopped) return OperationResult.Fail<MeituTarget>(stopped);
            var read = await InspectStateCoreAsync(target, fileName, identity, cancellationToken).ConfigureAwait(false);
            if (read.IsFailure) return OperationResult.Fail<MeituTarget>(read.Failure);
            if (StopBeforeExport(stop) is { } stoppedDuringRead) return OperationResult.Fail<MeituTarget>(stoppedDuringRead);
            var observation = read.Value.Observation;
            MeituBackgroundRemovalPhase phase = MeituBackgroundRemovalRule.Classify(signature, observation);
            if (read.Value.State == MeituStartingState.KnownModal || !observation.MainWindowEnabled ||
                !observation.OwnedDialogTitles.IsDefaultOrEmpty || observation.WindowTitle != target.Window.Title ||
                phase == MeituBackgroundRemovalPhase.Busy || read.Value.State == MeituStartingState.Busy)
                return OperationResult.Fail<MeituTarget>(FailureCode.MeituUnknownState,
                    "The owned editor became blocked, Busy or changed while returning from cutout. No identity probe or export was invoked.");

            if (phase == MeituBackgroundRemovalPhase.Unobserved &&
                MeituDocumentIdentityRule.ClassifyIdentityProbeSurface(baseline.Value, observation) == MeituDocumentSurfacePhase.LoadedEditor &&
                read.Value.State == MeituStartingState.KnownEditorWithExpectedWorkingCopy)
                return await ReacquireEditorAsync(target, fileName, identity, cancellationToken).ConfigureAwait(false);

            if (_clock.GetUtcNow() >= deadline)
                return OperationResult.Fail<MeituTarget>(FailureCode.Timeout,
                    "The previous cutout panel did not retire after the signed Adjust return. No identity probe or export was invoked.");
            // Returning is asynchronous in Qt. Persistent old result controls are observed only;
            // Save is withheld until the ordinary loaded editor is positively established.
            await Task.Delay(_options.PollInterval, _clock, cancellationToken).ConfigureAwait(false);
        }
    }

    // Meitu 7.9's automatic-selection panel: label -> QWidget -> CMattingIconButton.
    // The other two mattingnew modules have identical ids, so the exact marker is essential.
    private const string RecognitionModuleSuffix =
        ".MattingNewParameterWidget.widget.stackedMattingWidget.page1.scrollArea.qt_scrollarea_viewport.scrollAreaWidgetContents.mattingnew";
    private static readonly ImmutableArray<string> RecognitionLabels =
        ["关闭\n", "人像\n宠物", "商品\n货物", "图标\n印章"];

    private OperationResult<UiElementRef> FindRecognitionModule(MeituTarget target, string title) =>
        FindBackgroundRemovalOwner(target, target.Window.Handle, title,
            new MeituOwnedControlShape("Text", "QLabel", ".titleLabel", "CheckBox", "ModuleButton",
                RecognitionModuleSuffix, ".buttonWidget.titleLabel", 2, UiPatternKind.Invoke));

    private sealed record NeutralCutoutPanel(UiElementRef Module, bool Expanded, UiElementIdentity Apply);

    public bool IsNeutralCutoutEditor(MeituTarget target, MeituObservation observation) =>
        ReadNeutralCutoutPanel(target, observation) is not null;

    private MeituStateSnapshot MarkNeutralCutoutEditor(MeituTarget target, MeituStateSnapshot snapshot, MeituBaseline baseline)
    {
        if (snapshot.State is not (MeituStartingState.Unknown or MeituStartingState.KnownEditorWithExpectedWorkingCopy) ||
            !IsNeutralCutoutEditor(target, snapshot.Observation))
            return snapshot;
        return MeituStateClassifier.Classify(baseline, snapshot.Observation with { NeutralCutoutEditorObserved = true });
    }

    // On first entry, Meitu 7.9 can open manual repair with neither a result nor an
    // automatic run. The disabled result button and empty history separate this surface
    // from an active preview and from an original restored by Undo.
    private NeutralCutoutPanel? ReadNeutralCutoutPanel(MeituTarget target, MeituObservation observation)
    {
        var baseline = _baselines.GetVerifiedBaseline();
        if (baseline.IsFailure || baseline.Value.BackgroundRemoval is not { } signature ||
            observation.WindowTitle != baseline.Value.DocumentIdentity?.Editor.WindowTitle ||
            observation.WindowTitle != target.Window.Title || !observation.MainWindowEnabled ||
            !observation.OwnedDialogTitles.IsDefaultOrEmpty ||
            MeituBackgroundRemovalRule.Classify(signature, observation) != MeituBackgroundRemovalPhase.Unobserved ||
            (baseline.Value.Enhancement is { } enhancement &&
             MeituEnhancementRule.Classify(enhancement, observation) != MeituEnhancementPhase.Unobserved))
            return null;

        var apply = FindButtonLabels(target.Window.Handle, "应用到背景", "QPushButton");
        if (apply.IsFailure || apply.Value.Count != 1) return null;
        var disabledApply = _elements.Describe(apply.Value[0]);
        if (disabledApply.IsFailure || !MeituRecognitionReapplyRule.IsNeutralApplyButton(disabledApply.Value, target.Process.ProcessId))
            return null;

        var automatic = FindRecognitionModule(target, "自动选择");
        var local = FindRecognitionModule(target, "局部抠图");
        var manual = FindRecognitionModule(target, "手动修补");
        if (automatic.IsFailure || local.IsFailure || manual.IsFailure) return null;
        bool? Expanded(UiElementRef module)
        {
            var item = _elements.Describe(module);
            return item.IsSuccess && item.Value.Supports(UiPatternKind.Toggle) ? item.Value.IsSelected : null;
        }

        if (Expanded(automatic.Value) is not { } expanded || Expanded(local.Value) != false ||
            Expanded(manual.Value) is not { } manualExpanded || (!expanded && !manualExpanded))
            return null;
        var undo = ReadHistoryButton(target, MeituHistoryButton.Undo);
        var redo = ReadHistoryButton(target, MeituHistoryButton.Redo);
        if (undo.IsFailure || redo.IsFailure || undo.Value.Identity.IsEnabled || redo.Value.Identity.IsEnabled)
            return null;
        if (expanded)
        {
            var selected = ReadSelectedRecognizer(target);
            if (selected.IsFailure || selected.Value != 0) return null;
        }
        else if (!RecognizerChoicesAreHidden(target))
            return null;
        return new NeutralCutoutPanel(automatic.Value, expanded, disabledApply.Value);
    }

    private bool RecognizerChoicesAreHidden(MeituTarget target)
    {
        var choices = _elements.FindAll(target.Window.Handle, new UiElementQuery(UiControlKind.Any, ClassName: "CMattingIconButton"));
        if (choices.IsFailure) return false;
        foreach (var choice in choices.Value)
        {
            var item = _elements.Describe(choice);
            if (item.IsFailure || (item.Value.AutomationId.Contains(RecognitionModuleSuffix + ".centerWidget.item1.container1.btnSod",
                    StringComparison.Ordinal) && !item.Value.IsOffscreen && !item.Value.Bounds.IsEmpty))
                return false;
        }
        var markers = _elements.FindAll(target.Window.Handle, new UiElementQuery(UiControlKind.Text));
        if (markers.IsFailure) return false;
        foreach (var marker in markers.Value)
        {
            if (!RecognitionLabels.Any(label => MeituButtonLabel.Matches(marker.Name, label))) continue;
            var description = _elements.Describe(marker);
            if (description.IsFailure || (!description.Value.IsOffscreen && !description.Value.Bounds.IsEmpty))
                return false;
        }
        return true;
    }

    private MeituObservation ObserveBackgroundRemovalResultControl(MeituTarget target, MeituObservation observation)
    {
        // Expanded Meitu 7.9 preview uses this label in place of 移除背景. Text alone does
        // not grant the alternative completion marker: the exact native button must agree.
        if (!observation.VisibleTexts.Any(text => MeituButtonLabel.Matches(text, "应用到背景"))) return observation;
        var control = FindSignedControl(target, target.Window.Handle,
            new MeituControlSignature("应用到背景", MeituRecognitionReapplyRule.ApplySuffix, "Button", "QPushButton", UiPatternKind.Invoke));
        bool observed = false;
        if (control.IsSuccess)
        {
            var described = _elements.Describe(control.Value);
            observed = described.IsSuccess && !described.Value.Bounds.IsEmpty;
        }
        return observation with { BackgroundRemovalApplyControlObserved = observed };
    }

    private static string RecognitionModeName(BackgroundRemovalMode mode) => mode switch
    {
        BackgroundRemovalMode.Automatic => "自动选择",
        BackgroundRemovalMode.PortraitPets => "人像宠物",
        BackgroundRemovalMode.Products => "商品货物",
        BackgroundRemovalMode.LogosStamps => "图标印章",
        _ => throw new ArgumentOutOfRangeException(nameof(mode)),
    };

    private OperationResult<UiElementRef> FindRecognizer(MeituTarget target, int index)
    {
        return FindBackgroundRemovalOwner(target, target.Window.Handle, RecognitionLabels[index],
            new MeituOwnedControlShape("Text", "QLabel", ".widget.label", "CheckBox", "CMattingIconButton",
                RecognitionModuleSuffix + ".centerWidget.item1.container1.btnSod" + index,
                ".widget.label", 2, UiPatternKind.Invoke) { AlternateMarkerClassName = "WordWrapLabel" });
    }

    private OperationResult<int> ReadSelectedRecognizer(MeituTarget target)
    {
        int selected = -1;
        for (int index = 0; index < 4; index++)
        {
            var control = FindRecognizer(target, index);
            if (control.IsFailure) return OperationResult.Fail<int>(control.Failure);
            var described = _elements.Describe(control.Value);
            if (described.IsFailure) return OperationResult.Fail<int>(described.Failure);
            if (described.Value.IsSelected is not { } isSelected)
                return OperationResult.Fail<int>(FailureCode.MeituUnknownState, "Meitu did not expose the recognizer's selected state. No result may be exported.");
            if (!isSelected) continue;
            if (selected >= 0)
                return OperationResult.Fail<int>(FailureCode.MeituUnknownState, "More than one Meitu recognizer is selected. No result may be exported.");
            selected = index;
        }

        return selected < 0
            ? OperationResult.Fail<int>(FailureCode.MeituUnknownState, "No Meitu recognizer is positively selected. No result may be exported.")
            : OperationResult.Ok(selected);
    }

    private OperationResult<ImmutableArray<UiElementIdentity>> ReadRecognizerTransitionControls(MeituTarget target)
    {
        ImmutableArray<UiElementIdentity>.Builder controls = ImmutableArray.CreateBuilder<UiElementIdentity>(6);
        for (int index = 0; index < 4; index++)
        {
            var control = FindRecognizer(target, index);
            if (control.IsFailure) return OperationResult.Fail<ImmutableArray<UiElementIdentity>>(control.Failure);
            var described = _elements.Describe(control.Value);
            if (described.IsFailure) return OperationResult.Fail<ImmutableArray<UiElementIdentity>>(described.Failure);
            controls.Add(described.Value);
        }

        foreach (var history in new[] { MeituHistoryButton.Undo, MeituHistoryButton.Redo })
        {
            // Disabled is meaningful evidence here: Undo/Redo reverse their enabled states
            // between a positively restored original and a newly applied recognizer result.
            var button = ReadHistoryButton(target, history);
            if (button.IsFailure) return OperationResult.Fail<ImmutableArray<UiElementIdentity>>(button.Failure);
            controls.Add(button.Value.Identity);
        }
        return OperationResult.Ok(controls.MoveToImmutable());
    }

    private OperationResult<(UiElementRef Element, UiElementIdentity Identity)> ReadHistoryButton(
        MeituTarget target, MeituHistoryButton history)
    {
        var found = _elements.FindAll(target.Window.Handle,
            new UiElementQuery(UiControlKind.Button, AutomationId: history.AutomationId));
        if (found.IsFailure) return OperationResult.Fail<(UiElementRef, UiElementIdentity)>(found.Failure);
        if (found.Value.Count == 1)
        {
            var element = found.Value[0];
            var item = _elements.Describe(element);
            if (item.IsFailure) return OperationResult.Fail<(UiElementRef, UiElementIdentity)>(item.Failure);
            if (history.Matches(item.Value, target.Process.ProcessId))
                return OperationResult.Ok((element, item.Value));
        }
        return OperationResult.Fail<(UiElementRef, UiElementIdentity)>(OperationFailure.Create(
            FailureCode.MeituUnknownState, $"The native history control '{history.AutomationId}' is missing, ambiguous or unrecognized.",
            context: found.Value.Count == 0 ? new Dictionary<string, string> { ["controlLookup"] = "absent" } : null));
    }

    private static OperationFailure? StopBeforeRecognizerInput(IAutomationStopSignal stop)
    {
        if (stop.Phase != ExternalOperationPhase.OperationRequested) return StopBeforeExport(stop);
        return stop.RequestedMode is { } mode ? OperationFailure.Create(FailureCode.Cancelled,
            "The operator stopped recognizer selection before a result was observed.",
            isRetryable: true, context: new Dictionary<string, string>
            {
                ["stopMode"] = mode.ToString(), ["phase"] = stop.Phase.ToString(),
                ["inputSent"] = "false", ["exported"] = "false", ["revisionCreated"] = "false",
            }) : null;
    }

    private async Task<OperationResult<Unit>> InvokeRecognizerControlAsync(
        MeituTarget target, UiElementRef control, MeituBackgroundRemovalSignature signature,
        string fileName, string identity, IAutomationStopSignal stop, CancellationToken cancellationToken,
        bool allowClosedRecognizer = false, bool? expectedNeutralExpanded = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        stop.ReportPhase(expectedNeutralExpanded.HasValue
            ? ExternalOperationPhase.OperationRequested : ExternalOperationPhase.CompletedBeforeExport);
        if (StopBeforeRecognizerInput(stop) is { } stopped) return OperationResult.Fail<Unit>(stopped);
        var verified = await VerifyTargetAsync(target, cancellationToken).ConfigureAwait(false);
        if (verified.IsFailure) return OperationResult.Fail<Unit>(verified.Failure);
        var state = ReadBackgroundRemovalPhaseSnapshot(target, fileName, identity, signature);
        if (state.IsFailure) return OperationResult.Fail<Unit>(state.Failure);
        MeituBackgroundRemovalPhase phase = MeituBackgroundRemovalRule.Classify(signature, state.Value.Observation);
        bool ready = phase == MeituBackgroundRemovalPhase.Complete;
        if (expectedNeutralExpanded is { } expanded)
        {
            var neutral = ReadNeutralCutoutPanel(target, state.Value.Observation);
            ready = neutral?.Expanded == expanded;
            if (ready && !expanded) control = neutral!.Module;
        }
        else if (!ready && allowClosedRecognizer && phase != MeituBackgroundRemovalPhase.Busy &&
            signature.Completion.RequiredMarkers.Contains("移除背景"))
        {
            // Undo removes the result and disables Apply. It is a neutral preparation state,
            // corroborated by all four remaining panel markers and the four exact native toggles.
            var selected = ReadSelectedRecognizer(target);
            ready = selected.IsSuccess && selected.Value == 0 &&
                signature.Completion.RequiredMarkers.Where(marker => marker != "移除背景").All(marker =>
                    state.Value.Observation.VisibleTexts.Any(text => text.Contains(marker, StringComparison.Ordinal)));
        }
        if (!ready || state.Value.State == MeituStartingState.KnownModal)
            return OperationResult.Fail<Unit>(FailureCode.MeituUnknownState,
                $"The owned cutout state changed before recognizer input (phase {phase}; closed recognizer allowed: {allowClosedRecognizer}). No selection input was sent.");
        var stillOurs = await VerifyTargetAsync(target, cancellationToken).ConfigureAwait(false);
        if (stillOurs.IsFailure) return OperationResult.Fail<Unit>(stillOurs.Failure);
        if (StopBeforeRecognizerInput(stop) is { } stoppedAtInput) return OperationResult.Fail<Unit>(stoppedAtInput);
        return _elements.Invoke(control);
    }

    private async Task<OperationResult<MeituRecognizerRun>> SelectBackgroundRecognizerAsync(
        MeituTarget target, string fileName, string identity, MeituBackgroundRemovalSignature signature,
        BackgroundRemovalMode mode,
        IAutomationStopSignal stop, CancellationToken cancellationToken, bool neutralEntry)
    {
        int requested = mode switch { BackgroundRemovalMode.Automatic => 0, BackgroundRemovalMode.PortraitPets => 1, BackgroundRemovalMode.Products => 2, BackgroundRemovalMode.LogosStamps => 3, _ => throw new ArgumentOutOfRangeException(nameof(mode)) };
        Task<OperationResult<T>> ReadPanelControlAsync<T>(Func<OperationResult<T>> read) =>
            ReadMountedControlAsync(read, () => VerifyTargetAsync(target, cancellationToken),
                () => StopBeforeRecognizerInput(stop), cancellationToken);

        var desired = await ReadPanelControlAsync(() => FindRecognizer(target, requested)).ConfigureAwait(false);
        if (desired.IsFailure)
        {
            if (desired.Failure.Code is FailureCode.Cancelled or FailureCode.MeituTargetLost) return desired.Failure;
            var module = await ReadPanelControlAsync(() => FindRecognitionModule(target, "自动选择")).ConfigureAwait(false);
            if (module.IsFailure) return OperationResult.Fail<MeituRecognizerRun>(module.Failure);
            var moduleState = _elements.Describe(module.Value);
            if (moduleState.IsFailure) return OperationResult.Fail<MeituRecognizerRun>(moduleState.Failure);
            if (moduleState.Value.IsSelected != false)
                return OperationResult.Fail<MeituRecognizerRun>(desired.Failure);
            // A collapsed module has no visible option markers. Visible but rejected controls
            // are a structural failure, never permission to try a different input.
            if (!RecognizerChoicesAreHidden(target)) return OperationResult.Fail<MeituRecognizerRun>(desired.Failure);
            var expanded = await InvokeRecognizerControlAsync(target, module.Value, signature, fileName, identity, stop, cancellationToken,
                expectedNeutralExpanded: neutralEntry ? false : null).ConfigureAwait(false);
            if (expanded.IsFailure) return OperationResult.Fail<MeituRecognizerRun>(expanded.Failure);
            DateTimeOffset deadline = _clock.GetUtcNow() + _options.DialogTimeout;
            do
            {
                await Task.Delay(_options.PollInterval, _clock, cancellationToken).ConfigureAwait(false);
                if (StopBeforeRecognizerInput(stop) is { } stoppedWhileExpanding)
                    return OperationResult.Fail<MeituRecognizerRun>(stoppedWhileExpanding);
                desired = FindRecognizer(target, requested);
            } while (desired.IsFailure && _clock.GetUtcNow() < deadline);
            if (desired.IsFailure) return OperationResult.Fail<MeituRecognizerRun>(desired.Failure);
        }

        // Expanding the automatic module can itself start recognition on some Meitu states.
        // Observe it to completion before reading the selected recognizer or undoing anything.
        var entryCompletion = await AwaitBackgroundRemovalPhaseAsync(target, fileName, identity, signature,
            MeituBackgroundRemovalPhase.Complete, _options.BackgroundRemovalCompletionTimeout, stop, cancellationToken,
            neutralPanel: neutralEntry ? NeutralPanelWait.AfterExpansion : NeutralPanelWait.None).ConfigureAwait(false);
        if (entryCompletion.IsFailure) return OperationResult.Fail<MeituRecognizerRun>(entryCompletion.Failure);
        bool startFromNeutral = MeituBackgroundRemovalRule.Classify(signature, entryCompletion.Value.Observation) ==
            MeituBackgroundRemovalPhase.Unobserved;
        var selected = await ReadPanelControlAsync(() => ReadSelectedRecognizer(target)).ConfigureAwait(false);
        if (selected.IsFailure) return OperationResult.Fail<MeituRecognizerRun>(selected.Failure);
        if (startFromNeutral && selected.Value != 0)
            return OperationResult.Fail<MeituRecognizerRun>(FailureCode.MeituUnknownState,
                "Meitu changed the recognizer while the neutral cutout panel was being confirmed.");
        if (mode == BackgroundRemovalMode.Automatic)
        {
            if (selected.Value == 0)
                return OperationResult.Fail<MeituRecognizerRun>(OperationFailure.Create(FailureCode.PreconditionNotMet,
                    "Meitu left automatic recognition off. Select Portrait/Pets, Products or Logos/Stamps for the reviewed image.",
                    isRetryable: true, messageKey: "Failure_MeituRecognizerSelectionRequired",
                    context: new Dictionary<string, string> { ["recognizerSelectionRequired"] = "true" }));
            requested = selected.Value;
        }

        // Opening this page can auto-detect immediately. Its completed result belongs to this
        // load, but must be undone before applying the operator's recognizer, even if it chose
        // the same mode. The recognizer's "关闭" state plus enabled Redo corroborates the undo.
        bool entryResultUndone = selected.Value != 0;
        if (entryResultUndone)
        {
            var undo = await ReadPanelControlAsync(() => ReadHistoryButton(target, MeituHistoryButton.Undo)).ConfigureAwait(false);
            if (undo.IsFailure) return OperationResult.Fail<MeituRecognizerRun>(undo.Failure);
            if (!undo.Value.Identity.IsEnabled)
                return OperationResult.Fail<MeituRecognizerRun>(FailureCode.MeituUnknownState, "The recognizer's Undo button is disabled.");
            var undone = await InvokeRecognizerControlAsync(target, undo.Value.Element, signature, fileName, identity, stop, cancellationToken).ConfigureAwait(false);
            if (undone.IsFailure) return OperationResult.Fail<MeituRecognizerRun>(undone.Failure);
            DateTimeOffset undoDeadline = _clock.GetUtcNow() + _options.DialogTimeout;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (StopBeforeExport(stop) is { } stoppedAfterUndo)
                    return OperationResult.Fail<MeituRecognizerRun>(stoppedAfterUndo);
                selected = ReadSelectedRecognizer(target);
                var redo = ReadHistoryButton(target, MeituHistoryButton.Redo);
                if (selected.IsSuccess && selected.Value == 0 && redo.IsSuccess && redo.Value.Identity.IsEnabled) break;
                if (_clock.GetUtcNow() >= undoDeadline)
                    return OperationResult.Fail<MeituRecognizerRun>(FailureCode.MeituUnknownState,
                        "Meitu's entry auto-recognition was not positively undone. No recognizer was reapplied and no result may be exported.");
                await Task.Delay(_options.PollInterval, _clock, cancellationToken).ConfigureAwait(false);
            }
        }

        // Correlate the selected recognizer's own run. Cached results can finish during Invoke;
        // they require the original-to-result toggle and Undo/Redo transition instead of Busy.
        var beforeReapply = ReadBackgroundRemovalPhaseSnapshot(target, fileName, identity, signature);
        if (beforeReapply.IsFailure) return OperationResult.Fail<MeituRecognizerRun>(beforeReapply.Failure);
        var neutralBeforeInput = startFromNeutral ? ReadNeutralCutoutPanel(target, beforeReapply.Value.Observation) : null;
        if (startFromNeutral && neutralBeforeInput is not { Expanded: true })
            return OperationResult.Fail<MeituRecognizerRun>(FailureCode.MeituUnknownState,
                "The original cutout panel changed before recognizer selection.");
        var beforeControls = ReadRecognizerTransitionControls(target);
        if (beforeControls.IsFailure) return OperationResult.Fail<MeituRecognizerRun>(beforeControls.Failure);
        desired = FindRecognizer(target, requested);
        if (desired.IsFailure) return OperationResult.Fail<MeituRecognizerRun>(desired.Failure);
        var invoked = await InvokeRecognizerControlAsync(target, desired.Value, signature, fileName, identity, stop, cancellationToken,
            allowClosedRecognizer: true, expectedNeutralExpanded: startFromNeutral ? true : null).ConfigureAwait(false);
        if (invoked.IsFailure) return OperationResult.Fail<MeituRecognizerRun>(invoked.Failure);
        var busy = await AwaitBackgroundRemovalPhaseAsync(target, fileName, identity, signature,
            MeituBackgroundRemovalPhase.Busy, _options.BackgroundRemovalBusyTimeout, stop, cancellationToken,
            allowCompletedEntry: true).ConfigureAwait(false);
        if (busy.IsFailure) return OperationResult.Fail<MeituRecognizerRun>(busy.Failure);
        var completion = await AwaitBackgroundRemovalPhaseAsync(target, fileName, identity, signature,
            MeituBackgroundRemovalPhase.Complete, _options.BackgroundRemovalCompletionTimeout, stop, cancellationToken).ConfigureAwait(false);
        if (completion.IsFailure) return OperationResult.Fail<MeituRecognizerRun>(completion.Failure);
        selected = ReadSelectedRecognizer(target);
        if (selected.IsFailure) return OperationResult.Fail<MeituRecognizerRun>(selected.Failure);
        if (selected.Value != requested)
            return OperationResult.Fail<MeituRecognizerRun>(FailureCode.MeituUnknownState,
                $"Meitu selected recognizer {selected.Value}, but {RecognitionModeName(mode)} was requested. No result may be exported.");
        var afterControls = ReadRecognizerTransitionControls(target);
        if (afterControls.IsFailure) return OperationResult.Fail<MeituRecognizerRun>(afterControls.Failure);
        var evidence = new MeituRecognitionReapplyEvidence(requested, beforeReapply.Value, completion.Value,
            beforeControls.Value, afterControls.Value) { NeutralApplyControl = neutralBeforeInput?.Apply };
        bool transitionProven = (startFromNeutral || entryResultUndone) && MeituRecognitionReapplyRule.IsValid(
            evidence, target.Process.ProcessId, identity, signature);
        bool busyObserved = MeituBackgroundRemovalRule.Classify(signature, busy.Value.Observation) == MeituBackgroundRemovalPhase.Busy;
        if (!busyObserved && !transitionProven)
            return OperationResult.Fail<MeituRecognizerRun>(FailureCode.MeituUnknownState,
                "The recognizer produced neither observable Busy nor a verified original-to-result history transition. No result may be exported.");
        return OperationResult.Ok(new MeituRecognizerRun(busyObserved ? busy.Value : null, completion.Value,
            transitionProven ? evidence : null));
    }

    private sealed record MeituRecognizerRun(MeituStateSnapshot? Busy, MeituStateSnapshot Completion,
        MeituRecognitionReapplyEvidence? Evidence);
}
