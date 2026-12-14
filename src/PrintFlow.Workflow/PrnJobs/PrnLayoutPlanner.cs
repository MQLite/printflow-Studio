using System.Collections;
using System.Globalization;
using PrintFlow.Domain.Ids;
using PrintFlow.Domain.Results;
using static PrintFlow.Workflow.Prn.PrnMillimetres;

namespace PrintFlow.Workflow.Prn;

public sealed record PrnLayout(double PageWidthMm, double OccupiedWidthMm, double HeightMm,
    IReadOnlyList<PrnPlacement> Placements)
{
    // Preview only. Recorded placements remain the source of truth on replay.
    [System.Text.Json.Serialization.JsonIgnore]
    public double? ReducedHorizontalGapMm { get; internal init; }
}

public static partial class PrnLayoutPlanner
{
    public static OperationResult<Unit> ValidateExternal(ExternalTiffLayout confirmed, CancellationToken ct)
    {
        if (!Enum.IsDefined(confirmed.Rotation) || confirmed.Inputs.Any(i => !i.Confirmed || i.Id == Guid.Empty) ||
            confirmed.Preset.GapMm < 10 || confirmed.Layout.Placements.Any(p =>
                (confirmed.Rotation == TiffRotation.Original && p.RotationDegrees != 0) ||
                (confirmed.Rotation == TiffRotation.QuarterTurn && p.RotationDegrees != 90)))
            return OperationResult.Fail<Unit>(FailureCode.PreconditionNotMet, "The external TIFF layout is not confirmed.");
        return PrnLayoutValidator.ValidateWorkstationPlan(confirmed.Inputs.Select(PrnLayoutInput.From).ToArray(),
            confirmed.Preset, confirmed.Layout, ct).Map(_ => Unit.Value);
    }

    /// <summary>Prepare the submitted quantities on the fixed HS 3200 DTF workstation grid.
    /// HeightMm on this result is the paper height to write, including the last raster row.</summary>
    public static Task<OperationResult<PrnLayout>> PlanForWorkstationAsync(PrnJobSnapshot job,
        CancellationToken cancellationToken = default) => Task.Run<OperationResult<PrnLayout>>(() =>
    {
        if (job.Mode == PrnJobMode.ExternalTiff)
        {
            if (job.External is not { Method: PrnGenerationMethod.Maintop } request || request.Confirmed.Preset != job.Preset)
                return OperationResult.Fail<PrnLayout>(FailureCode.PreconditionNotMet, "External PRN request or preset is missing.");
            var check = ValidateExternal(request.Confirmed, cancellationToken);
            return check.IsFailure ? check.Failure : request.Confirmed.Layout;
        }
        if (!double.IsFinite(job.Preset.GapMm) || job.Preset.GapMm < 0)
            return OperationResult.Fail<PrnLayout>(FailureCode.PreconditionNotMet, "Invalid workstation clearance.");
        var preset = job.Preset with { GapMm = Math.Max(10, job.Preset.GapMm) };
        var plan = job.Mode switch
        {
            PrnJobMode.Sample => PlanSample(job.Members, preset, cancellationToken, workstation: true, centerRows: job.CenterRows),
            PrnJobMode.ProductionRow when job.Members.Count == 1 =>
                PlanRow(job.Members[0], preset, job.Members[0].Copies, workstation: true, centerRows: job.CenterRows),
            _ => OperationResult.Fail<PrnLayout>(FailureCode.PreconditionNotMet, "Invalid PRN mode or production row members.")
        };
        if (plan.IsFailure) return plan.Failure;
        var verified = PrnLayoutValidator.ValidateWorkstationPlan(job.Members, job.Preset, plan.Value, cancellationToken);
        return verified.IsFailure ? verified.Failure : plan;
    }, cancellationToken);

    /// <summary>Plan from the approved full canvas. Omit requestedCopies to fill the row.
    /// When replaying a submitted job, pass its member's saved Copies.</summary>
    public static OperationResult<PrnLayout> PlanProductionRow(PrnJobMember member, PrnPreset preset,
        int? requestedCopies = null) => PlanRow(member, preset, requestedCopies, workstation: false);

    /// <summary>Preview the exact number of copies and the paper geometry used by workstation export.</summary>
    public static OperationResult<PrnLayout> PlanWorkstationRow(PrnJobMember member, PrnPreset preset,
        int? requestedCopies = null)
    {
        if (!double.IsFinite(preset.GapMm) || preset.GapMm < 0)
            return OperationResult.Fail<PrnLayout>(FailureCode.PreconditionNotMet, "Invalid workstation clearance.");
        var effective = preset with { GapMm = Math.Max(10, preset.GapMm) };
        var row = PlanRow(member, effective, requestedCopies, workstation: true);
        if (row.IsFailure) return row;
        var verified = PrnLayoutValidator.ValidateWorkstationPlan([member with { Copies = row.Value.Placements.Count }],
            effective, row.Value);
        return verified.IsFailure ? verified.Failure : row;
    }

    private static OperationResult<PrnLayout> PlanRow(PrnJobMember member, PrnPreset preset, int? requestedCopies,
        bool workstation, bool centerRows = true)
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
                Measure(width, height, 0, page, gap, workstation),
                Measure(height, width, 90, page, gap, workstation)
            ];
        }
        catch (OverflowException)
        {
            return OperationResult.Fail<PrnLayout>(FailureCode.PreconditionNotMet, "Production row geometry exceeds the supported numeric range.");
        }
        var best = orientations.Where(o => o.Capacity >= (requestedCopies ?? 1))
            .OrderBy(o => o.Top + o.HeightMm).ThenByDescending(o => o.Capacity).ThenBy(o => o.Angle)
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
        decimal bottom = best.Top + best.HeightMm;
        try
        {
            decimal span = best.LeftEdge(count - 1) + best.WidthMm;
            decimal left = centerRows ? CenteredMargin(Millimetres(preset.WidthMm), span, workstation) : 0;
            var placements = new RowPlacements(member.ReviewId, best, count, left);
            return new PrnLayout(preset.WidthMm, AsDouble(left + span),
                AsDouble(workstation ? WorkstationPageHeight(bottom) : bottom), placements);
        }
        catch (OverflowException)
        {
            return OperationResult.Fail<PrnLayout>(FailureCode.PreconditionNotMet, "Workstation page height exceeds the supported numeric range.");
        }
    }

    private static decimal CenteredMargin(decimal page, decimal span, bool workstation)
    {
        decimal margin = (page - span) / 2;
        return workstation ? decimal.Round(margin, 3) : margin;
    }

    private sealed record Orientation(decimal WidthMm, decimal HeightMm, int Angle, decimal PitchMm, decimal Capacity, decimal Top)
    {
        public decimal LeftEdge(int index) => index * PitchMm;
    }

    private static Orientation Measure(decimal width, decimal height, int angle, decimal page, decimal gap, bool workstation)
    {
        decimal pitch = NextCoordinate(width + gap, workstation);
        decimal remaining = page - width;
        decimal capacity = remaining < 0 ? 0 : 1 + (remaining - remaining % pitch) / pitch;
        return new Orientation(width, height, angle, pitch, capacity, PlaceTop(0, height, angle, workstation));
    }

    // Every position follows from its index, even when a custom zero-gap preset fits many copies.
    private sealed class RowPlacements(ReviewId reviewId, Orientation orientation, int count, decimal left) : IReadOnlyList<PrnPlacement>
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
                return new PrnPlacement(reviewId, index + 1, AsDouble(left + orientation.LeftEdge(index)), AsDouble(orientation.Top),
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
