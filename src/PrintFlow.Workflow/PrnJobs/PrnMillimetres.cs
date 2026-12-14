using System.Globalization;
using PrintFlow.Domain.Outputs;

namespace PrintFlow.Workflow.Prn;

internal static class PrnMillimetres
{
    internal static bool Positive(double value) => double.IsFinite(value) && value > 0;

    // Preserve the round-trip job values. A direct cast drops significant digits near exact fits.
    internal static decimal Millimetres(double value)
    {
        if (!double.IsFinite(value)) throw new OverflowException();
        decimal mm = decimal.Parse(value.ToString("R", CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture);
        if (AsDouble(mm) != value) throw new OverflowException();
        return mm;
    }

    internal static double AsDouble(decimal value) =>
        double.Parse(value.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);

    // SCRUM-11286 used 0.001 mm written positions and four-decimal panel readouts.
    internal static decimal NextCoordinate(decimal mm, bool workstation) =>
        workstation ? decimal.Ceiling(mm * 1000) / 1000 : mm;

    // Allow one excess pixel per neighbouring TIFF, only when the right canvas
    // cannot move another 0.001 mm without crossing the paper edge.
    private static readonly decimal EdgeAllowance = Millimetres(PrintDimensions.MillimetresFromPixels(2));

    internal static bool HasHorizontalGap(decimal clearance, decimal gap, decimal remainingPaper, bool external) =>
        clearance >= gap || (external && remainingPaper is >= 0 and < 0.001m && clearance >= gap - EdgeAllowance);

    // A rotated object's writable Y is its bottom edge. Snap the anchor, then recover
    // the actual top before testing any gap or comparing candidate sheet heights.
    internal static decimal PlaceTop(decimal minTop, decimal height, int angle, bool workstation) =>
        workstation && angle == 90 ? NextCoordinate(minTop + height, true) - height : NextCoordinate(minTop, workstation);

    // HS 3200 DTF at 2400 vertical dpi truncates partial raster rows. Round the
    // required whole-row length up again to a representable paper-height field.
    internal static decimal WorkstationPageHeight(decimal bottom) =>
        decimal.Ceiling(decimal.Ceiling(bottom * 2400 / 25.4m) * 25.4m * 10000 / 2400) / 10000;

    internal const decimal MaxPanelHeight = 134217.7279m;
}
