using System.IO;

namespace PrintFlow.Infrastructure.Prn;

internal static class PrnAttemptPaths
{
    internal static string Folder(string jobRoot, Guid jobId, Guid attemptId) =>
        Path.Combine(jobRoot, jobId.ToString("N"), "layouts", attemptId.ToString("N"));

    internal static string Staging(string attemptFolder, Guid jobId) =>
        Path.Combine(attemptFolder, "staging", $"{jobId:N}-{Path.GetFileName(attemptFolder)}.prn");
}
