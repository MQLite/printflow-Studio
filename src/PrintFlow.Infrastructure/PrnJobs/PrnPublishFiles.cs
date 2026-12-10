using System.IO;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using PrintFlow.Domain.Files;
using PrintFlow.Infrastructure.Delivery;
using PrintFlow.Infrastructure.Sqlite;
using PrintFlow.Infrastructure.Workspace;
using PrintFlow.Workflow.Delivery;
using PrintFlow.Workflow.Prn;

namespace PrintFlow.Infrastructure.Prn;

/// <summary>Keep both directory chains and the exact raster locked until the outcome is durable.</summary>
internal sealed class PrnPublishFiles : IDisposable
{
    private readonly List<SafeFileHandle> directories = [];
    private readonly SafeFileHandle targetDirectory;
    private readonly string target;
    private FileStream? file;

    internal static string CheckTarget(string path, IReadOnlyList<string> protectedRoots, string? jobFolder = null)
    {
        if (!Path.IsPathFullyQualified(path) || !string.Equals(Path.GetExtension(path), ".prn", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Choose an absolute local .prn destination.");
        string leaf = Path.GetFileName(path);
        string stem = Path.GetFileNameWithoutExtension(leaf);
        // Use the existing Windows device-name and ordinary-leaf rules, substituting only the extension.
        if (string.IsNullOrWhiteSpace(stem) || !new WindowsDeliveryFileSystem().ValidateLeaf(stem + ".tif", ArtifactKind.ApprovedPrintTiff).IsSuccess)
            throw new InvalidDataException("Invalid PRN file name.");
        var checkedFolder = new WindowsDeliveryFileSystem().CheckFolder(Path.GetDirectoryName(path)!, protectedRoots);
        if (!checkedFolder.IsSuccess) throw new IOException(checkedFolder.Detail);
        if (jobFolder is not null)
        {
            using var source = WindowsDeliveryNative.OpenDirectory(jobFolder);
            using var dest = WindowsDeliveryNative.OpenDirectory(checkedFolder.Value!);
            RequireSameVolume(source, dest);
        }
        return Path.Combine(checkedFolder.Value!, leaf);
    }

    internal PrnPublishFiles(PrnPublication p, IReadOnlyList<string> protectedRoots)
    {
        try
        {
            target = p.TargetPath;
            targetDirectory = WindowsDeliveryFileSystem.HoldChain(Path.GetDirectoryName(target)!, directories);
            string resolved = CheckTarget(target, protectedRoots);
            if (!string.Equals(resolved, target, StringComparison.OrdinalIgnoreCase))
                throw new IOException("The selected destination changed.");
            ReparsePointGuard.RefuseAncestry(p.StagingPath);
        }
        catch { Dispose(); throw; }
    }

    private static void RequireSameVolume(SafeFileHandle source, SafeFileHandle destination)
    {
        if (WindowsDeliveryNative.Identity(source).VolumeId != WindowsDeliveryNative.Identity(destination).VolumeId)
            throw new IOException("PRN publication requires staging and delivery on the same volume.");
    }

    internal static bool Present(string path)
    {
        try { _ = File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    internal DeliveryFileIdentity Open(string path, bool stage)
    {
        if (stage)
            RequireSameVolume(WindowsDeliveryFileSystem.HoldChain(Path.GetDirectoryName(path)!, directories), targetDirectory);
        var handle = stage ? WindowsDeliveryNative.OpenStage(path, create: false, exclusive: true)
            : WindowsDeliveryNative.OpenFinal(path, false, exclusive: true);
        file = new FileStream(handle, FileAccess.Read);
        var identity = WindowsDeliveryNative.Identity(handle, out uint links);
        if (links != 1 || file.Length == 0)
            throw new InvalidDataException("PRN must be a nonempty ordinary file with one name.");
        return identity;
    }

    internal async Task VerifyAsync(PrnOutputFile expected, CancellationToken token)
    {
        file!.Position = 0;
        if (file.Length != expected.ByteLength ||
            Sha256.FromBytes(await SHA256.HashDataAsync(file, token)) != expected.Sha256)
            throw new InvalidDataException("PRN length or SHA-256 differs from the completed RIP.");
    }

    internal void Move(string stagingPath, DeliveryFileIdentity expectedIdentity)
    {
        WindowsDeliveryFileSystem.PublishHeldPrn(file!.SafeFileHandle, expectedIdentity, stagingPath, targetDirectory, target);
    }

    internal void VerifyFinalName()
    {
        if (!string.Equals(WindowsDeliveryNative.ResolvedPath(file!.SafeFileHandle), target, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Cannot verify the published file name.");
    }

    public void Dispose()
    {
        file?.Dispose();
        foreach (var handle in directories) handle.Dispose();
    }
}
