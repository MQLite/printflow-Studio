namespace PrintFlow.Domain.Outputs;

[Flags]
public enum ArtworkCorners
{
    None = 0,
    TopLeft = 1,
    TopRight = 2,
    BottomLeft = 4,
    BottomRight = 8,
    All = TopLeft | TopRight | BottomLeft | BottomRight,
}

/// <summary>Phase one applies to the full visible artwork bounds in the approved raster.</summary>
public sealed record ArtworkCornerSettings(bool Enabled, double RadiusMm, ArtworkCorners Corners)
{
    public string Scope => "WholeVisibleArtwork";
    public static ArtworkCornerSettings Default { get; } = new(false, 10, ArtworkCorners.All);
    public bool IsValid => double.IsFinite(RadiusMm) && RadiusMm >= 0 && (Corners & ~ArtworkCorners.All) == 0;
    public bool Applies => Enabled && RadiusMm > 0 && Corners != ArtworkCorners.None;

    public double RadiusPixels(int ppi) => RadiusMm * ppi / 25.4;

    public static double MaximumRadiusMm(int shortEdgePixels)
    {
        double exactEdge = PrintDimensions.MillimetresFromPixels(shortEdgePixels);
        double nominalEdge = Math.Round(exactEdge, 1, MidpointRounding.AwayFromZero);
        // Honor a nominal millimetre measurement when it projects to this same pixel edge.
        return (PrintDimensions.PixelsFromMillimetres(nominalEdge) == shortEdgePixels
            ? Math.Max(exactEdge, nominalEdge) : exactEdge) / 2;
    }
}

public sealed record ArtworkCornerDecision(Guid SourceRevision, string SourceSha256, ArtworkCornerSettings Settings)
{
    public static ArtworkCornerDecision For(PhotoshopPreparation source, ArtworkCornerSettings settings) =>
        new(source.SourceRevisionId.Value, source.SourceSha256.Value, settings);

    public bool Covers(PhotoshopPreparation source) =>
        SourceRevision == source.SourceRevisionId.Value && SourceSha256 == source.SourceSha256.Value;
}
