using PrintFlow.Workflow.Delivery;

namespace PrintFlow.Workflow.Prn;

public enum PrnGenerationMethod { Maintop, OpenSource }

public sealed record PrnDeviceProfile(string Name, bool OpenSourceVerified)
{
    public static PrnDeviceProfile Workstation { get; } = new("HS 3200 DTF", false);
}

public interface IPrnExportFolder
{
    DeliveryFileResult<string> Check(string folder);
}
