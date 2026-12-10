using PrintFlow.Domain.Files;
using PrintFlow.Infrastructure.Automation;
using PrintFlow.Workflow.Ports;

namespace PrintFlow.Infrastructure.Adapters.Photoshop;

/// <summary>
/// Builds the production Photoshop foundation for the controlled workstation smoke
/// (Epic 11400 Part A §19, §20).
/// </summary>
/// <remarks>
/// This exists because the alternative was worse. The registered environment gate refuses every
/// <c>Production</c> adapter on a workstation that has not verified — correctly, and since Epic
/// 11500 Part B on evidence rather than unconditionally. The tempting shortcut is to relax the gate so the
/// smoke can run; that would weaken the one control standing between a half-built adapter and a
/// live session, and §19 rules it out.
///
/// So the smoke gets its own composition instead, and what that buys is precise: the object
/// graph assembled here produces an <see cref="IPhotoshopAutomationFoundation"/> and nothing
/// else. It has no session, no repository, no workflow engine and no
/// <c>IPhotoshopOutputProcessor</c> registration, so nothing composed here can start a session,
/// record an attempt or create a Revision — the gate stays authoritative over everything it was
/// authoritative over before, because none of that is reachable from this graph at all.
///
/// <see cref="CreateProductionProcessor"/> is Part C2A's addition, and it is the counterpart to
/// the Meitu composition's method of the same name. It exists now for the reason that one does:
/// C2A is the first slice in which the Photoshop workflow seam can genuinely complete an
/// operation, and §26 asks for that to be proved through the seam <c>SessionService</c> actually
/// uses. It composes the same object graph, reached through <c>IPhotoshopOutputProcessor</c>, and
/// changes nothing about registration or <c>Adapters.Mode</c>.
/// </remarks>
public static class PhotoshopAutomationComposition
{
    /// <summary>Composes the real Win32 foundation against the signed preset.</summary>
    /// <param name="presetManifestAbsolutePath">The signed workstation preset manifest.</param>
    /// <param name="expectedPresetSha256">The digest configuration says the manifest must hash to.</param>
    /// <param name="workspace">The workspace that resolves managed references to paths.</param>
    /// <param name="evidenceDirectory">Where failure captures are written. Local, never committed.</param>
    /// <param name="clock">Time source for every bounded wait.</param>
    /// <param name="options">Timings; defaults are used when omitted.</param>
    public static IPhotoshopAutomationFoundation CreateFoundation(
        string presetManifestAbsolutePath,
        Sha256 expectedPresetSha256,
        IWorkspace workspace,
        string evidenceDirectory,
        TimeProvider clock,
        PhotoshopAutomationOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(presetManifestAbsolutePath);
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentException.ThrowIfNullOrWhiteSpace(evidenceDirectory);
        ArgumentNullException.ThrowIfNull(clock);

        return Create(
            presetManifestAbsolutePath,
            expectedPresetSha256,
            workspace,
            evidenceDirectory,
            clock,
            options);
    }

    /// <summary>
    /// Composes the Part A foundation plus the closed B1A.3 in-memory preparation seam for the
    /// controlled Photoshop smoke. It still exposes no workflow output operation.
    /// </summary>
    public static IPhotoshopPreparationAutomation CreatePreparationAutomation(
        string presetManifestAbsolutePath,
        Sha256 expectedPresetSha256,
        IWorkspace workspace,
        string evidenceDirectory,
        TimeProvider clock,
        PhotoshopAutomationOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(presetManifestAbsolutePath);
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentException.ThrowIfNullOrWhiteSpace(evidenceDirectory);
        ArgumentNullException.ThrowIfNull(clock);

        return Create(
            presetManifestAbsolutePath,
            expectedPresetSha256,
            workspace,
            evidenceDirectory,
            clock,
            options);
    }

