namespace PrintFlow.Domain.Files;

/// <summary>Meitu exposes only a basename, so the Working copy carries its unique attempt ID.</summary>
public static class MeituWorkingCopyName
{
    public static string For(Guid attempt, string sourceName) =>
        $"PF-Meitu-{attempt:D}{Path.GetExtension(SupportedInputFormats.JpegCompatibleName(sourceName))}";

    public static bool IdentifiesAttempt(WorkspaceFileRef copy)
    {
        string[] parts = copy.RelativePath.Split('/');
        return copy.Area == WorkspaceArea.Working && parts.Length == 5 &&
               parts[0] == "Sessions" && parts[1].Length > 0 && parts[2] == "Working" &&
               Guid.TryParseExact(parts[3], "D", out Guid attempt) && attempt != Guid.Empty &&
               Path.GetExtension(copy.FileName).Length > 1 &&
               string.Equals(copy.FileName, For(attempt, copy.FileName), StringComparison.OrdinalIgnoreCase);
    }
}
