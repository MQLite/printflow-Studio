using System.IO;
using Microsoft.Win32.SafeHandles;
using PrintFlow.Infrastructure.Delivery;
using PrintFlow.Workflow.Delivery;
using PrintFlow.Workflow.Prn;

namespace PrintFlow.Infrastructure.Prn;

public sealed class PrnExportFolder(IReadOnlyList<string> protectedRoots) : IPrnExportFolder
{
    public DeliveryFileResult<string> Check(string folder) =>
        new WindowsDeliveryFileSystem().CheckFolder(folder, protectedRoots, CheckWritable);

    private static DeliveryFileResult<string> CheckWritable(string path, SafeFileHandle _)
    {
        // Keep the checked directory chain held until Windows has removed our unique probe.
        try
        {
            using var probe = new FileStream(Path.Combine(path, $".printflow-{Guid.NewGuid():N}.tmp"),
                FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            probe.WriteByte(0);
            probe.Flush(true);
            return DeliveryFileResult<string>.Ok(path);
        }
        catch (IOException ex) { return DeliveryFileResult<string>.Fail(DeliveryCode.DestinationNotWritable, ex.Message); }
    }
}
