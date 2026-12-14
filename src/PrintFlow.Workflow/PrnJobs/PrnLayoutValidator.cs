using System.Globalization;
using PrintFlow.Domain.Ids;
using PrintFlow.Domain.Results;
using static PrintFlow.Workflow.Prn.PrnMillimetres;

namespace PrintFlow.Workflow.Prn;

/// <summary>The reselected object's unmodified MainTop position-panel fields. Mark an axis exact
/// only with independent evidence (e.g. a verified snap to the page origin). A matching displayed
/// value alone leaves up to one display increment of uncertainty.</summary>
public sealed record MainTopObjectReadback(ReviewId ReviewId, int CopyNumber, double XMm, double YMm,
    double PanelWidthMm, double PanelHeightMm, int RotationDegrees, bool ExactX = false, bool ExactY = false);

public static class PrnLayoutValidator
{
    private const decimal PanelResolution = 0.0001m;
    private enum GeometrySource { Plan, WorkstationPlan, Panel }

    public static OperationResult<Unit> Validate(IReadOnlyList<PrnJobMember> members, PrnPreset preset,
        PrnLayout layout, CancellationToken token = default) =>
        CheckPlan(members.Select(PrnLayoutInput.From).ToArray(), preset, layout, GeometrySource.Plan, token).Map(_ => Unit.Value);

    public static OperationResult<Unit> ValidateWorkstationPlan(IReadOnlyList<PrnJobMember> members, PrnPreset preset,
        PrnLayout layout, CancellationToken token = default) =>
        ValidateWorkstationPlan(members.Select(PrnLayoutInput.From).ToArray(), preset, layout, token).Map(_ => Unit.Value);

    internal static OperationResult<PrnLayout> ValidateWorkstationPlan(IReadOnlyList<PrnLayoutInput> members, PrnPreset preset,
        PrnLayout layout, CancellationToken token) => CheckPlan(members, preset, layout, GeometrySource.WorkstationPlan, token)
            .Map(reducedGap => layout with { ReducedHorizontalGapMm = reducedGap });

    private static OperationResult<double?> CheckPlan(IReadOnlyList<PrnLayoutInput> members, PrnPreset preset,
        PrnLayout layout, GeometrySource source, CancellationToken token) =>
        Check(members, preset, layout.PageWidthMm, layout.HeightMm, layout.Placements.Select(p => (p, true, true)),
            layout.OccupiedWidthMm, source, token);

    /// <summary>Check the actual paper and every reselected object against the approved canvases.
    /// At 90° MainTop reports the lower-left anchor and the unrotated panel W/H.</summary>
    public static OperationResult<Unit> ValidateReadback(IReadOnlyList<PrnJobMember> members, PrnPreset preset,
        double expectedPageHeightMm, double pageWidthMm, double pageHeightMm, IReadOnlyList<MainTopObjectReadback> objects,
        CancellationToken token = default) => ValidateInputReadback(members.Select(PrnLayoutInput.From).ToArray(), preset,
            expectedPageHeightMm, pageWidthMm, pageHeightMm, objects, token);

    public static OperationResult<Unit> ValidateInputReadback(IReadOnlyList<PrnLayoutInput> members, PrnPreset preset,
        double expectedPageHeightMm, double pageWidthMm, double pageHeightMm, IReadOnlyList<MainTopObjectReadback> objects,
        CancellationToken token = default)
    {
        if (pageHeightMm != expectedPageHeightMm)
            return Invalid("The read-back page height differs from the requested paper height.");
        var fields = objects.Select(p => (new PrnPlacement(p.ReviewId, p.CopyNumber, p.XMm, p.YMm,
            p.PanelWidthMm, p.PanelHeightMm, p.RotationDegrees), p.ExactX, p.ExactY));
        return Check(members, preset, pageWidthMm, pageHeightMm, fields, null, GeometrySource.Panel, token).Map(_ => Unit.Value);
    }

