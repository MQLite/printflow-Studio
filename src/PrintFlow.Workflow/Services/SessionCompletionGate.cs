using System.Collections.Concurrent;
using PrintFlow.Domain.Ids;

namespace PrintFlow.Workflow.Services;

/// <summary>
/// Serialises one session's workflow mutation, completion/retention, recovery and external
/// delivery authority checks within the single application instance. This is independent of
/// the workstation automation lock; stop signaling deliberately remains outside this gate.
/// </summary>
internal static class SessionCompletionGate
{
    private static readonly ConcurrentDictionary<SessionId, SemaphoreSlim> Gates = new();

    public static async Task<IDisposable> EnterAsync(SessionId id, CancellationToken cancellationToken)
    {
        SemaphoreSlim gate = Gates.GetOrAdd(id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        return new Lease(gate);
    }

    public static async Task<IDisposable?> TryEnterAsync(SessionId id, CancellationToken cancellationToken)
    {
        SemaphoreSlim gate = Gates.GetOrAdd(id, _ => new SemaphoreSlim(1, 1));
        return await gate.WaitAsync(0, cancellationToken) ? new Lease(gate) : null;
    }

    public static async Task<IDisposable> EnterAllAsync(IEnumerable<SessionId> ids, CancellationToken cancellationToken)
    {
        // Cross-session jobs can overlap. Always take the gates in the same order.
        var group = new LeaseGroup();
        try
        {
            foreach (var id in ids.Distinct().OrderBy(id => id.Value))
                group.Leases.Push(await EnterAsync(id, cancellationToken));
            return group;
        }
        catch
        {
            group.Dispose();
            throw;
        }
    }

    private sealed class LeaseGroup : IDisposable
    {
        public Stack<IDisposable> Leases { get; } = new();
        public void Dispose()
        {
            while (Leases.TryPop(out var lease)) lease.Dispose();
        }
    }

    private sealed class Lease(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }
}
