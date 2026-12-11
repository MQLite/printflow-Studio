using System.IO;
using PrintFlow.Workflow.Ports;

namespace PrintFlow.App.Navigation;

internal static class PrnDestination
{
    internal static string DefaultFileName(Guid request) => $"PRN-{request:N}.prn";

    internal static bool IsValid(string target) =>
        Path.IsPathFullyQualified(target) &&
        string.Equals(Path.GetExtension(target), ".prn", StringComparison.OrdinalIgnoreCase);

    internal static string? Pick(IDeliveryFolderPicker picker, string title, string target, Guid request)
    {
        bool valid = IsValid(target);
        var folder = picker.PickFolder(title, valid ? Path.GetDirectoryName(target) : null);
        return folder is null ? null : Path.Combine(folder, valid ? Path.GetFileName(target) : DefaultFileName(request));
    }

    internal static bool Open(ICorrectionFolderShell shell, string file) =>
        Path.GetDirectoryName(file) is { } folder && shell.Open(folder, Path.GetFileName(file), null).Dispatched;
}
