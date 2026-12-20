using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using PrintFlow.Domain.Files;
using PrintFlow.Infrastructure.Workspace;
using PrintFlow.Infrastructure.Delivery;
using PrintFlow.Infrastructure.Automation;
using PrintFlow.Workflow.Prn;

namespace PrintFlow.Infrastructure.Prn;

internal interface IMaintopFileWindow
{
    MaintopPrintSettings ReadSettings(MaintopLayoutEvidence page);
    void SelectFile(string path);
    void ConfirmFile(string path);
    MaintopRipReadback WaitForRip(string documentName);
    string VerifyReturn(string path);
}

internal static class MaintopFileRip
{
    internal static readonly MaintopPrintSettings Reference = new(PrnDeviceProfile.Workstation.Name, "LPT1:", PrnDeviceProfile.WorkstationDriverProfile,
        "V720x2400_DTF_8pass", "W1 spot", true, 100, 1);

    internal static PrnExportEvidence Export(IMaintopFileWindow window, MaintopLayoutEvidence page, PrnPreset preset,
        string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        DesktopOperationProgress.Step("RipSettings");
        var actual = window.ReadSettings(page);
        if (actual != Reference || (preset.DriverProfile is not null && preset.DriverProfile != actual.Resolution))
            throw new InvalidDataException($"MainTop settings differ from the approved reference: {actual}.");

        string folder = Path.GetDirectoryName(page.DocumentPath)!;
        RefuseExisting(path);
        DesktopOperationProgress.Step("RipFile");
        window.SelectFile(path);
        RefuseExisting(path);
        token.ThrowIfCancellationRequested();
        DesktopOperationProgress.Step("RipConfirm");
        // A driver can create its output after an interruption. Record dispatch before clicking Save.
        using (var marker = new FileStream(PrnAttemptPaths.RipMarker(folder), FileMode.CreateNew, FileAccess.Write))
            marker.Flush(flushToDisk: true);
        window.ConfirmFile(path);
        string documentName = Path.GetFileName(page.DocumentPath);
        DesktopOperationProgress.Step("WaitRip");
        var rip = window.WaitForRip(documentName);
        if (rip.DocumentName != documentName || rip.Page != 1 || rip.ReturnedAt == default ||
            !MaintopDocumentWindow.ObserveRip(documentName, rip.DocumentName, "1", rip.LastProgress))
            throw new InvalidDataException("The completed RIP belongs to a different document or page.");
        token.ThrowIfCancellationRequested();
        ReparsePointGuard.RefuseAncestry(path);
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
        // Preserve the stable return separately. Only rip.json, with the verified file
        // identity, digest and raster, is admissible for publication recovery.
        using (var receipt = new FileStream(Path.Combine(folder, "rip-return.json"), FileMode.CreateNew, FileAccess.Write))
        {
            JsonSerializer.Serialize(receipt, new { page.JobId, page.DocumentPath, StagingPath = path, Return = rip });
            receipt.Flush(flushToDisk: true);
        }
        DesktopOperationProgress.Step("VerifyPrn");
        var raster = VerifyRaster(file, page);
        file.Position = 0;
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[128 * 1024];
        int read;
        while ((read = file.Read(buffer)) > 0)
        {
            token.ThrowIfCancellationRequested();
            digest.AppendData(buffer, 0, read);
        }
        var staged = new PrnOutputFile(path, file.Length, Sha256.FromBytes(digest.GetHashAndReset()));
        var identity = WindowsDeliveryNative.Identity(file.SafeFileHandle, out uint links);
        if (links != 1) throw new InvalidDataException("The completed RIP file has another name.");
        rip = rip with { Diagnostics = window.VerifyReturn(path) };
        var evidence = new PrnExportEvidence(page, preset, actual, "FILE", rip,
            raster, staged, identity);
        token.ThrowIfCancellationRequested();
        using var report = new FileStream(Path.Combine(folder, "rip.json"), FileMode.CreateNew, FileAccess.Write);
        JsonSerializer.Serialize(report, evidence);
        report.Flush(flushToDisk: true);
        return evidence;
    }

    private static void RefuseExisting(string path)
    {
        ReparsePointGuard.RefuseAncestry(path);
        if (File.Exists(path) || Directory.Exists(path)) throw new IOException($"Staging target exists: {path}");
    }

    // This fixed driver writes a 48-byte little-endian header, 2 bits per column,
    // DWORD-aligned plane rows and five planes. Cancellation can leave a complete header.
    internal static MaintopRaster VerifyRaster(Stream file, MaintopLayoutEvidence page)
    {
        using var reader = new BinaryReader(file, System.Text.Encoding.UTF8, leaveOpen: true);
        int[] h = Enumerable.Range(0, 12).Select(_ => reader.ReadInt32()).ToArray();
        int columns = (int)((decimal)page.PageWidthMm * 720 / 25.4m);
        int rows = (int)((decimal)page.PageHeightMm * 2400 / 25.4m);
        int stride = ((columns + 15) / 16) * 4;
        if (columns <= 0 || rows <= 0 || h[0] != 0x74667966 || h[1] != 720 || h[2] != 2400 ||
            h[3] != stride || h[4] != rows || h[5] != columns ||
            Math.Abs(BitConverter.Int32BitsToSingle(h[6]) - columns * 0.0254 / 720) > 0.000001 ||
            !float.IsFinite(BitConverter.Int32BitsToSingle(h[6])) ||
            h[7] != 5 || h[8] != 2 || h[9] != 8 || h[10] != 1 || h[11] != 0 ||
            file.Length != 48 + (long)stride * rows * 5)
            throw new InvalidDataException($"Incomplete or mismatched PRN raster. Expected {columns} x {rows}, found {h[5]} x {h[4]}, {file.Length} bytes.");
        return new(columns, rows, stride, 5);
    }
}
