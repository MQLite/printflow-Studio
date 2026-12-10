using System.Collections.Immutable;
using PrintFlow.Domain.Results;

namespace PrintFlow.Infrastructure.Automation;

public sealed record DesktopProgressStep(int Number, DateTimeOffset Time, string Key, string? Argument);

public sealed record DesktopProgressSnapshot(string Application, string Operation, string Status,
    ImmutableArray<DesktopProgressStep> Steps, string? Detail, DateTimeOffset Updated);

/// <summary>Read-only telemetry for the operator. No UI callbacks run on the automation thread.</summary>
public sealed class DesktopOperationProgress
{
    // Flows through nested adapter calls and Task.Run without changing the control or stop contracts.
    private sealed record RunReporter(Action<string, string?, bool> Step, Action<string> Warn);
    private static readonly AsyncLocal<RunReporter?> Reporter = new();
    private readonly object _gate = new();
    private readonly List<DesktopProgressSnapshot> _active = [];
    private DesktopProgressSnapshot? _last;

    public DesktopProgressSnapshot? Current
    {
        get { lock (_gate) return _active.LastOrDefault() ?? _last; }
    }

    internal static void Step(string key, string? argument = null, bool refresh = false) =>
        Reporter.Value?.Step(key, argument, refresh);

    internal static void Warn(string detail) => Reporter.Value?.Warn(detail);

    internal Task<OperationResult<T>> TrackAsync<T>(string app, string operation, Func<Task<OperationResult<T>>> run) =>
        TrackResultAsync(app, operation, run, r => r.IsFailure ? (r.Failure.Code, r.Failure.TechnicalDetail) : null);

    internal async Task<T> TrackResultAsync<T>(string app, string operation, Func<Task<T>> run,
        Func<T, (FailureCode? Code, string Detail)?> getFailure)
    {
        var now = DateTimeOffset.Now;
        var snapshot = new DesktopProgressSnapshot(app, operation, "Running",
            [new(1, now, "Check", null)], null, now);
        lock (_gate) _active.Add(snapshot);
        var previous = Reporter.Value;
        string? warning = null;
        Reporter.Value = new((key, argument, refresh) =>
        {
            lock (_gate)
            {
                int index = _active.FindIndex(s => ReferenceEquals(s, snapshot));
                if (index < 0) return;
                var steps = snapshot.Steps;
                if (steps[^1].Key == key && steps[^1].Argument == argument) return;
                if (refresh && steps[^1].Key == key)
                {
                    _active[index] = snapshot = snapshot with
                    {
                        Steps = steps.SetItem(steps.Length - 1, steps[^1] with { Argument = argument }),
                        Updated = DateTimeOffset.Now,
                    };
                    return;
                }
                var step = new DesktopProgressStep(steps[^1].Number + 1, DateTimeOffset.Now, key, argument);
                if (steps.Length == 4) steps = steps.RemoveAt(0);
                _active[index] = snapshot = snapshot with { Steps = steps.Add(step), Updated = step.Time };
            }
        }, message => Volatile.Write(ref warning, message));
        string status = "Failed";
        string? detail = null;
        try
        {
            var result = await run().ConfigureAwait(false);
            var failure = getFailure(result);
            detail = failure?.Detail ?? Volatile.Read(ref warning);
            status = failure is null ? detail is null ? "Completed" : "Warning" :
                failure.Value.Code == FailureCode.Cancelled ? "Stopped" : "Failed";
            return result;
        }
        catch (OperationCanceledException) { status = "Stopped"; throw; }
        catch (Exception ex) { detail = ex.Message; throw; }
        finally
        {
            Reporter.Value = previous;
            lock (_gate)
            {
                _active.RemoveAll(s => ReferenceEquals(s, snapshot));
                _last = snapshot with { Status = status, Detail = detail, Updated = DateTimeOffset.Now };
            }
        }
    }
}