    private static OperationResult<double?> Check(IReadOnlyList<PrnLayoutInput> members, PrnPreset preset, double pageWidth,
        double pageHeight, IEnumerable<(PrnPlacement Placement, bool ExactX, bool ExactY)> placements,
        double? occupiedWidth, GeometrySource source, CancellationToken token)
    {
        if (members.Count == 0 || pageWidth != preset.WidthMm || !Positive(pageWidth) || !Positive(pageHeight) ||
            !double.IsFinite(preset.GapMm) || preset.GapMm < 0)
            return Invalid("Invalid PRN members, page dimensions or gap.");

        try
        {
            decimal width = Millimetres(pageWidth), height = Millimetres(pageHeight), gap = Math.Max(10, Millimetres(preset.GapMm));
            Dictionary<ReviewId, PrnLayoutInput> sources = [];
            long expectedCount = 0;
            foreach (var member in members)
            {
                token.ThrowIfCancellationRequested();
                if (member.Copies <= 0 || !Positive(member.WidthMm) || !Positive(member.HeightMm) ||
                    !sources.TryAdd(member.ReviewId, member))
                    return Invalid($"Invalid or duplicate approved member {member.ReviewId.Value}.");
                expectedCount += member.Copies;
            }

            HashSet<(ReviewId, int)> seen = [];
            List<Box> boxes = [];
            decimal rightmost = 0, bottommost = 0;
            foreach (var (p, exactX, exactY) in placements)
            {
                token.ThrowIfCancellationRequested();
                if (!sources.TryGetValue(p.ReviewId, out var member) || p.CopyNumber < 1 ||
                    p.CopyNumber > member.Copies || !seen.Add((p.ReviewId, p.CopyNumber)))
                    return Invalid($"Unexpected or duplicate TIFF copy {p.ReviewId.Value}/{p.CopyNumber}.");

                var measured = MeasureBox(p, member, source, exactX, exactY);
                if (measured.IsFailure) return measured.Failure;
                var box = measured.Value;
                if (box.X < 0 || box.Y < 0 || box.Right > width)
                    return Invalid($"Cannot establish that {member.FileName} copy {p.CopyNumber} is within the page.");
                boxes.Add(box);
                rightmost = Math.Max(rightmost, box.Right);
                bottommost = Math.Max(bottommost, box.Bottom);
            }

            if (seen.Count != expectedCount) return Invalid("The page is missing requested TIFF copies.");
            if (occupiedWidth.HasValue && occupiedWidth.Value != AsDouble(rightmost))
                return Invalid("Occupied width differs from the rightmost TIFF edge.");
            var required = WorkstationPageHeight(bottommost);
            if (height > MaxPanelHeight || required > MaxPanelHeight) return Overlength(height, required);
            if (bottommost > height || (source != GeometrySource.Plan && required > height))
                return Invalid(FormattableString.Invariant($"The paper is too short for the TIFF canvases (required paper height {required} mm)."));
            return CheckGaps(boxes, gap, width, members.All(m => m.IsExternalTiff), token);
        }
        catch (OverflowException)
        {
            return Invalid("PRN geometry exceeds the supported numeric range.");
        }
    }

