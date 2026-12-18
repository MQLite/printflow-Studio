using PrintFlow.Domain.Outputs;

namespace PrintFlow.Workflow.Prn;

public readonly record struct ExternalTiffCanvas(uint PixelWidth, uint PixelHeight)
{
    // A nominal size is equivalent only if both edges resolve to the original 300 PPI pixel grid.
    public bool Matches(double? widthMm, double? heightMm) =>
        MatchesEdge(widthMm, PixelWidth) && MatchesEdge(heightMm, PixelHeight);

    private static bool MatchesEdge(double? mm, uint pixels) =>
        pixels is > 0 and <= int.MaxValue && mm is > 0 && double.IsFinite(mm.Value) &&
        PrintDimensions.PixelsFromMillimetres(mm.Value) == pixels;
}

public sealed record ExternalTiffItem(Guid Id, string SourcePath, string Sha256, int Copies,
    double? WidthMm, double? HeightMm, bool Confirmed)
{
    public ExternalTiffCanvas? Canvas { get; init; }
    public bool LinksOriginal { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public string FileName => System.IO.Path.GetFileName(SourcePath);
}

public enum TiffRotation { Automatic, Original, QuarterTurn }

public sealed record ExternalTiffLayout(IReadOnlyList<ExternalTiffItem> Inputs, PrnPreset Preset,
    TiffRotation Rotation, PrnLayout Layout);

public sealed record TiffImportFailure(string SourcePath, string Detail, int? PageCount = null);

public interface IExternalTiffDraft
{
    IReadOnlyList<ExternalTiffItem> Read();
    IReadOnlyList<TiffImportFailure> Import(IReadOnlyList<string> paths);
    void Confirm(Guid id, int copies, double widthMm, double heightMm);
    void Remove(Guid id);
    string InputPath(ExternalTiffItem item);
    Task<ReadOnlyMemory<byte>> ReadThumbnailAsync(ExternalTiffItem item);
    bool MatchesInputs(IReadOnlyList<ExternalTiffItem> expected);
}
