namespace PrintFlow.Workflow.Prn;

public sealed record ExternalTiffItem(Guid Id, string SourcePath, string Sha256, int Copies,
    double? WidthMm, double? HeightMm, bool Confirmed)
{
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
    string InputPath(Guid id);
    Task<ReadOnlyMemory<byte>> ReadThumbnailAsync(Guid id);
    bool MatchesInputs(IReadOnlyList<ExternalTiffItem> expected);
}
