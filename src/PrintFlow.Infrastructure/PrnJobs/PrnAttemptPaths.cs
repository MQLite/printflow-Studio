using System.IO;
using PrintFlow.Workflow.Prn;

namespace PrintFlow.Infrastructure.Prn;

internal static class PrnAttemptPaths
{
    internal static string Folder(string jobRoot, Guid jobId, Guid attemptId) =>
        Path.Combine(jobRoot, jobId.ToString("N"), "layouts", attemptId.ToString("N"));

    internal static string Staging(string attemptFolder, Guid jobId) =>
        Path.Combine(attemptFolder, "staging", $"{jobId:N}-{Path.GetFileName(attemptFolder)}.prn");

    internal static string Input(string root, Guid jobId, PrnJobMember member)
    {
        if (jobId == Guid.Empty) throw new ArgumentException("A job ID is required.", nameof(jobId));
        return Path.Combine(root, jobId.ToString("N"), "inputs",
            $"{member.Key.SessionId.Value:N}-{member.Key.ArtifactId:N}-{member.ReviewId.Value:N}.tif");
    }
}