    private static OperationResult<Box> MeasureBox(PrnPlacement p, PrnLayoutInput member, GeometrySource source,
        bool exactX, bool exactY)
    {
        bool panel = source == GeometrySource.Panel;
        if (p.RotationDegrees is not (0 or 90) || !Positive(p.WidthMm) || !Positive(p.HeightMm))
            return Invalid($"Invalid angle or canvas dimensions for {member.FileName} copy {p.CopyNumber}.");
        decimal w = Millimetres(member.WidthMm), h = Millimetres(member.HeightMm);
        bool rotated = p.RotationDegrees == 90;
        if (!panel && rotated) (w, h) = (h, w);
        if (!MatchesSize(Millimetres(p.WidthMm), w, panel) || !MatchesSize(Millimetres(p.HeightMm), h, panel))
            return Invalid($"Canvas dimensions differ from the approved TIFF for {member.FileName} copy {p.CopyNumber}.");

        decimal x = Millimetres(p.XMm), y = Millimetres(p.YMm);
        if (panel && rotated)
        {
            (w, h) = (h, w);
            y -= h;
        }
        if (source == GeometrySource.WorkstationPlan)
        {
            // The public layout stores double top-left positions. Reconstruct the exact decimal
            // top from its writable anchor so serialization cannot erode an exact vertical gap.
            decimal anchorOffset = rotated ? h : 0;
            decimal gridTop = decimal.Round(y + anchorOffset, 3) - anchorOffset;
            if (decimal.Round(x, 3) != x || AsDouble(gridTop) != p.YMm)
                return Invalid($"The position of {member.FileName} copy {p.CopyNumber} is off the workstation grid.");
            y = gridTop;
        }
        decimal dx = exactX ? 0 : PanelResolution, dy = exactY ? 0 : PanelResolution;
        return new Box(x - dx, y - dy, x + w + dx, y + h + dy, p);
    }

    private static bool MatchesSize(decimal observed, decimal approved, bool panelReadback) =>
        observed == approved || (panelReadback && Math.Abs(observed - approved) < PanelResolution);

    private sealed record Box(decimal X, decimal Y, decimal Right, decimal Bottom, PrnPlacement Placement);

    // Report the smallest reduced horizontal gap during the same sweep that validates the layout.
    private static OperationResult<double?> CheckGaps(List<Box> boxes, decimal gap, decimal page, bool external,
        CancellationToken token)
    {
        decimal minimum = gap;
        // Sweep along the longer spread of origins, so single rows and tall stacks both skip distant pairs.
        bool horizontal = boxes.Max(b => b.X) - boxes.Min(b => b.X) >= boxes.Max(b => b.Y) - boxes.Min(b => b.Y);
        boxes.Sort((a, b) => horizontal ? a.X.CompareTo(b.X) : a.Y.CompareTo(b.Y));
        for (int i = 0; i < boxes.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var a = boxes[i];
            for (int j = i + 1; j < boxes.Count; j++)
            {
                token.ThrowIfCancellationRequested();
                var b = boxes[j];
                if (horizontal ? b.X >= a.Right + gap : b.Y >= a.Bottom + gap) break;
                if (b.Y >= a.Bottom + gap || a.Y >= b.Bottom + gap) continue;
                var (left, right) = a.X <= b.X ? (a, b) : (b, a);
                decimal clearance = right.X - left.Right;
                if (HasHorizontalGap(clearance, gap, page - right.Right, external))
                {
                    minimum = Math.Min(minimum, clearance);
                    continue;
                }
                return Invalid($"TIFF copies {a.Placement.ReviewId.Value}/{a.Placement.CopyNumber} and " +
                    $"{b.Placement.ReviewId.Value}/{b.Placement.CopyNumber} require a gap of {gap} mm.");
            }
        }
        return OperationResult.Ok<double?>(minimum < gap ? AsDouble(minimum) : null);
    }

    private static OperationFailure Overlength(decimal pageHeight, decimal required) =>
        OperationFailure.Create(FailureCode.PreconditionNotMet,
            FormattableString.Invariant($"Paper height {pageHeight} mm, required canvas length {required} mm, workstation limit {MaxPanelHeight} mm."),
            context: new Dictionary<string, string>
            {
                ["requiredLengthMm"] = required.ToString(CultureInfo.InvariantCulture),
                ["maxLengthMm"] = MaxPanelHeight.ToString(CultureInfo.InvariantCulture)
            });

    private static OperationFailure Invalid(string detail) => OperationFailure.Create(FailureCode.PreconditionNotMet, detail);
}
