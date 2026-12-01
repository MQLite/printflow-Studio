using System.Collections;
using System.Globalization;
using PrintFlow.Domain.Ids;
using PrintFlow.Domain.Results;

namespace PrintFlow.Workflow.Prn;

public sealed record PrnLayout(double PageWidthMm, double OccupiedWidthMm, double HeightMm,
    IReadOnlyList<PrnPlacement> Placements);

public static partial class PrnLayoutPlanner
{
    /// <summary>Plan from the approved full canvas. Omit requestedCopies to fill the row.
    /// When replaying a submitted job, pass its member's saved Copies.</summary>
    public static OperationResult<PrnLayout> PlanProductionRow(PrnJobMember member, PrnPreset preset,
        int? requestedCopies = null)
    {
        if (!Positive(member.WidthMm) || !Positive(member.HeightMm) || !Positive(preset.WidthMm) ||
            !double.IsFinite(preset.GapMm) || preset.GapMm < 0 || requestedCopies is <= 0)
            return OperationResult.Fail<PrnLayout>(FailureCode.PreconditionNotMet, "Invalid production row dimensions, gap or copy count.");

        Orientation[] orientations;
        try
        {
            decimal width = Millimetres(member.WidthMm), height = Millimetres(member.HeightMm);
            decimal page = Millimetres(preset.WidthMm), gap = Millimetres(preset.GapMm);
            orientations = [
                Measure(width, height, 0, page, gap),
                Measure(height, width, 90, page, gap)
            ];
        }
        catch (OverflowException)
        {
            return OperationResult.Fail<PrnLayout>(FailureCode.PreconditionNotMet, "Production row geometry exceeds the supported numeric range.");
        }
        var best = orientations.Where(o => o.Capacity >= (requestedCopies ?? 1))
            .OrderBy(o => o.HeightMm).ThenByDescending(o => o.Capacity).ThenBy(o => o.Angle)
            .FirstOrDefault();
        if (best is null)
        {
            decimal maximum = orientations.Max(o => o.Capacity);
            string file = member.Source.FileName;
            string detail = maximum == 0
                ? FormattableString.Invariant($"{file} measures {member.WidthMm} × {member.HeightMm} mm and exceeds the {preset.WidthMm} mm page in both orientations.")
                : FormattableString.Invariant($"{file} fits at most {maximum} copies in one row.");
            return OperationFailure.Create(FailureCode.PreconditionNotMet, detail, context: new Dictionary<string, string>
            {
                ["fileName"] = file,
                ["widthMm"] = member.WidthMm.ToString(CultureInfo.InvariantCulture),
                ["heightMm"] = member.HeightMm.ToString(CultureInfo.InvariantCulture),
                ["pageWidthMm"] = preset.WidthMm.ToString(CultureInfo.InvariantCulture),
                ["maxCopies"] = maximum.ToString("0", CultureInfo.InvariantCulture),
            });
        }

        if (requestedCopies is null && best.Capacity > int.MaxValue)
            return OperationResult.Fail<PrnLayout>(FailureCode.PreconditionNotMet, "The row exceeds the supported copy count. Specify a smaller quantity.");

        int count = requestedCopies ?? (int)best.Capacity;
        var placements = new RowPlacements(member.ReviewId, best, count);
        return new PrnLayout(preset.WidthMm, AsDouble(best.LeftEdge(count - 1) + best.WidthMm),
            AsDouble(best.HeightMm), placements);
    }

    private static bool Positive(double value) => double.IsFinite(value) && value > 0;

    // Use the round-trip millimetre values from the job. A direct double-to-decimal cast
    // drops significant digits and can turn a slightly oversize canvas into an exact fit.
    private static decimal Millimetres(double value)
    {
        decimal mm = decimal.Parse(value.ToString("R", CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture);
        if (AsDouble(mm) != value)
            throw new OverflowException();
        return mm;
    }

    private static double AsDouble(decimal value) =>
        double.Parse(value.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);

    private sealed record Orientation(decimal WidthMm, decimal HeightMm, int Angle, decimal PitchMm, decimal Capacity)
    {
        public decimal LeftEdge(int index) => index * PitchMm;
    }

    private static Orientation Measure(decimal width, decimal height, int angle, decimal page, decimal gap)
    {
        decimal pitch = width + gap;
        decimal available = page + gap;
        decimal capacity = (available - available % pitch) / pitch;
        return new Orientation(width, height, angle, pitch, capacity);
    }

    // Every position follows from its index, even when a custom zero-gap preset fits many copies.
    private sealed class RowPlacements(ReviewId reviewId, Orientation orientation, int count) : IReadOnlyList<PrnPlacement>
    {
        private readonly double _widthMm = AsDouble(orientation.WidthMm);
        private readonly double _heightMm = AsDouble(orientation.HeightMm);

        public int Count => count;
        public PrnPlacement this[int index]
        {
            get
            {
                ArgumentOutOfRangeException.ThrowIfNegative(index);
                ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, Count);
                return new PrnPlacement(reviewId, index + 1, AsDouble(orientation.LeftEdge(index)), 0,
                    _widthMm, _heightMm, orientation.Angle);
            }
        }

        public IEnumerator<PrnPlacement> GetEnumerator()
        {
            for (int i = 0; i < Count; i++)
                yield return this[i];
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
