using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using PrintFlow.Infrastructure.Adapters.Photoshop;
using PrintFlow.Infrastructure.Imaging;
using PrintFlow.Infrastructure.Workspace;
using PrintFlow.Workflow.Prn;

namespace PrintFlow.Infrastructure.Prn;

public sealed class FileExternalTiffDraft(string directory) : IExternalTiffDraft
{
    private readonly string _root = Path.GetFullPath(directory);
    private string Manifest => Path.Combine(_root, "draft.json");
    public string InputPath(Guid id) => Path.Combine(_root, $"{id:N}.tif");

    public async Task<ReadOnlyMemory<byte>> ReadThumbnailAsync(Guid id)
    {
        var result = await WicImagePreviewDecoder.DecodeAbsoluteAsync(InputPath(id),
            WicImagePreviewDecoder.ThumbnailSize, default).ConfigureAwait(false);
        return result.IsSuccess ? result.Value.Payload : ReadOnlyMemory<byte>.Empty;
    }

    // The lock covers the manifest and its owned files, including recovery after interruption.
    private FileStream OpenLock()
    {
        ReparsePointGuard.RefuseAncestry(_root);
        Directory.CreateDirectory(_root);
        string path = Path.Combine(_root, "draft.lock");
        ReparsePointGuard.RefuseAncestry(path);
        var journal = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            if (journal.Length == 16)
            {
                Span<byte> bytes = stackalloc byte[16];
                journal.ReadExactly(bytes);
                var id = new Guid(bytes);
                if (Load().All(item => item.Id != id)) File.Delete(InputPath(id));
            }
            if (journal.Length != 0) journal.SetLength(0);
            return journal;
        }
        catch { journal.Dispose(); throw; }
    }

    // Record the one owned file that may outlive an interrupted manifest update.
    // Recovery must never sweep a directory for TIFFs that merely look like ours.
    private static void Track(FileStream journal, Guid id)
    {
        journal.SetLength(0);
        journal.Write(id.ToByteArray());
        journal.Flush(flushToDisk: true);
    }

    public IReadOnlyList<ExternalTiffItem> Read()
    {
        using var held = OpenLock();
        return Load();
    }

    public bool MatchesInputs(IReadOnlyList<ExternalTiffItem> expected)
    {
        using var held = OpenLock();
        if (!Load().SequenceEqual(expected)) return false;
        foreach (var item in expected)
        {
            string path = InputPath(item.Id);
            ReparsePointGuard.RefuseAncestry(path);
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (!string.Equals(Convert.ToHexString(SHA256.HashData(input)), item.Sha256, StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    private List<ExternalTiffItem> Load()
    {
        try
        {
            using var stream = File.OpenRead(Manifest);
            var items = JsonSerializer.Deserialize<List<ExternalTiffItem>>(stream)
                ?? throw new InvalidDataException("Invalid TIFF draft.");
            // Older manifests contain only the entered millimetres. Recover the pixel grid
            // from the owned copy so an existing draft can be previewed without reimporting.
            for (int i = 0; i < items.Count; i++)
            {
                if (items[i].Canvas is not null) continue;
                string path = InputPath(items[i].Id);
                try
                {
                    ReparsePointGuard.RefuseAncestry(path);
                    using var input = File.OpenRead(path);
                    items[i] = items[i] with { Canvas = ProductionTiffInspector.ReadExternalDimensions(input).Canvas };
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or OverflowException)
                {
                    // Keep missing or damaged rows removable. Submission still verifies the copy and its hash.
                }
            }
            return items;
        }
        catch (FileNotFoundException) { return []; }
    }

    private void Save(List<ExternalTiffItem> items)
    {
        string next = Manifest + ".new";
        ReparsePointGuard.RefuseAncestry(next);
        File.Delete(next);
        using (var stream = new FileStream(next, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, items);
            stream.Flush(flushToDisk: true);
        }
        File.Move(next, Manifest, overwrite: true);
    }

    public IReadOnlyList<TiffImportFailure> Import(IReadOnlyList<string> paths)
    {
        using var held = OpenLock();
        var items = Load();
        List<TiffImportFailure> failures = [];
        foreach (string path in paths)
        {
            try { Append(path, items, held); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
                or ArgumentException or NotSupportedException or OverflowException)
            {
                failures.Add(new(path, ex.Message, (ex as MultipageTiffException)?.PageCount));
            }
        }
        return failures;
    }

    private void Append(string path, List<ExternalTiffItem> items, FileStream journal)
    {
        Guid id = Guid.NewGuid();
        string source = Path.GetFullPath(path);
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
        string dest = InputPath(id);
        if (File.Exists(dest)) throw new IOException("The draft input identifier is already in use.");
        Track(journal, id);
        using var copy = new FileStream(dest, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        int previousCount = items.Count;
        try
        {
            input.CopyTo(copy);
            copy.Flush(flushToDisk: true);
            copy.Position = 0;
            var (width, height, canvas) = ProductionTiffInspector.ReadExternalDimensions(copy);
            copy.Position = 0;
            string hash = Convert.ToHexString(SHA256.HashData(copy));
            items.Add(new(id, source, hash, 1, width, height, false) { Canvas = canvas });
            Save(items);
        }
        catch
        {
            if (items.Count > previousCount) items.RemoveAt(previousCount);
            copy.Dispose();
            File.Delete(dest);
            throw;
        }
    }

    public void Confirm(Guid id, int copies, double widthMm, double heightMm)
    {
        if (copies < 1 || !double.IsFinite(widthMm) || widthMm <= 0 || !double.IsFinite(heightMm) || heightMm <= 0)
            throw new ArgumentOutOfRangeException(nameof(copies), "Positive quantity and physical dimensions are required.");
        using var held = OpenLock();
        var items = Load();
        int index = items.FindIndex(x => x.Id == id);
        if (index < 0) throw new InvalidOperationException("The TIFF is no longer in the draft.");
        items[index] = items[index] with { Copies = copies, WidthMm = widthMm, HeightMm = heightMm, Confirmed = true };
        Save(items);
    }

    public void Remove(Guid id)
    {
        using var held = OpenLock();
        var items = Load();
        if (items.RemoveAll(x => x.Id == id) == 0) return;
        Track(held, id);
        Save(items);
        File.Delete(InputPath(id));
        held.SetLength(0);
    }
}
