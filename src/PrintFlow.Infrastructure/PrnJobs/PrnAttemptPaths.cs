using System.IO;
using PrintFlow.Workflow.Prn;

namespace PrintFlow.Infrastructure.Prn;

internal static class PrnAttemptPaths
{
    internal static string Folder(string jobRoot, Guid jobId, Guid attemptId) =>
        Path.Combine(jobRoot, jobId.ToString("N"), "layouts", attemptId.ToString("N"));

    // Only recovery and cleanup of previously submitted jobs use these staging names.
    internal static string LegacyPartial(string targetPath, Guid attemptId) =>
        Path.Combine(Path.GetDirectoryName(targetPath)!, $"PF-{attemptId:N}.partial.prn");

    internal static string RipMarker(string attemptFolder) => Path.Combine(attemptFolder, "rip-started");

    // Previously submitted jobs can still have pending publication or cleanup here.
    internal static string LegacyStaging(string attemptFolder, Guid jobId) =>
        Path.Combine(attemptFolder, "staging", $"{jobId:N}-{Path.GetFileName(attemptFolder)}.prn");

    internal static string Input(string root, Guid jobId, PrnJobMember member)
    {
        if (jobId == Guid.Empty) throw new ArgumentException("A job ID is required.", nameof(jobId));
        return Path.Combine(root, jobId.ToString("N"), "inputs",
            $"{member.Key.SessionId.Value:N}-{member.Key.ArtifactId:N}-{member.ReviewId.Value:N}.tif");
    }
}
