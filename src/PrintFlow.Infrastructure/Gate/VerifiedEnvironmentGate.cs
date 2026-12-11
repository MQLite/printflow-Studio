using System.Collections.Immutable;
using PrintFlow.Domain.Results;
using PrintFlow.Infrastructure.Verification;
using PrintFlow.Workflow.Ports;

namespace PrintFlow.Infrastructure.Gate;

/// <summary>
/// Reports workstation diagnostics and optionally enforces them for explicit validation callers.
/// </summary>
/// <remarks>
/// The application composes this with environment enforcement disabled. Ordinary processing
/// consults no workstation report or live probe; the adapters perform their operation-specific
/// executable, document, interface and foreground checks under the workstation automation lease.
/// Explicit diagnostics still report actual failures. Validation runners may retain enforcement.
/// </remarks>
public sealed class VerifiedEnvironmentGate :
    IPreparingEnvironmentGate,
    IWorkstationScopedEnvironmentGate,
    IApplicationEnvironmentGate,
    IInternalProductionEnvironmentGate,
    IEnvironmentDiagnostics
{
    /// <summary>The resource key shown when nothing more specific can be named.</summary>
    internal const string GeneralMessageKey = "Failure_EnvironmentNotVerified";

    /// <summary>The prefix every per-check operator message key shares.</summary>
    internal const string CheckMessageKeyPrefix = "EnvironmentCheck_";

    /// <summary>
    /// How much of one check's explanation reaches the persisted failure context.
    /// </summary>
    /// <remarks>
    /// A cap rather than a trust in the verifier's brevity: §9 forbids the failure from carrying
    /// manifest JSON, registry state or a machine inventory, and the way to keep that true is for
    /// the structure to be incapable of holding one.
    /// </remarks>
    private const int MaxExplanationLength = 200;

    /// <summary>How many failed checks are itemised before the context stops enumerating.</summary>
    private const int MaxItemisedFailures = 8;

    private readonly IProductionWorkstationVerifier _verifier;
    private readonly IEnvironmentReadinessObservations? _observations;
    private readonly bool _requireEnvironmentVerification;

    /// <param name="verifier">
    /// The workstation verifier used for diagnostics and explicitly enforced validation.
    /// </param>
    /// <param name="requireEnvironmentVerification">
    /// Whether processing requires a passing workstation report. The normal app sets this false.
    /// </param>
    public VerifiedEnvironmentGate(IProductionWorkstationVerifier verifier,
        IEnvironmentReadinessObservations? observations = null,
        bool requireEnvironmentVerification = true)
    {
        ArgumentNullException.ThrowIfNull(verifier);
        _verifier = verifier;
        _observations = observations;
        _requireEnvironmentVerification = requireEnvironmentVerification;
    }

    /// <inheritdoc />
    /// <remarks>
    /// <see cref="AdapterExecutionMode.Fake"/> is allowed whatever the workstation looks like, and
    /// the verifier is not even consulted for it (§11). A wrong Photoshop digest or a second
    /// monitor must not stop development, QA, or an operator troubleshooting the very workstation
    /// that is failing verification.
    /// </remarks>
    public OperationResult<Unit> Verify(AdapterExecutionMode mode) => mode switch
    {
        AdapterExecutionMode.Fake => OperationResult.Ok(),
        AdapterExecutionMode.Production => AuthoriseProduction(),

        // An execution mode this gate does not recognise is refused, not waved through: a new
        // member of the enum arriving without a decision here is exactly the case where failing
        // open would be silent.
        _ => OperationResult.Fail<Unit>(
            FailureCode.EnvironmentNotVerified, $"Unknown adapter execution mode '{mode}'."),
    };

    /// <inheritdoc />
    public OperationResult<Unit> Verify(
        AdapterExecutionMode mode,
        IWorkstationAutomationLease workstationLease)
    {
        ArgumentNullException.ThrowIfNull(workstationLease);
        return mode switch
        {
            AdapterExecutionMode.Fake => OperationResult.Ok(),
            AdapterExecutionMode.Production => AuthoriseProduction(workstationLease),
            _ => OperationResult.Fail<Unit>(
                FailureCode.EnvironmentNotVerified, $"Unknown adapter execution mode '{mode}'."),
        };
    }

    /// <inheritdoc />
    public OperationResult<Unit> VerifyForInternalWork(AdapterExecutionMode mode) => mode switch
    {
        AdapterExecutionMode.Fake => OperationResult.Ok(),
        AdapterExecutionMode.Production => AuthoriseInternalProduction(),
        _ => OperationResult.Fail<Unit>(
            FailureCode.EnvironmentNotVerified, $"Unknown adapter execution mode '{mode}'."),
    };

    /// <inheritdoc />
    public async Task<OperationResult<Unit>> PrepareAsync(
        AdapterExecutionMode mode, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (mode != AdapterExecutionMode.Production || !_requireEnvironmentVerification)
        {
            return Verify(mode);
        }

        long? ticket = BeginObservation();
        try
        {
            WorkstationVerificationResult result = _verifier.Verify();
            // Only application readiness can be repaired by starting the accepted apps.
            // Static trust and current desktop failures must be resolved before any launch.
            if (CanPrepareWithLiveChecks(result))
            {
                result = await _verifier.RunLiveChecksAsync(cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            CompleteObservation(ticket, result);
            return Authorise(result);
        }
        finally { AbandonObservation(ticket); }
    }

    public async Task<OperationResult<Unit>> PrepareForApplicationAsync(
        AdapterExecutionMode mode, WorkstationApplication application, CancellationToken cancellationToken,
        MeituCutoutRetry? priorCutout = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Enum.IsDefined(application))
            return OperationResult.Fail<Unit>(FailureCode.EnvironmentNotVerified, "Unknown workstation application.");
        if (mode != AdapterExecutionMode.Production || !_requireEnvironmentVerification)
            return Verify(mode);
        if (_verifier is not IApplicationProductionWorkstationVerifier verifier)
            return await PrepareAsync(mode, cancellationToken).ConfigureAwait(false);

        WorkstationVerificationResult result = verifier.VerifyForApplication(application, ownLease: null);
        if (CanPrepareWithLiveChecks(result))
        {
            result = await verifier.RunLiveChecksForApplicationAsync(application, cancellationToken, priorCutout).ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        return Authorise(result);
    }

    public OperationResult<Unit> VerifyForApplication(
        AdapterExecutionMode mode, WorkstationApplication application, IWorkstationAutomationLease workstationLease)
    {
        ArgumentNullException.ThrowIfNull(workstationLease);
        if (!Enum.IsDefined(application))
            return OperationResult.Fail<Unit>(FailureCode.EnvironmentNotVerified, "Unknown workstation application.");
        if (mode != AdapterExecutionMode.Production || !_requireEnvironmentVerification)
            return Verify(mode, workstationLease);
        if (!workstationLease.IsActive)
            return OperationResult.Fail<Unit>(FailureCode.EnvironmentNotVerified, "The workstation automation lease is inactive.");

        // Only the explicit full-workstation path publishes a readiness report.
        return _verifier is IApplicationProductionWorkstationVerifier verifier
            ? Authorise(verifier.VerifyForApplication(application, workstationLease))
            : Verify(mode, workstationLease);
    }

    private static bool CanPrepareWithLiveChecks(WorkstationVerificationResult result) =>
        !result.Verified && result.Preset is not null && result.BlockingChecks.Any() &&
        result.BlockingChecks.All(check => check.Kind is WorkstationCheckKind.Live or WorkstationCheckKind.Smoke);

    /// <inheritdoc />
    public EnvironmentReadinessReport Read()
    {
        long? ticket = BeginObservation();
        try
        {
            WorkstationVerificationResult result = _verifier.Verify();
            EnvironmentReadinessReport report = ToReadinessReport(result);
            CompleteObservation(ticket, result, report);
            return report;
        }
        finally { AbandonObservation(ticket); }
    }

    /// <inheritdoc />
    public async Task<EnvironmentReadinessReport> RunLiveChecksAsync(CancellationToken cancellationToken)
    {
        long? ticket = BeginObservation();
        try
        {
            WorkstationVerificationResult result = await _verifier
                .RunLiveChecksAsync(cancellationToken).ConfigureAwait(false);
            EnvironmentReadinessReport report = ToReadinessReport(result);
            if (!cancellationToken.IsCancellationRequested)
                CompleteObservation(ticket, result, report);
            return report;
        }
        finally { AbandonObservation(ticket); }
    }

    /// <summary>The stable per-check resource key, for the resx and for tests to enumerate.</summary>
    internal static string MessageKeyFor(WorkstationVerificationCheck check) =>
        CheckMessageKeyPrefix + check;

    /// <summary>
    /// Projects one verification result onto the operator-facing report, naming the individual
    /// facts a screen may need by themselves (SCRUM-11118).
    /// </summary>
    /// <remarks>
    /// The two named facts are lifted here rather than picked out of <c>Checks</c> by a caller,
    /// because the verification vocabulary belongs to this layer: a shell that had to know which
    /// check states the accepted output root would be a shell that knows the check list, which is
    /// exactly the coupling Part B §11.10 forbids. Both are null when the check did not run — a
    /// passive reading states nothing about the live colour setup, and an unverified manifest
    /// states nothing about the accepted root.
    /// </remarks>
    private static EnvironmentReadinessReport ToReadinessReport(WorkstationVerificationResult result)
    {
        WorkstationCheckResult? workspaceRoot = FirstOrNull(
            result, WorkstationVerificationCheck.WorkspaceRoot);
        WorkstationCheckResult? colourSetup = FirstOrNull(
            result, WorkstationVerificationCheck.PhotoshopColourSettings);

        return new EnvironmentReadinessReport(
            result.Verified,
            result.Preset?.ToString(),
            result.ObservedAt,
            [.. result.Checks.Select(check => ToReport(check) with
            {
                Lifecycle = check.Check == WorkstationVerificationCheck.PhotoshopTestImageRoundTrip
                    ? result.Lifecycle : null,
            })])
        {
            // The accepted value, never the observed one: this is the root the signed preset
            // requires, which is what "the output location" means to an operator.
            AcceptedOutputRoot = workspaceRoot is null
                ? null
                : workspaceRoot.Expected ?? workspaceRoot.Observed,
            PhotoshopColourSetup = colourSetup is null ? null : ToStatus(colourSetup.Outcome),
            Lifecycle = result.Lifecycle,
        };
    }

    private static WorkstationCheckResult? FirstOrNull(
        WorkstationVerificationResult result, WorkstationVerificationCheck check) =>
        result.Checks.FirstOrDefault(candidate => candidate.Check == check);

    private OperationResult<Unit> AuthoriseProduction(
        IWorkstationAutomationLease? workstationLease = null)
    {
        if (!_requireEnvironmentVerification) return OperationResult.Ok();
        long? ticket = BeginObservation();
        try
        {
            WorkstationVerificationResult result = _verifier.Verify(workstationLease);
            CompleteObservation(ticket, result);
            return Authorise(result);
        }
        finally { AbandonObservation(ticket); }
    }

    private OperationResult<Unit> AuthoriseInternalProduction()
    {
        if (!_requireEnvironmentVerification) return OperationResult.Ok();
        long? ticket = BeginObservation();
        try
        {
            bool subset = _verifier is IInternalProductionWorkstationVerifier;
            WorkstationVerificationResult result = _verifier is IInternalProductionWorkstationVerifier internalVerifier
                ? internalVerifier.VerifyForInternalWork()
                : _verifier.Verify();
            // Internal work can omit automation availability. Its success cannot vouch for
            // the full workstation; a real failed observation still supplies its first reason.
            if (!subset || !result.Verified) CompleteObservation(ticket, result);
            return Authorise(result);
        }
        finally { AbandonObservation(ticket); }
    }

    private long? BeginObservation()
    {
        try { return _observations?.Begin(); }
        catch (Exception) { return null; }
    }

    private void CompleteObservation(long? ticket, WorkstationVerificationResult result,
        EnvironmentReadinessReport? report = null)
    {
        if (ticket is not { } started || result.Checks.Any(c => c.FailureCode == FailureCode.Cancelled)) return;
        try { _observations?.Complete(started, report ?? ToReadinessReport(result)); }
        catch (Exception) { /* Optional projection/publication must never change admission. */ }
    }

    private void AbandonObservation(long? ticket)
    {
        if (ticket is not { } started) return;
        try { _observations?.Abandon(started); }
        catch (Exception) { /* Preserve the original result/exception and lease ownership. */ }
    }

    private static OperationResult<Unit> Authorise(WorkstationVerificationResult result) =>
        result.Verified
            ? OperationResult.Ok()
            : OperationResult.Fail<Unit>(OperationFailure.Create(
                FailureCode.EnvironmentNotVerified,
                Truncate(result.Describe(), MaxExplanationLength * MaxItemisedFailures),
                isRetryable: false,
                context: ContextFor(result),
                messageKey: PrimaryMessageKeyFor(result)));

    /// <summary>
    /// The most specific message key the failure can honestly claim (§22).
    /// </summary>
    /// <remarks>
    /// The first blocking failure in evaluation order, which is also the earliest thing wrong:
    /// a manifest that did not verify is reported as that rather than as the display mismatch it
    /// would have gone on to find had it kept reading. The general key is the fallback for a
    /// result with no itemised failure at all — a manifest so unreadable that verification could
    /// not even name a check.
    /// </remarks>
    private static string PrimaryMessageKeyFor(WorkstationVerificationResult result) =>
        result.BlockingChecks.Select(f => MessageKeyFor(f.Check)).FirstOrDefault() ?? GeneralMessageKey;

    /// <summary>
    /// A bounded structured account of the refusal (§9).
    /// </summary>
    /// <remarks>
    /// Failed check names, their failure codes, one concise capped sentence each, the observation
    /// time and the preset identity — and nothing else. Explicitly absent: the manifest, the
    /// evidence chain, registry state, a machine inventory, and any expected/observed pair, which
    /// on this record can hold an accepted path or digest and has no business being persisted on
    /// a workflow attempt. An operator who needs those reads
    /// <see cref="IEnvironmentDiagnostics"/>.
    /// </remarks>
    private static IReadOnlyDictionary<string, string> ContextFor(WorkstationVerificationResult result)
    {
        ImmutableArray<WorkstationCheckResult> failures = [.. result.BlockingChecks.Take(MaxItemisedFailures)];

        Dictionary<string, string> context = new(StringComparer.Ordinal)
        {
            ["verification.result"] = "NotVerified",
            ["verification.observedAt"] = result.ObservedAt.ToString("u"),
            ["verification.preset"] = result.Preset?.ToString() ?? "(unverified)",
            ["verification.failedChecks"] = failures.Length == 0
                ? "(none itemised)"
                : string.Join(", ", failures.Select(f => f.Check.ToString())),
        };

        foreach (WorkstationCheckResult failure in failures)
        {
            context[$"verification.failure.{failure.Check}"] =
                $"{failure.FailureCode?.ToString() ?? nameof(FailureCode.EnvironmentNotVerified)}: " +
                Truncate(failure.Explanation, MaxExplanationLength);
        }

        // Advisories are preserved so support can see them, and are labelled as advisories so
        // nobody later reads one as the reason Production is closed (§8).
        string[] advisories = [.. result.Advisories.Select(a => a.Check.ToString())];
        if (advisories.Length > 0)
        {
            context["verification.advisories"] = string.Join(", ", advisories);
        }

        return context;
    }

    private static EnvironmentCheckStatus ToStatus(WorkstationCheckOutcome outcome) => outcome switch
    {
        WorkstationCheckOutcome.Passed => EnvironmentCheckStatus.Passed,
        WorkstationCheckOutcome.Failed => EnvironmentCheckStatus.Failed,
        WorkstationCheckOutcome.Blocked => EnvironmentCheckStatus.Blocked,
        _ => EnvironmentCheckStatus.Advisory,
    };

    private static EnvironmentCheckReport ToReport(WorkstationCheckResult check) =>
        new(check.Check.ToString(),
            ToStatus(check.Outcome),
            check.Outcome != WorkstationCheckOutcome.Advisory,
            MessageKeyFor(check.Check),
            Truncate(check.Explanation, MaxExplanationLength),
            check.Expected,
            check.Observed,
            check.Kind is WorkstationCheckKind.Live or WorkstationCheckKind.Smoke
                ? EnvironmentCheckPhase.LiveApplication
                : EnvironmentCheckPhase.Automatic);

    private static string Truncate(string text, int limit) =>
        text.Length <= limit ? text : string.Concat(text.AsSpan(0, limit - 1), "…");
}
