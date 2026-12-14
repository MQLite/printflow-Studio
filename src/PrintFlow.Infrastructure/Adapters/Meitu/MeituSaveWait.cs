using System.Globalization;
using PrintFlow.Domain.Results;

namespace PrintFlow.Infrastructure.Adapters.Meitu;

/// <summary>One export, from invoking Save until its dialog has focus or the wait fails.</summary>
internal readonly record struct MeituSaveWait(
    long WindowWaitMs, int SurfaceRetries, long? FocusWaitMs, int FocusRetries, int EmptyFocusRetries)
{
    // The same keys go to successful attempt notes and structured failure logs.
    private Dictionary<string, string> Fields()
    {
        Dictionary<string, string> fields = new()
        {
            ["saveWindowWaitMs"] = WindowWaitMs.ToString(CultureInfo.InvariantCulture),
            ["saveSurfaceRetries"] = SurfaceRetries.ToString(CultureInfo.InvariantCulture),
            ["saveFocusRetries"] = FocusRetries.ToString(CultureInfo.InvariantCulture),
            ["saveEmptyFocusRetries"] = EmptyFocusRetries.ToString(CultureInfo.InvariantCulture),
        };
        if (FocusWaitMs is long elapsed)
            fields["saveFocusWaitMs"] = elapsed.ToString(CultureInfo.InvariantCulture);
        return fields;
    }

    public string Notes => string.Join(" ", Fields().Select(pair => $"{pair.Key}={pair.Value}"));

    public OperationFailure AttachTo(OperationFailure failure)
    {
        Dictionary<string, string> context = new(failure.Context);
        foreach (var pair in Fields()) context[pair.Key] = pair.Value;
        // Stop and Take Over retain the adapter's detail but filter its context.
        return failure with { Context = context, TechnicalDetail = $"{failure.TechnicalDetail} {Notes}" };
    }

    internal sealed class Timer(TimeProvider clock)
    {
        private readonly long _start = clock.GetTimestamp();
        private long? _focusStart;
        public int SurfaceRetries { get; set; }
        public int FocusRetries { get; set; }
        public int EmptyFocusRetries { get; set; }

        public void StartFocusWait() => _focusStart = clock.GetTimestamp();

        public MeituSaveWait Snapshot()
        {
            long end = clock.GetTimestamp();
            long Milliseconds(long from) => clock.GetElapsedTime(from, end).Ticks / TimeSpan.TicksPerMillisecond;
            return new(Milliseconds(_start), SurfaceRetries,
                _focusStart is long start ? Milliseconds(start) : null, FocusRetries, EmptyFocusRetries);
        }
    }
}
