using System.Globalization;
using PrintFlow.Infrastructure.Imaging;
using System.IO;
using PrintFlow.Domain.Files;
using PrintFlow.Domain.Outputs;
using PrintFlow.Domain.Results;
using PrintFlow.Infrastructure.Automation;
using PrintFlow.Workflow.Ports;

namespace PrintFlow.Infrastructure.Adapters.Photoshop;

/// <summary>
/// The production Photoshop adapter (Epic 11400 Part A §4, §19).
/// </summary>
/// <remarks>
/// It implements two interfaces that mean very different things, and the difference is the whole
/// design of this slice.
/// <list type="bullet">
///   <item><see cref="IPhotoshopAutomationFoundation"/> is complete for Part A: it verifies the
///         accepted binary, attaches or launches, recognises the screen, opens exactly one
///         managed Working file, and proves by absolute path which document got loaded.</item>
///   <item><see cref="IPhotoshopPreparationAutomation"/> adds B1A.3's closed in-memory size and
///         resolution operation plus factual read-back. It produces no file and is not a
///         workflow-success surface.</item>
///   <item><see cref="IPhotoshopTiffAutomation"/> adds C1's separate controlled Save As Copy and
///         factual independent TIFF validation. Its result is an Infrastructure candidate, not
///         workflow output success.</item>
///   <item><see cref="IPhotoshopOutputProcessor"/> — the workflow seam — is C2A's addition. It
///         <b>composes</b> the seams above in one fixed order and returns an
///         <c>AdapterOutput</c> built from the validated candidate and nothing else. It creates
///         no Revision, PrintOutput or review decision: <c>SessionService</c> remains the sole
///         Workflow authority over all three (§10).</item>
/// </list>
/// <see cref="Mode"/> is <see cref="AdapterExecutionMode.Production"/>, so
/// <c>IEnvironmentGate</c> remains authoritative over every step this adapter would back. The
/// adapter neither consults nor bypasses the gate; it declares what it is and lets
/// <c>SessionService</c> apply the gate before calling.
/// </remarks>
public sealed partial class ProductionPhotoshopOutputProcessor :
    IPhotoshopOutputProcessor,
    IPhotoshopTiffAutomation,
    IPhotoshopRetainedProbeCloser
{
    internal DesktopOperationProgress Progress { get; init; } = new();
    private readonly IPhotoshopBaselineProvider _baselines;
    private readonly IExternalAppWindowLocator _locator;
    private readonly IPhotoshopUiDriver _driver;
    private readonly IWorkspace _workspace;
    private readonly PhotoshopAutomationOptions _options;
    private readonly TimeProvider _clock;
    private readonly GuardedPhotoshopDocumentPreparer _preparer;
    private readonly GuardedPhotoshopW1Executor _w1;
    private readonly GuardedPhotoshopTiffSaver _tiff;
    private readonly IPhotoshopRuntimeFactReader? _runtimeFacts;

    internal IPhotoshopToolNativeBridge ToolNative { get; init; } = new RotPhotoshopToolNativeBridge();

    public ProductionPhotoshopOutputProcessor(
        IPhotoshopBaselineProvider baselines,
        IExternalAppWindowLocator locator,
        IPhotoshopUiDriver driver,
        IWorkspace workspace,
        PhotoshopAutomationOptions options,
        TimeProvider clock)
        : this(
            baselines,
            locator,
            driver,
            workspace,
            options,
            clock,
            new RotPhotoshopPreparationNativeBridge(),
            new RotPhotoshopW1NativeBridge(),
            new RotPhotoshopTiffNativeBridge(),
            new ProductionTiffInspector(),
            new FileSystemPhotoshopTiffFileProbe(),
            runtimeFacts: null)
    {
    }

    internal ProductionPhotoshopOutputProcessor(
        IPhotoshopBaselineProvider baselines,
        IExternalAppWindowLocator locator,
        IPhotoshopUiDriver driver,
        IWorkspace workspace,
        PhotoshopAutomationOptions options,
        TimeProvider clock,
        IPhotoshopRuntimeFactReader runtimeFacts)
        : this(baselines, locator, driver, workspace, options, clock,
            new RotPhotoshopPreparationNativeBridge(), new RotPhotoshopW1NativeBridge(),
            new RotPhotoshopTiffNativeBridge(), new ProductionTiffInspector(),
            new FileSystemPhotoshopTiffFileProbe(), runtimeFacts)
    {
    }

    internal ProductionPhotoshopOutputProcessor(
        IPhotoshopBaselineProvider baselines,
        IExternalAppWindowLocator locator,
        IPhotoshopUiDriver driver,
        IWorkspace workspace,
        PhotoshopAutomationOptions options,
        TimeProvider clock,
        IPhotoshopPreparationNativeBridge nativeBridge)
        : this(baselines, locator, driver, workspace, options, clock, nativeBridge,
            new RotPhotoshopW1NativeBridge(), new RotPhotoshopTiffNativeBridge(),
            new ProductionTiffInspector(), new FileSystemPhotoshopTiffFileProbe())
    {
    }

    internal ProductionPhotoshopOutputProcessor(
        IPhotoshopBaselineProvider baselines,
        IExternalAppWindowLocator locator,
        IPhotoshopUiDriver driver,
        IWorkspace workspace,
        PhotoshopAutomationOptions options,
        TimeProvider clock,
        IPhotoshopPreparationNativeBridge nativeBridge,
        IPhotoshopW1NativeBridge w1NativeBridge)
        : this(baselines, locator, driver, workspace, options, clock, nativeBridge, w1NativeBridge,
            new RotPhotoshopTiffNativeBridge(), new ProductionTiffInspector(),
            new FileSystemPhotoshopTiffFileProbe())
    {
    }

    internal ProductionPhotoshopOutputProcessor(
        IPhotoshopBaselineProvider baselines,
        IExternalAppWindowLocator locator,
        IPhotoshopUiDriver driver,
        IWorkspace workspace,
        PhotoshopAutomationOptions options,
        TimeProvider clock,
        IPhotoshopPreparationNativeBridge nativeBridge,
        IPhotoshopW1NativeBridge w1NativeBridge,
        IPhotoshopTiffNativeBridge tiffNativeBridge,
        IProductionTiffInspector tiffInspector,
        IPhotoshopTiffFileProbe tiffProbe,
        IPhotoshopRuntimeFactReader? runtimeFacts = null)
    {
        ArgumentNullException.ThrowIfNull(baselines);
        ArgumentNullException.ThrowIfNull(locator);
        ArgumentNullException.ThrowIfNull(driver);
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(nativeBridge);
        ArgumentNullException.ThrowIfNull(w1NativeBridge);
        ArgumentNullException.ThrowIfNull(tiffNativeBridge);
        ArgumentNullException.ThrowIfNull(tiffInspector);
        ArgumentNullException.ThrowIfNull(tiffProbe);

        _baselines = baselines;
        _locator = locator;
        _driver = driver;
        _workspace = workspace;
        _options = options;
        _clock = clock;
        _runtimeFacts = runtimeFacts;
        _preparer = new GuardedPhotoshopDocumentPreparer(baselines, locator, driver, nativeBridge);
        _w1 = new GuardedPhotoshopW1Executor(baselines, _preparer, w1NativeBridge);
        _tiff = new GuardedPhotoshopTiffSaver(
            baselines, _preparer, tiffNativeBridge, tiffInspector, tiffProbe,
            workspace, options, clock);
    }

    /// <inheritdoc />
    public string AdapterId => "photoshop-cc2019-production-v1";

    /// <inheritdoc />
    public AdapterExecutionMode Mode => AdapterExecutionMode.Production;

    /// <inheritdoc />
    public Task<OperationResult<PhotoshopPreparedDocument>> PrepareDocumentAsync(
        PhotoshopOpenedDocument document,
        PhotoshopPreparation preparation,
        CancellationToken cancellationToken) =>
        _preparer.PrepareDocumentAsync(document, preparation, cancellationToken);

    /// <inheritdoc />
    public Task<OperationResult<PhotoshopW1PreparedDocument>> ExecuteW1Async(
        PhotoshopOpenedDocument opened,
        PhotoshopPreparedDocument prepared,
        WhiteUnderbaseBranch branch,
        CancellationToken cancellationToken) =>
        _w1.ExecuteW1Async(opened, prepared, branch, cancellationToken);

    /// <inheritdoc />
    public Task<OperationResult<PhotoshopValidatedTiffCandidate>> SaveProductionTiffAsync(
        PhotoshopOpenedDocument opened,
        PhotoshopW1PreparedDocument prepared,
        WorkspaceFileRef expectedOutput,
        CancellationToken cancellationToken) =>
        _tiff.SaveProductionTiffAsync(opened, prepared, expectedOutput, cancellationToken);

    // -----------------------------------------------------------------------------------
    // Workflow seam — C2A composes the accepted stages into one workflow operation
    // -----------------------------------------------------------------------------------

    /// <summary>
    /// Runs the whole production operation and returns workflow output only for a TIFF that
    /// independently validated (Epic 11400 Part C2A §4, §5).
    /// </summary>
    /// <remarks>
    /// This method is deliberately a <i>composition</i> and contains no automation of its own.
    /// Every stage below is an already accepted seam with its own guards and its own tests, and
    /// re-implementing any of them here — a second resize, a second Action invocation, a second
    /// TIFF writer — would create a production path nothing had reviewed. What C2A adds is the
    /// order and the refusal to skip ahead in it.
    /// <para>
    /// The order is the safety property. Each stage consumes the previous stage's factual result
    /// rather than re-deriving it, so a failure cannot be stepped over: a resize that did not
    /// happen produces no <c>PhotoshopPreparedDocument</c>, which means no Action can be run
    /// against it, which means there is nothing to save. The last stage is the important one —
    /// Photoshop's own report that it saved successfully is <b>not</b> an accepted result, and
    /// the only value that can become an <c>AdapterOutput</c> is a
    /// <see cref="PhotoshopValidatedTiffCandidate"/> that survived C1's independent read of the
    /// bytes on disk (§5, §8).
    /// </para>
    /// <para>
    /// Nothing here consults session state, resolves a preset, decides an override, authorises an
    /// enlargement, recalculates geometry or chooses a W1 branch. All of that arrives already
    /// resolved on <paramref name="request"/>, which was built from the producing Attempt (§6).
    /// Nor does anything here create a Revision, a PrintOutput or a review decision — on success
    /// this returns an <c>AdapterOutput</c> and stops, exactly as the Meitu adapter does (§10).
    /// </para>
    /// </remarks>
    public Task<OperationResult<AdapterOutput>> GenerateAsync(
        PhotoshopRequest request, CancellationToken cancellationToken) =>
        Progress.TrackAsync("Photoshop", "Tiff", () => GenerateCoreAsync(request, cancellationToken));

    private async Task<OperationResult<AdapterOutput>> GenerateCoreAsync(
        PhotoshopRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        DateTimeOffset started = _clock.GetUtcNow();
        byte[]? roundedAlpha = null;
        if (request.ArtworkCorners is { Settings.Enabled: true } corners)
        {
            if (!corners.Covers(request.Preparation) || !corners.Settings.IsValid)
                return Refused(RoundedArtworkRaster.Failure("The corner settings are invalid for this approved raster."));
            if (corners.Settings.Applies)
            {
                try
                {
                    (request, roundedAlpha) = await Task.Run(
                        () => RoundedArtworkRaster.PreparePhotoshop(_workspace, request, cancellationToken), cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or ImageMagick.MagickException)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return Refused(RoundedArtworkRaster.Failure(error.Message));
                }
            }
        }

        // A. The exact managed Working document, proved by absolute path.
        DesktopOperationProgress.Step("Connect");
        OperationResult<PhotoshopReadiness> ready = await EnsureReadyAsync(cancellationToken)
            .ConfigureAwait(false);
        if (ready.IsFailure)
        {
            return Refused(ready.Failure);
        }

        DesktopOperationProgress.Step("OpenFile", request.ApprovedInput.FileName);
        OperationResult<PhotoshopOpenedDocument> opened =
            await OpenManagedWorkingFileAsync(request.ApprovedInput, observe: null,
                    requireProductionColourSettings: true, cancellationToken)
                .ConfigureAwait(false);
        if (opened.IsFailure)
        {
            return Refused(opened.Failure);
        }

        // B. B1A.3 size and resolution preparation, with factual read-back. A failure here ends
        //    the run: no Action is invoked and no TIFF destination is touched.
        DesktopOperationProgress.Step("PrepareSize");
        OperationResult<PhotoshopPreparedDocument> prepared = await _preparer
            .PrepareDocumentAsync(opened.Value, request.Preparation, cancellationToken)
            .ConfigureAwait(false);
        if (prepared.IsFailure)
        {
            return Refused(prepared.Failure);
        }

        // C. B1B's exact selected W1 Action, invoked once, with factual CMYK/W1 validation.
        DesktopOperationProgress.Step("RunW1");
        OperationResult<PhotoshopW1PreparedDocument> w1 = await _w1
            .ExecuteW1Async(opened.Value, prepared.Value, request.Branch, cancellationToken)
            .ConfigureAwait(false);
        if (w1.IsFailure)
        {
            return Refused(w1.Failure);
        }

        // D/E. C1's one Save As Copy into the reserved Working destination, the settle wait, and
        //      the independent read of the resulting bytes. Cancellation, an unreadable file and
        //      a structurally wrong TIFF all end here, with the file retained for audit (§17).
        DesktopOperationProgress.Step("SaveTiff");
        OperationResult<PhotoshopValidatedTiffCandidate> candidate = await _tiff
            .SaveProductionTiffAsync(opened.Value, w1.Value, request.ExpectedOutput, cancellationToken)
            .ConfigureAwait(false);
        if (candidate.IsFailure)
        {
            return Refused(candidate.Failure);
        }

        // F. Forward-only owned-document cleanup. The TIFF has already settled and passed the
        //    independent parser. The close seam now re-proves the active Working path, establishes
        //    that no dialog predates its own Ctrl+W, and can press only the discard control from
        //    the signed prompt shape. A refusal is an explicit warning, not a lost production
        //    result: the validated TIFF remains the authority and the next operation will inspect
        //    the blocking state before doing anything.
        DesktopOperationProgress.Step("Cleanup");
        OperationResult<PhotoshopTarget> cleanup = await CloseExactDocumentAsync(
            opened.Value, request.ApprovedInput, cancellationToken).ConfigureAwait(false);
        if (cleanup.IsFailure) DesktopOperationProgress.Warn(cleanup.Failure.TechnicalDetail);
        string cleanupNote = cleanup.IsSuccess
            ? "cleanup signed owned-document discard completed; expected Working document gone"
            : $"cleanup WARNING: validated TIFF retained; Photoshop cleanup refused " +
              $"({cleanup.Failure.Code}: {cleanup.Failure.TechnicalDetail})";

        // G. Workflow output is constructed only after the post-cleanup re-read below proves the
        //    TIFF is still byte-identical to the independently validated candidate. Cleanup failure
        //    remains a successful AdapterOutput with the warning above; TIFF drift remains a real
        //    validation failure.
        DesktopOperationProgress.Step("RecheckTiff");
        if (roundedAlpha is not null)
        {
            try
            {
                using var tiff = File.OpenRead(_workspace.ResolveAbsolute(candidate.Value.Tiff));
                // Photoshop's spot action and layer compositing may round fractional coverage.
                if (RoundedTiffReadback.Check(tiff, request.Preparation, request.Branch, roundedAlpha, 2, cancellationToken) is { } badInk)
                    return Refused(badInk);
            }
            catch (IOException error)
            {
                return Refused(RoundedArtworkRaster.Failure(error.Message));
            }
        }
        return PhotoshopAdapterOutputFactory.Create(
            request, candidate.Value, _workspace, _clock.GetUtcNow() - started, cleanupNote);
    }

    /// <summary>
    /// Passes a stage failure through unchanged apart from one added fact: no workflow output
    /// was constructed, so no Revision can exist for this attempt (§17).
    /// </summary>
    private static OperationResult<AdapterOutput> Refused(OperationFailure failure) =>
        OperationResult.Fail<AdapterOutput>(failure with
        {
            Context = new Dictionary<string, string>(failure.Context)
            {
                ["adapterOutputConstructed"] = "false",
                ["revisionCreated"] = "false",
            },
        });

    // -----------------------------------------------------------------------------------
    // Part A foundation
    // -----------------------------------------------------------------------------------

    /// <inheritdoc />
    public async Task<OperationResult<PhotoshopReadiness>> EnsureReadyAsync(
        CancellationToken cancellationToken)
    {
        OperationResult<PhotoshopBaseline> baseline = _baselines.GetVerifiedBaseline();
        if (baseline.IsFailure)
        {
            return OperationResult.Fail<PhotoshopReadiness>(baseline.Failure);
        }

        OperationResult<Unit> identity = PhotoshopExecutableIdentityRule.Verify(baseline.Value);
        if (identity.IsFailure)
        {
            return OperationResult.Fail<PhotoshopReadiness>(identity.Failure);
        }

        OperationResult<IReadOnlyList<ExternalProcessRef>> running =
            _locator.FindProcessesByExecutable(baseline.Value.ExecutablePath);
        if (running.IsFailure)
        {
            return OperationResult.Fail<PhotoshopReadiness>(Translate(running.Failure));
        }

        if (running.Value.Count > 1)
        {
            // Which of several instances is "the" Photoshop is not a question PrintFlow may
            // answer by picking one — least of all when the wrong choice means driving an
            // instance holding someone else's work.
            return OperationResult.Fail<PhotoshopReadiness>(OperationFailure.Create(
                FailureCode.PhotoshopUnknownState,
                $"{running.Value.Count} processes are running from '{baseline.Value.ExecutablePath}'. " +
                "PrintFlow will not choose between them.",
                isRetryable: true,
                context: new Dictionary<string, string>
                {
                    ["candidates"] = running.Value.Count.ToString(CultureInfo.InvariantCulture),
                    ["inputSent"] = "false",
                }));
        }

        return running.Value.Count == 1
            ? await ReachSafeStateAsync(running.Value[0], launched: false, _options.AttachTimeout, cancellationToken)
                .ConfigureAwait(false)
            : await LaunchAsync(baseline.Value, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<OperationResult<PhotoshopReadiness>> ReinspectAsync(
        PhotoshopReadiness previous, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(previous);
        cancellationToken.ThrowIfCancellationRequested();

        OperationResult<PhotoshopBaseline> baseline = _baselines.GetVerifiedBaseline();
        if (baseline.IsFailure)
        {
            return OperationResult.Fail<PhotoshopReadiness>(baseline.Failure);
        }

        OperationResult<Unit> identity = PhotoshopExecutableIdentityRule.Verify(baseline.Value);
        if (identity.IsFailure)
        {
            return OperationResult.Fail<PhotoshopReadiness>(identity.Failure);
        }

        OperationResult<PhotoshopTarget> target = IdentifyWindow(previous.Target.Process, baseline.Value);
        if (target.IsFailure)
        {
            return OperationResult.Fail<PhotoshopReadiness>(target.Failure);
        }

        OperationResult<PhotoshopStateSnapshot> state = await _driver
            .InspectStateAsync(target.Value, expectedDocumentFileName: null, cancellationToken)
            .ConfigureAwait(false);
        if (state.IsFailure)
        {
            return OperationResult.Fail<PhotoshopReadiness>(state.Failure);
        }

        return state.Value.IsSafeStartingState
            ? OperationResult.Ok(new PhotoshopReadiness(target.Value, state.Value, previous.WasLaunched))
            : OperationResult.Fail<PhotoshopReadiness>(UnsafeState(state.Value, previous.WasLaunched));
    }

    /// <inheritdoc />
    public Task<OperationResult<PhotoshopOpenedDocument>> OpenManagedWorkingFileAsync(
        WorkspaceFileRef workingFile, CancellationToken cancellationToken) =>
        OpenManagedWorkingFileAsync(workingFile, observe: null, cancellationToken);

    public Task<OperationResult<PhotoshopOpenedDocument>> OpenManagedWorkingFileAsync(
        WorkspaceFileRef workingFile, Action<ReadinessProbeStage>? observe, CancellationToken cancellationToken) =>
        OpenManagedWorkingFileAsync(workingFile, observe, requireProductionColourSettings: false, cancellationToken);

    private async Task<OperationResult<PhotoshopOpenedDocument>> OpenManagedWorkingFileAsync(
        WorkspaceFileRef workingFile, Action<ReadinessProbeStage>? observe, bool requireProductionColourSettings,
        CancellationToken cancellationToken)
    {
        observe?.Invoke(ReadinessProbeStage.OpenGuard);
        // The managed-area boundary, checked before anything is resolved to a path and long
        // before Photoshop is asked to open anything. A Source, Approved or Rejected reference is
        // refused here, so there is no route by which the customer's original could be handed to
        // an external application (§8).
        if (workingFile.Area != WorkspaceArea.Working)
        {
            return OperationResult.Fail<PhotoshopOpenedDocument>(OperationFailure.Create(
                FailureCode.PreconditionNotMet,
                $"Photoshop may only be given a Working copy; '{workingFile.RelativePath}' is in " +
                $"{workingFile.Area}. The customer original, the source snapshot and approved or " +
                "rejected outputs are never opened by an external application.",
                isRetryable: false,
                context: new Dictionary<string, string>
                {
                    ["area"] = workingFile.Area.ToString(),
                    ["inputSent"] = "false",
                }));
        }

        OperationResult<PhotoshopReadiness> ready =
            await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        if (ready.IsFailure)
        {
            return OperationResult.Fail<PhotoshopOpenedDocument>(ready.Failure);
        }

        bool otherDocumentsOpen =
            ready.Value.State.State is PhotoshopStartingState.KnownEditorWithOtherDocument
                or PhotoshopStartingState.KnownEditorWithExpectedDocument;

        if (_runtimeFacts is not null)
        {
            OperationResult<PhotoshopRuntimeFacts> runtime = await WaitForRuntimeBeforeOpenAsync(
                ready.Value, cancellationToken).ConfigureAwait(false);
            if (runtime.IsFailure)
                return OperationResult.Fail<PhotoshopOpenedDocument>(runtime.Failure);

            otherDocumentsOpen = runtime.Value.Documents.Length > 0;

            // Existing unsaved work prevents automation from taking over.
            if (runtime.Value.UnsavedDocumentCount > 0)
                return OperationResult.Fail<PhotoshopOpenedDocument>(OperationFailure.Create(
                    FailureCode.PhotoshopUnknownState,
                    $"Photoshop has {runtime.Value.UnsavedDocumentCount} document(s) with unsaved changes. " +
                    "PrintFlow did not save, close, or alter them.",
                    isRetryable: true,
                    context: new Dictionary<string, string> { ["inputSent"] = "false" }));

            if (requireProductionColourSettings)
            {
                var preset = _baselines.GetVerifiedBaseline();
                if (preset.IsFailure)
                    return OperationResult.Fail<PhotoshopOpenedDocument>(preset.Failure);
                if (preset.Value.ColourSettings is { } accepted &&
                    !PhotoshopColourSettingsRule.Matches(accepted, runtime.Value.ColourSettings))
                {
                    return OperationResult.Fail<PhotoshopOpenedDocument>(OperationFailure.Create(
                        FailureCode.EnvironmentNotVerified,
                        "Photoshop's working colour spaces do not match the production preset.",
                        context: new Dictionary<string, string> { ["inputSent"] = "false" },
                        messageKey: "EnvironmentCheck_PhotoshopColourSettings"));
                }
            }
        }

        // The only path join in this adapter, and it goes through the workspace — which is the
        // single component allowed to turn a managed reference into an absolute path. There is
        // no overload here taking a string, so no caller can name a destination the workspace
        // does not own (§8).
        string absolutePath = _workspace.ResolveAbsolute(workingFile);
        if (!File.Exists(absolutePath))
        {
            return OperationResult.Fail<PhotoshopOpenedDocument>(
                FailureCode.OutputMissing,
                $"The managed Working file '{workingFile.RelativePath}' does not exist on disk. " +
                "Nothing was sent to Photoshop.");
        }

        // Read before the open, because it cannot be read after: whether Photoshop was already
        // holding documents decides what cleanup is permitted to do later (§21).
        OperationResult<PhotoshopTarget> opened = await _driver
            .OpenManagedDocumentAsync(ready.Value.Target, absolutePath, observe, cancellationToken)
            .ConfigureAwait(false);
        if (opened.IsFailure)
        {
            return Capture<PhotoshopOpenedDocument>(ready.Value.Target, opened.Failure, "open-failed");
        }

        OperationResult<PhotoshopOpenedDocument> confirmed = await ConfirmOpenedDocumentAsync(
            opened.Value, workingFile, absolutePath, otherDocumentsOpen, cancellationToken, observe)
            .ConfigureAwait(false);
        if (confirmed.IsFailure) return confirmed;

        // Photoshop retains the previous tool across file opens. Establish and read back the
        // Move tool before any preparation or Action can inherit Crop/Paint Bucket state.
        // Identity is already proven; the native call checks the exact path again before acting.
        cancellationToken.ThrowIfCancellationRequested();
        OperationResult<PhotoshopBaseline> baseline = _baselines.GetVerifiedBaseline();
        if (baseline.IsFailure) return OperationResult.Fail<PhotoshopOpenedDocument>(baseline.Failure);
        OperationResult<PhotoshopTarget> guarded = await _preparer.VerifyExactMutationTargetAsync(
            confirmed.Value, baseline.Value, cancellationToken, probeDocumentIdentity: false).ConfigureAwait(false);
        if (guarded.IsFailure) return OperationResult.Fail<PhotoshopOpenedDocument>(guarded.Failure);
        cancellationToken.ThrowIfCancellationRequested();
        OperationResult<Unit> selected = ToolNative.SelectMoveTool(absolutePath, baseline.Value);
        if (selected.IsFailure)
            return Capture<PhotoshopOpenedDocument>(confirmed.Value.Target, selected.Failure, "move-tool-unconfirmed");
        cancellationToken.ThrowIfCancellationRequested();
        OperationResult<Unit> continuity = VerifySoleProcessContinuity(guarded.Value, baseline.Value);
        return continuity.IsFailure
            ? OperationResult.Fail<PhotoshopOpenedDocument>(continuity.Failure)
            : OperationResult.Ok(confirmed.Value with { Target = guarded.Value });
    }

    // A recognised frame can appear before Photoshop registers its automation object. This is
    // only a pre-open readiness wait: no mutation or post-mutation failure is ever retried.
    private async Task<OperationResult<PhotoshopRuntimeFacts>> WaitForRuntimeBeforeOpenAsync(
        PhotoshopReadiness ready, CancellationToken cancellationToken)
    {
        OperationResult<PhotoshopBaseline> baseline = _baselines.GetVerifiedBaseline();
        if (baseline.IsFailure)
            return OperationResult.Fail<PhotoshopRuntimeFacts>(baseline.Failure);

        // Also allow the startup budget when attaching: Photoshop may have just been started
        // by the operator, or by GenerateAsync's preceding EnsureReadyAsync call.
        DateTimeOffset deadline = _clock.GetUtcNow() + _options.LaunchTimeout;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            OperationResult<Unit> continuity = VerifySoleProcessContinuity(ready.Target, baseline.Value);
            if (continuity.IsFailure)
                return OperationResult.Fail<PhotoshopRuntimeFacts>(continuity.Failure);

            OperationResult<PhotoshopStateSnapshot> state = await _driver.InspectStateAsync(
                ready.Target, expectedDocumentFileName: null, cancellationToken).ConfigureAwait(false);
            if (state.IsFailure)
                return OperationResult.Fail<PhotoshopRuntimeFacts>(state.Failure);
            if (!state.Value.IsSafeStartingState)
                return Capture<PhotoshopRuntimeFacts>(
                    ready.Target, UnsafeState(state.Value, ready.WasLaunched), "runtime-startup-blocked");

            OperationResult<PhotoshopRuntimeFacts> runtime = _runtimeFacts!.Read(baseline.Value.ExecutablePath);
            if (runtime.IsSuccess)
            {
                cancellationToken.ThrowIfCancellationRequested();
                OperationResult<Unit> after = VerifySoleProcessContinuity(ready.Target, baseline.Value);
                return after.IsFailure ? OperationResult.Fail<PhotoshopRuntimeFacts>(after.Failure) : runtime;
            }

            if (runtime.Failure.Code != FailureCode.PhotoshopUnknownState ||
                !runtime.Failure.Context.TryGetValue("automationHResult", out string? result) ||
                result != "0x800401E3")
                return runtime;

            TimeSpan remaining = deadline - _clock.GetUtcNow();
            if (remaining <= TimeSpan.Zero)
                return OperationResult.Fail<PhotoshopRuntimeFacts>(runtime.Failure with
                {
                    TechnicalDetail = $"Photoshop's window is recognised, but its automation object " +
                        $"remained unavailable for {_options.LaunchTimeout.TotalSeconds:0.###}s " +
                        "(0x800401E3). No file was opened and no output was produced.",
                    Context = new Dictionary<string, string>(runtime.Failure.Context)
                    {
                        ["automationReadyTimedOut"] = "true",
                        ["inputSent"] = "false",
                    },
                });

            await Task.Delay(remaining < _options.PollInterval ? remaining : _options.PollInterval,
                _clock, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Waits for the expected document to appear, then proves by absolute path that it is the
    /// one loaded.
    /// </summary>
    /// <remarks>
    /// Two stages, and neither is redundant. The title poll is what tolerates Photoshop taking
    /// time to load a file without accepting a weaker claim — it can only ever say "a document
    /// with this name is now in front". The identity probe is what turns that into a statement
    /// about a file on disk. A run that got the first and not the second is a refusal, because
    /// that is exactly the "expected A, loaded B" case §12 exists to stop.
    /// </remarks>
    private async Task<OperationResult<PhotoshopOpenedDocument>> ConfirmOpenedDocumentAsync(
        PhotoshopTarget target,
        WorkspaceFileRef workingFile,
        string absolutePath,
        bool otherDocumentsOpen,
        CancellationToken cancellationToken,
        Action<ReadinessProbeStage>? observe = null)
    {
        DateTimeOffset deadline = _clock.GetUtcNow() + _options.OpenConfirmationTimeout;
        PhotoshopStateSnapshot? last = null;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            OperationResult<PhotoshopStateSnapshot> state = await _driver
                .InspectStateAsync(target, workingFile.FileName, cancellationToken)
                .ConfigureAwait(false);
            if (state.IsFailure)
            {
                return OperationResult.Fail<PhotoshopOpenedDocument>(state.Failure);
            }

            last = state.Value;

            // The title now names the expected file. That is permission to run the probe, not a
            // conclusion: the classifier reports KnownEditorWithOtherDocument until a probe has
            // supplied a path, which is precisely the distinction being relied on here.
            if (state.Value.State is PhotoshopStartingState.KnownEditorWithOtherDocument
                or PhotoshopStartingState.KnownEditorWithExpectedDocument &&
                TitleNamesExpected(state.Value, workingFile.FileName))
            {
                observe?.Invoke(ReadinessProbeStage.OpenConfirmed);
                observe?.Invoke(ReadinessProbeStage.IdentityCheck);
                return await ProveIdentityAsync(
                    target, workingFile, absolutePath, otherDocumentsOpen, state.Value, cancellationToken, observe)
                    .ConfigureAwait(false);
            }

            if (state.Value.State is PhotoshopStartingState.KnownModal)
            {
                return Capture<PhotoshopOpenedDocument>(target, OperationFailure.Create(
                    FailureCode.PhotoshopBlockingDialog,
                    "A dialog owned by Photoshop is blocking its window after the open was confirmed. " +
                    "PrintFlow does not dismiss dialogs it did not raise; the operator must resolve it.",
                    isRetryable: false,
                    context: Context(state.Value)), "open-blocked");
            }

            if (_clock.GetUtcNow() >= deadline)
            {
                break;
            }

            await Task.Delay(_options.PollInterval, _clock, cancellationToken).ConfigureAwait(false);
        }

        return Capture<PhotoshopOpenedDocument>(target, OperationFailure.Create(
            FailureCode.PhotoshopDocumentIdentityUnconfirmed,
            $"'{workingFile.FileName}' was handed to Photoshop, but Photoshop never came to show it " +
            $"within {_options.OpenConfirmationTimeout.TotalSeconds:0}s. PrintFlow will not claim the " +
            "right file is open.",
            isRetryable: true,
            context: Context(last!)), "open-unconfirmed");
    }

    /// <summary>Runs the read-only identity probe and compares its answer to the expected file.</summary>
    private async Task<OperationResult<PhotoshopOpenedDocument>> ProveIdentityAsync(
        PhotoshopTarget target,
        WorkspaceFileRef workingFile,
        string absolutePath,
        bool otherDocumentsOpen,
        PhotoshopStateSnapshot titleState,
        CancellationToken cancellationToken,
        Action<ReadinessProbeStage>? observe = null)
    {
        if (_runtimeFacts is not null)
        {
            return await ProveRuntimeIdentityAsync(
                    target, workingFile, absolutePath, otherDocumentsOpen, titleState,
                    cancellationToken, observe)
                .ConfigureAwait(false);
        }

        OperationResult<PhotoshopDocumentIdentity> identity = await _driver
            .ProbeDocumentIdentityAsync(target, cancellationToken).ConfigureAwait(false);
        if (identity.IsFailure)
        {
            return Capture<PhotoshopOpenedDocument>(target, identity.Failure, "identity-unreadable");
        }

        if (!PhotoshopDocumentIdentityRule.MatchesExpectedDocument(
                absolutePath, identity.Value.ObservedFullPath))
        {
            // The refusal case that matters most: Photoshop is holding a real document, its name
            // may even match, and it is not the file this attempt handed over. Nothing continues
            // from here (§12).
            return Capture<PhotoshopOpenedDocument>(target, OperationFailure.Create(
                FailureCode.PhotoshopDocumentIdentityUnconfirmed,
                "Photoshop is holding a different document from the managed Working file PrintFlow " +
                "handed over. Nothing further was done to it.",
                isRetryable: false,
                context: new Dictionary<string, string>
                {
                    ["expectedDocument"] = absolutePath,
                    ["observedDocument"] = identity.Value.ObservedFullPath,
                    ["windowTitle"] = identity.Value.WindowTitle,
                    ["w1ActionInvoked"] = "false",
                    ["tiffWritten"] = "false",
                }), "identity-mismatch");
        }

        observe?.Invoke(ReadinessProbeStage.IdentityConfirmed);

        // Re-observed with the probe's answer in hand, so the recorded state is the one the
        // identity actually supports rather than the weaker one seen a moment earlier.
        OperationResult<PhotoshopStateSnapshot> confirmed = await _driver
            .InspectStateAsync(target, workingFile.FileName, cancellationToken).ConfigureAwait(false);
        if (confirmed.IsFailure)
        {
            return OperationResult.Fail<PhotoshopOpenedDocument>(confirmed.Failure);
        }

        PhotoshopStateSnapshot state = confirmed.Value with
        {
            State = PhotoshopStartingState.KnownEditorWithExpectedDocument,
            Observation = confirmed.Value.Observation with
            {
                ObservedDocumentFullPath = identity.Value.ObservedFullPath,
            },
        };

        _ = titleState;
        return OperationResult.Ok(new PhotoshopOpenedDocument(
            target, state, identity.Value, otherDocumentsOpen));
    }

    /// <summary>
    /// Proves the opened document through Photoshop's complete getter-only runtime census.
    /// </summary>
    /// <remarks>
    /// When supplied, this reader proves the same absolute-path identity as the Save As surface
    /// without creating and cancelling a modal immediately before the next guarded document
    /// command. The process and window are re-checked around the census so a ROT answer from a
    /// replacement instance or a title/modal change cannot be accepted. Reader-null construction
    /// deliberately retains the signed Save As identity route.
    /// </remarks>
    private async Task<OperationResult<PhotoshopOpenedDocument>> ProveRuntimeIdentityAsync(
        PhotoshopTarget target,
        WorkspaceFileRef workingFile,
        string absolutePath,
        bool otherDocumentsOpen,
        PhotoshopStateSnapshot titleState,
        CancellationToken cancellationToken,
        Action<ReadinessProbeStage>? observe)
    {
        OperationResult<PhotoshopBaseline> baseline = _baselines.GetVerifiedBaseline();
        if (baseline.IsFailure)
            return OperationResult.Fail<PhotoshopOpenedDocument>(baseline.Failure);
        if (baseline.Value.DocumentIdentity is not { } signature)
        {
            return OperationResult.Fail<PhotoshopOpenedDocument>(OperationFailure.Create(
                FailureCode.PhotoshopDocumentIdentityUnconfirmed,
                "The verified evidence chain carries no document-title identity signature. " +
                "Nothing further was sent.",
                isRetryable: false));
        }

        OperationResult<Unit> before = VerifySoleProcessContinuity(target, baseline.Value);
        if (before.IsFailure)
            return OperationResult.Fail<PhotoshopOpenedDocument>(before.Failure);

        OperationResult<PhotoshopRuntimeFacts> runtime =
            _runtimeFacts!.Read(baseline.Value.ExecutablePath);
        if (runtime.IsFailure)
        {
            return Capture<PhotoshopOpenedDocument>(
                target, runtime.Failure, "runtime-identity-unreadable");
        }

        PhotoshopRuntimeDocument[] active =
            [.. runtime.Value.Documents.Where(document => document.IsActive)];
        PhotoshopRuntimeDocument? exact = active.Length == 1 &&
                                          string.Equals(
                                              active[0].Name,
                                              workingFile.FileName,
                                              StringComparison.OrdinalIgnoreCase) &&
                                          PhotoshopDocumentIdentityRule.MatchesExpectedDocument(
                                              absolutePath, active[0].FullPath)
            ? active[0]
            : null;
        if (exact?.FullPath is null)
        {
            string observed = active.Length == 1
                ? active[0].FullPath ?? "(unreadable)"
                : $"({active.Length.ToString(CultureInfo.InvariantCulture)} active documents)";
            return Capture<PhotoshopOpenedDocument>(target, OperationFailure.Create(
                FailureCode.PhotoshopDocumentIdentityUnconfirmed,
                "Photoshop's complete runtime observation did not identify the active document " +
                "as the exact managed Working file. Nothing further was sent.",
                isRetryable: true,
                context: new Dictionary<string, string>
                {
                    ["expectedDocument"] = absolutePath,
                    ["observedDocument"] = observed,
                    ["w1ActionInvoked"] = "false",
                    ["tiffWritten"] = "false",
                }), "runtime-identity-mismatch");
        }

        OperationResult<Unit> after = VerifySoleProcessContinuity(target, baseline.Value);
        if (after.IsFailure)
            return OperationResult.Fail<PhotoshopOpenedDocument>(after.Failure);

        OperationResult<PhotoshopStateSnapshot> confirmed = await _driver
            .InspectStateAsync(target, workingFile.FileName, cancellationToken).ConfigureAwait(false);
        if (confirmed.IsFailure)
            return OperationResult.Fail<PhotoshopOpenedDocument>(confirmed.Failure);

        if (confirmed.Value.State is PhotoshopStartingState.KnownModal)
        {
            return Capture<PhotoshopOpenedDocument>(target, OperationFailure.Create(
                FailureCode.PhotoshopBlockingDialog,
                "A dialog owned by Photoshop appeared while the opened document identity was being " +
                "confirmed. PrintFlow did not dismiss it or send anything further.",
                isRetryable: true,
                context: Context(confirmed.Value)), "runtime-identity-blocked");
        }

        if (confirmed.Value.State is not (PhotoshopStartingState.KnownEditorWithOtherDocument or
                                         PhotoshopStartingState.KnownEditorWithExpectedDocument) ||
            !PhotoshopDocumentIdentityRule.TitleNamesExpectedDocument(
                signature, confirmed.Value.Observation.WindowTitle, workingFile.FileName))
        {
            return Capture<PhotoshopOpenedDocument>(target, OperationFailure.Create(
                FailureCode.PhotoshopDocumentIdentityUnconfirmed,
                "Photoshop's window no longer names the exact runtime-observed document. Nothing " +
                "further was sent.",
                isRetryable: true,
                context: Context(confirmed.Value)), "runtime-identity-title-changed");
        }

        PhotoshopDocumentIdentity identity = new(
            exact.Name,
            Path.GetDirectoryName(exact.FullPath)!,
            exact.FullPath,
            confirmed.Value.Observation.WindowTitle);
        PhotoshopStateSnapshot state = confirmed.Value with
        {
            State = PhotoshopStartingState.KnownEditorWithExpectedDocument,
            Observation = confirmed.Value.Observation with
            {
                ObservedDocumentFullPath = exact.FullPath,
            },
        };

        observe?.Invoke(ReadinessProbeStage.IdentityConfirmed);
        _ = titleState;
        return OperationResult.Ok(new PhotoshopOpenedDocument(
            target, state, identity, otherDocumentsOpen));
    }

    private OperationResult<Unit> VerifySoleProcessContinuity(
        PhotoshopTarget target, PhotoshopBaseline baseline)
    {
        OperationResult<IReadOnlyList<ExternalProcessRef>> running =
            _locator.FindProcessesByExecutable(baseline.ExecutablePath);
        if (running.IsFailure)
            return OperationResult.Fail<Unit>(Translate(running.Failure));

        return running.Value.Count == 1 && running.Value[0] == target.Process
            ? OperationResult.Ok()
            : OperationResult.Fail<Unit>(OperationFailure.Create(
                FailureCode.PhotoshopTargetLost,
                "The exact accepted Photoshop process did not remain the sole running candidate " +
                "while the opened document identity was read. Nothing further was sent.",
                isRetryable: true,
                context: new Dictionary<string, string>
                {
                    ["candidates"] = running.Value.Count.ToString(CultureInfo.InvariantCulture),
                }));
    }

    /// <inheritdoc />
    public Task<OperationResult<PhotoshopTarget>> CloseExactDocumentAsync(
        PhotoshopOpenedDocument opened, WorkspaceFileRef workingFile, CancellationToken cancellationToken) =>
        CloseExactDocumentAsync(opened, workingFile, observe: null, cancellationToken);

    public async Task<OperationResult<PhotoshopTarget>> CloseExactDocumentAsync(
        PhotoshopOpenedDocument opened, WorkspaceFileRef workingFile,
        Action<ReadinessProbeStage>? observe, CancellationToken cancellationToken) =>
        await CloseExactDocumentCoreAsync(
            opened, workingFile, observe, requireSoleSavedProbe: false, cancellationToken).ConfigureAwait(false);

    Task<OperationResult<PhotoshopTarget>> IPhotoshopRetainedProbeCloser.CloseRetainedReadinessProbeAsync(
        PhotoshopOpenedDocument opened,
        WorkspaceFileRef workingFile,
        CancellationToken cancellationToken) =>
        CloseExactDocumentCoreAsync(
            opened, workingFile, observe: null, requireSoleSavedProbe: true, cancellationToken);

    private async Task<OperationResult<PhotoshopTarget>> CloseExactDocumentCoreAsync(
        PhotoshopOpenedDocument opened,
        WorkspaceFileRef workingFile,
        Action<ReadinessProbeStage>? observe,
        bool requireSoleSavedProbe,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(opened);
        observe?.Invoke(ReadinessProbeStage.CloseGuard);

        // Restated rather than inherited from the open path. "The caller already checked" is
        // exactly the reasoning that lets a non-managed reference through once someone adds a
        // second way in (§8).
        if (workingFile.Area != WorkspaceArea.Working)
        {
            return OperationResult.Fail<PhotoshopTarget>(
                FailureCode.PreconditionNotMet,
                $"Photoshop may only be asked to close a Working copy; '{workingFile.RelativePath}' " +
                $"is in {workingFile.Area}. Nothing was closed.");
        }

        string absolutePath = _workspace.ResolveAbsolute(workingFile);
        if (_runtimeFacts is null)
        {
            if (requireSoleSavedProbe)
            {
                return OperationResult.Fail<PhotoshopTarget>(OperationFailure.Create(
                    FailureCode.AdapterUnavailable,
                    "The complete runtime document reader required for retained-probe recovery is unavailable. " +
                    "Nothing was closed.",
                    isRetryable: false,
                    context: new Dictionary<string, string> { ["inputSent"] = "false" }));
            }

            return await _driver.CloseExactDocumentAsync(opened.Target, absolutePath, observe, cancellationToken)
                .ConfigureAwait(false);
        }

        OperationResult<PhotoshopBaseline> baseline = _baselines.GetVerifiedBaseline();
        if (baseline.IsFailure) return OperationResult.Fail<PhotoshopTarget>(baseline.Failure);

        // Re-establish one unique accepted process without using the launch-capable readiness
        // route. A process that disappeared after open is a refusal, never a reason to start a
        // replacement during cleanup. The getter-only census is then the final identity
        // observation before the guarded close.
        OperationResult<IReadOnlyList<ExternalProcessRef>> running =
            _locator.FindProcessesByExecutable(baseline.Value.ExecutablePath);
        if (running.IsFailure) return OperationResult.Fail<PhotoshopTarget>(Translate(running.Failure));
        if (running.Value.Count != 1 || running.Value[0] != opened.Target.Process)
        {
            return OperationResult.Fail<PhotoshopTarget>(OperationFailure.Create(
                FailureCode.PhotoshopTargetLost,
                "The exact accepted Photoshop process is no longer the sole running candidate. Nothing was closed.",
                isRetryable: true,
                context: new Dictionary<string, string>
                {
                    ["candidates"] = running.Value.Count.ToString(CultureInfo.InvariantCulture),
                    ["inputSent"] = "false",
                }));
        }

        OperationResult<PhotoshopRuntimeFacts> runtime = _runtimeFacts.Read(baseline.Value.ExecutablePath);
        if (runtime.IsFailure) return OperationResult.Fail<PhotoshopTarget>(runtime.Failure);

        PhotoshopRuntimeDocument[] active = [.. runtime.Value.Documents.Where(document => document.IsActive)];
        PhotoshopRuntimeDocument[] exact = [.. active.Where(document =>
            document.FullPath is not null &&
            PhotoshopDocumentIdentityRule.MatchesExpectedDocument(absolutePath, document.FullPath))];
        if (active.Length != 1 || exact.Length != 1 ||
            (requireSoleSavedProbe && (runtime.Value.Documents.Length != 1 || !exact[0].IsSaved)))
        {
            return OperationResult.Fail<PhotoshopTarget>(OperationFailure.Create(
                FailureCode.PhotoshopDocumentIdentityUnconfirmed,
                requireSoleSavedProbe
                    ? "Photoshop's final complete runtime observation did not identify the readiness probe " +
                      "as the sole active, saved document. Nothing was closed."
                    : "Photoshop's complete runtime document observation did not identify one active exact " +
                      "managed document. Nothing was closed.",
                isRetryable: true,
                context: new Dictionary<string, string> { ["inputSent"] = "false" }));
        }

        if (_driver is not IPhotoshopRuntimeIdentityCloser closer)
        {
            return OperationResult.Fail<PhotoshopTarget>(OperationFailure.Create(
                FailureCode.AdapterUnavailable,
                "The Photoshop driver cannot consume the complete runtime identity observation. Nothing was closed.",
                isRetryable: false,
                context: new Dictionary<string, string> { ["inputSent"] = "false" }));
        }

        return await closer.CloseRuntimeObservedExactDocumentAsync(
                opened.Target, absolutePath, exact[0], observe, cancellationToken)
            .ConfigureAwait(false);
    }

    // -----------------------------------------------------------------------------------
    // Attach, launch, and reaching a recognised state
    // -----------------------------------------------------------------------------------

    private async Task<OperationResult<PhotoshopReadiness>> LaunchAsync(
        PhotoshopBaseline baseline, CancellationToken cancellationToken)
    {
        OperationResult<ExternalProcessRef> launched = _locator.Launch(baseline.ExecutablePath);
        if (launched.IsFailure)
        {
            return OperationResult.Fail<PhotoshopReadiness>(Translate(launched.Failure));
        }

        // Re-read from the live process rather than trusting the launch: the path PrintFlow asked
        // for and the path that is actually running are different facts, and only the second one
        // identifies what is about to be driven.
        if (!string.Equals(
                Path.GetFullPath(launched.Value.ExecutablePath),
                Path.GetFullPath(baseline.ExecutablePath),
                StringComparison.OrdinalIgnoreCase))
        {
            return OperationResult.Fail<PhotoshopReadiness>(OperationFailure.Create(
                FailureCode.PhotoshopNotInstalled,
                $"The process that started reports '{launched.Value.ExecutablePath}', not the accepted " +
                $"'{baseline.ExecutablePath}'. No input was produced.",
                isRetryable: false,
                context: new Dictionary<string, string> { ["inputSent"] = "false" }));
        }

        return await ReachSafeStateAsync(
            launched.Value, launched: true, _options.LaunchTimeout, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Polls until the process presents one identifiable window in a recognised safe state.</summary>
    private async Task<OperationResult<PhotoshopReadiness>> ReachSafeStateAsync(
        ExternalProcessRef process, bool launched, TimeSpan timeout, CancellationToken cancellationToken)
    {
        OperationResult<PhotoshopBaseline> baseline = _baselines.GetVerifiedBaseline();
        if (baseline.IsFailure)
        {
            return OperationResult.Fail<PhotoshopReadiness>(baseline.Failure);
        }

        DateTimeOffset deadline = _clock.GetUtcNow() + timeout;
        PhotoshopStateSnapshot? last = null;
        OperationFailure? lastFailure = null;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            OperationResult<PhotoshopTarget> target = IdentifyWindow(process, baseline.Value);
            if (target.IsSuccess)
            {
                OperationResult<PhotoshopStateSnapshot> state = await _driver
                    .InspectStateAsync(target.Value, expectedDocumentFileName: null, cancellationToken)
                    .ConfigureAwait(false);

                if (state.IsSuccess)
                {
                    last = state.Value;
                    if (state.Value.IsSafeStartingState)
                    {
                        return OperationResult.Ok(
                            new PhotoshopReadiness(target.Value, state.Value, launched));
                    }

                    // A modal will not clear by waiting, and PrintFlow will not clear it either.
                    if (state.Value.State is PhotoshopStartingState.KnownModal)
                    {
                        return Capture<PhotoshopReadiness>(
                            target.Value, UnsafeState(state.Value, launched), "blocking-dialog");
                    }
                }
                else
                {
                    lastFailure = state.Failure;
                }
            }
            else
            {
                lastFailure = target.Failure;
            }

            if (_clock.GetUtcNow() >= deadline)
            {
                break;
            }

            await Task.Delay(_options.PollInterval, _clock, cancellationToken).ConfigureAwait(false);
        }

        if (last is not null)
        {
            return OperationResult.Fail<PhotoshopReadiness>(UnsafeState(last, launched));
        }

        return OperationResult.Fail<PhotoshopReadiness>(lastFailure ?? OperationFailure.Create(
            launched ? FailureCode.PhotoshopLaunchFailed : FailureCode.PhotoshopWindowNotFound,
            $"Photoshop process {process.ProcessId} never presented an identifiable window within " +
            $"{timeout.TotalSeconds:0}s. No input was produced.",
            isRetryable: true,
            context: new Dictionary<string, string> { ["inputSent"] = "false" }));
    }

    /// <summary>
    /// Picks the one accepted top-level window, or refuses.
    /// </summary>
    /// <remarks>
    /// Ownership by the verified process plus the signed window class. Photoshop keeps dozens of
    /// windows in its process — layer palettes, CEF hosts, IME stubs, an OLE DDE server — and
    /// only one of them is the application frame. Requiring exactly one match means a second
    /// candidate is a refusal rather than a coin toss (§6).
    /// </remarks>
    private OperationResult<PhotoshopTarget> IdentifyWindow(
        ExternalProcessRef process, PhotoshopBaseline baseline)
    {
        OperationResult<IReadOnlyList<ExternalWindowRef>> windows = _locator.FindTopLevelWindows(process);
        if (windows.IsFailure)
        {
            return OperationResult.Fail<PhotoshopTarget>(Translate(windows.Failure));
        }

        List<ExternalWindowRef> candidates =
        [
            .. windows.Value.Where(window =>
                string.Equals(window.ClassName, baseline.MainWindowClassName, StringComparison.Ordinal) &&
                window.OwningProcessId == process.ProcessId &&
                window.IsVisible),
        ];

        if (candidates.Count == 0)
        {
            return OperationResult.Fail<PhotoshopTarget>(OperationFailure.Create(
                FailureCode.PhotoshopWindowNotFound,
                $"Process {process.ProcessId} owns no visible top-level window of class " +
                $"'{baseline.MainWindowClassName}', so there is no target any input could be " +
                "addressed to.",
                isRetryable: true,
                context: new Dictionary<string, string> { ["inputSent"] = "false" }));
        }

        if (candidates.Count > 1)
        {
            return OperationResult.Fail<PhotoshopTarget>(OperationFailure.Create(
                FailureCode.PhotoshopUnknownState,
                $"Process {process.ProcessId} owns {candidates.Count} visible windows of class " +
                $"'{baseline.MainWindowClassName}'. PrintFlow will not choose between them.",
                isRetryable: true,
                context: new Dictionary<string, string> { ["inputSent"] = "false" }));
        }

        return OperationResult.Ok(new PhotoshopTarget(process, candidates[0]));
    }

    // -----------------------------------------------------------------------------------
    // Failure shaping
    // -----------------------------------------------------------------------------------

    private static bool TitleNamesExpected(PhotoshopStateSnapshot state, string expectedFileName) =>
        state.Observation.WindowTitle.StartsWith(expectedFileName, StringComparison.OrdinalIgnoreCase);

    /// <summary>Attaches a window capture to a failure, without letting the capture replace it.</summary>
    private OperationResult<T> Capture<T>(PhotoshopTarget target, OperationFailure failure, string reason)
    {
        OperationResult<EvidenceRef> evidence = _driver.CaptureEvidence(target, reason);
        if (evidence.IsFailure)
        {
            // The original failure is what the operator needs; a failed screenshot must not
            // become the reported problem.
            return OperationResult.Fail<T>(failure);
        }

        Dictionary<string, string> context = new(failure.Context, StringComparer.Ordinal)
        {
            ["evidencePath"] = evidence.Value.AbsolutePath,
        };

        return OperationResult.Fail<T>(failure with { Context = context });
    }

    private static Dictionary<string, string> Context(PhotoshopStateSnapshot snapshot)
    {
        Dictionary<string, string> context = new(StringComparer.Ordinal)
        {
            ["state"] = snapshot.State.ToString(),
            ["matchedMarkers"] = string.Join(", ", snapshot.MatchedMarkers),

            // A count, never the classes themselves and never any window text. It separates
            // "PrintFlow could not read the window" from "PrintFlow read it and did not
            // recognise it" without writing anything that could describe a customer's file.
            ["visibleClassCount"] = snapshot.Observation.VisibleChildClasses.IsDefaultOrEmpty
                ? "0"
                : snapshot.Observation.VisibleChildClasses.Length.ToString(CultureInfo.InvariantCulture),
            ["inputSent"] = "false",
        };

        if (!snapshot.Observation.OwnedDialogTitles.IsDefaultOrEmpty &&
            snapshot.Observation.OwnedDialogTitles.Length > 0)
        {
            context["dialogTitles"] = string.Join(" | ", snapshot.Observation.OwnedDialogTitles);
        }

        return context;
    }

    private static OperationFailure UnsafeState(PhotoshopStateSnapshot snapshot, bool launched)
    {
        Dictionary<string, string> context = Context(snapshot);
        context["launchedByPrintFlow"] = launched ? "true" : "false";

        return snapshot.State switch
        {
            PhotoshopStartingState.KnownModal => OperationFailure.Create(
                FailureCode.PhotoshopBlockingDialog,
                "A dialog owned by Photoshop is blocking its window. PrintFlow does not dismiss dialogs " +
                "it cannot identify; the operator must resolve it.",
                isRetryable: true,
                context: context),

            PhotoshopStartingState.Busy => OperationFailure.Create(
                FailureCode.PhotoshopUnknownState,
                "Photoshop is computing. PrintFlow will not begin a new operation over an in-progress one.",
                isRetryable: true,
                context: context),

            _ => OperationFailure.Create(
                FailureCode.PhotoshopUnknownState,
                "Photoshop is not on a screen PrintFlow positively recognises. Nothing was clicked, " +
                "dismissed or closed; the operator must return Photoshop to a recognised state.",
                isRetryable: true,
                context: context),
        };
    }

    private static OperationFailure Translate(OperationFailure failure)
    {
        FailureCode translated = failure.Code switch
        {
            FailureCode.MeituNotInstalled => FailureCode.PhotoshopNotInstalled,
            FailureCode.MeituLaunchFailed => FailureCode.PhotoshopLaunchFailed,
            FailureCode.MeituWindowNotFound => FailureCode.PhotoshopWindowNotFound,
            FailureCode.MeituTargetLost => FailureCode.PhotoshopTargetLost,
            FailureCode.MeituUnknownState => FailureCode.PhotoshopUnknownState,
            FailureCode.MeituBlockingDialog => FailureCode.PhotoshopBlockingDialog,
            FailureCode.MeituOpenInputFailed => FailureCode.PhotoshopOpenInputFailed,
            _ => failure.Code,
        };

        return translated == failure.Code
            ? failure
            : failure with { Code = translated, MessageKey = $"Failure_{translated}" };
    }
}