    /// <summary>
    /// Composes the closed B1B CMYK + W1 operation for controlled workstation proof. It exposes
    /// no workflow output, TIFF, save, arbitrary Action or generic scripting surface.
    /// </summary>
    public static IPhotoshopW1Automation CreateW1Automation(
        string presetManifestAbsolutePath,
        Sha256 expectedPresetSha256,
        IWorkspace workspace,
        string evidenceDirectory,
        TimeProvider clock,
        PhotoshopAutomationOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(presetManifestAbsolutePath);
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentException.ThrowIfNullOrWhiteSpace(evidenceDirectory);
        ArgumentNullException.ThrowIfNull(clock);

        return Create(
            presetManifestAbsolutePath,
            expectedPresetSha256,
            workspace,
            evidenceDirectory,
            clock,
            options);
    }

    /// <summary>
    /// Composes the closed C1 TIFF candidate operation for controlled workstation proof. It does
    /// not expose or invoke the workflow output seam.
    /// </summary>
    public static IPhotoshopTiffAutomation CreateTiffAutomation(
        string presetManifestAbsolutePath,
        Sha256 expectedPresetSha256,
        IWorkspace workspace,
        string evidenceDirectory,
        TimeProvider clock,
        PhotoshopAutomationOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(presetManifestAbsolutePath);
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentException.ThrowIfNullOrWhiteSpace(evidenceDirectory);
        ArgumentNullException.ThrowIfNull(clock);

        return Create(
            presetManifestAbsolutePath,
            expectedPresetSha256,
            workspace,
            evidenceDirectory,
            clock,
            options);
    }

    /// <summary>
    /// The same object graph, reached through the workflow seam instead
    /// (Epic 11400 Part C2A §26).
    /// </summary>
    /// <remarks>
    /// A caller here can run the whole real operation — open, prepare, W1, save, validate — and
    /// get a real <c>AdapterOutput</c> back. What it cannot do is anything downstream of that on
    /// its own: no session, repository or workflow engine is composed here, so this graph creates
    /// no attempt row, no Revision and no ReviewRequired step. A controlled test that wants those
    /// must supply a real <c>SessionService</c> and its own gate, which is exactly what makes the
    /// bypass visible and confined to the test seam.
    /// <para>
    /// <c>Adapters.Mode</c> and the application's registration are untouched. The normal
    /// composition still wires the Fake adapter, and the registered
    /// <c>VerifiedEnvironmentGate</c> still decides every <c>Production</c> adapter it is asked
    /// about from the workstation verifier, never from this seam (§27).
    /// </para>
    /// </remarks>
    public static IPhotoshopOutputProcessor CreateProductionProcessor(
        string presetManifestAbsolutePath,
        Sha256 expectedPresetSha256,
        IWorkspace workspace,
        string evidenceDirectory,
        TimeProvider clock,
        PhotoshopAutomationOptions? options = null, DesktopOperationProgress? progress = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(presetManifestAbsolutePath);
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentException.ThrowIfNullOrWhiteSpace(evidenceDirectory);
        ArgumentNullException.ThrowIfNull(clock);

        return Create(
            presetManifestAbsolutePath,
            expectedPresetSha256,
            workspace,
            evidenceDirectory,
            clock,
            options, progress);
    }

    private static ProductionPhotoshopOutputProcessor Create(
        string presetManifestAbsolutePath,
        Sha256 expectedPresetSha256,
        IWorkspace workspace,
        string evidenceDirectory,
        TimeProvider clock,
        PhotoshopAutomationOptions? options, DesktopOperationProgress? progress = null)
    {
        PhotoshopAutomationOptions resolved = options ?? new PhotoshopAutomationOptions();

        PresetPhotoshopBaselineProvider baselines = new(presetManifestAbsolutePath, expectedPresetSha256);
        Win32ExternalAppWindowLocator locator = new();
        Win32VerifiedControlSink controls = new();
        Win32ScopedInputSink input = new(locator);
        GdiWindowEvidenceSink evidence = new(evidenceDirectory, clock);

        GuardedPhotoshopUiDriver driver = new(
            locator, controls, input, evidence, baselines, resolved, clock);

        return new ProductionPhotoshopOutputProcessor(
            baselines, locator, driver, workspace, resolved, clock,
            new RotPhotoshopRuntimeFactReader()) { Progress = progress ?? new() };
    }
}
