using System.ComponentModel;
using System.IO;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using PrintFlow.Infrastructure.Delivery;
using PrintFlow.Workflow.Delivery;

namespace PrintFlow.Infrastructure.Prn;

/// <summary>Ownership evidence for files created before the immutable job can be committed.</summary>
internal sealed class ExternalPrnCaptureJournal : IDisposable
{
    internal const string Prefix = ".printflow-external-";
    internal const string Suffix = ".capture";
    private const string Format = "PrintFlow external TIFF capture 1 ";
    private readonly FileStream _stream;
    private readonly Guid _jobId;
    private readonly string _folder;
    private readonly List<SafeFileHandle> _rootHandles = [];
    private sealed record Entry(Guid ItemId, DeliveryFileIdentity Identity);

    internal ExternalPrnCaptureJournal(string root, Guid jobId, bool create)
    {
        _jobId = jobId;
        _folder = Path.Combine(root, jobId.ToString("N"), "inputs");
        string path = Path.Combine(root, $"{Prefix}{jobId:N}{Suffix}");
        try
        {
            WindowsDeliveryFileSystem.HoldChain(root, _rootHandles);
            _stream = new FileStream(WindowsDeliveryNative.OpenStage(path, create, exclusive: true), FileAccess.ReadWrite);
            if (create) Append(Format + jobId.ToString("N"));
        }
        catch
        {
            _stream?.Dispose();
            foreach (var handle in _rootHandles) handle.Dispose();
            throw;
        }
    }

    internal void Track(Guid id, SafeFileHandle file) =>
        Append(JsonSerializer.Serialize(new Entry(id, WindowsDeliveryNative.Identity(file))));

    private void Append(string line)
    {
        _stream.Write(Encoding.UTF8.GetBytes(line + "\n"));
        _stream.Flush(flushToDisk: true);
    }

    internal void Finish(bool committed)
    {
        _stream.Position = 0;
        byte[] expected = Encoding.UTF8.GetBytes(Format + _jobId.ToString("N") + "\n");
        byte[] actual = new byte[expected.Length];
        if (_stream.Length < expected.Length) return;
        _stream.ReadExactly(actual);
        if (!actual.AsSpan().SequenceEqual(expected)) return;
        using var reader = new StreamReader(_stream, Encoding.UTF8, leaveOpen: true);
        if (!committed && Directory.Exists(_folder))
        {
            List<SafeFileHandle> directories = [];
            try
            {
                WindowsDeliveryFileSystem.HoldChain(_folder, directories);
                while (reader.ReadLine() is { } line)
                {
                    Entry? entry;
                    try { entry = JsonSerializer.Deserialize<Entry>(line); }
                    catch (JsonException) { break; } // An interrupted append precedes the first data write.
                    if (entry is null) break;
                    string path = Path.Combine(_folder, $"{entry.ItemId:N}.tif");
                    try
                    {
                        using var file = WindowsDeliveryNative.OpenFinal(path, false, forRename: true, exclusive: true);
                        if (WindowsDeliveryNative.Identity(file, out uint links) == entry.Identity && links == 1 &&
                            path.Equals(WindowsDeliveryNative.ResolvedPath(file), StringComparison.OrdinalIgnoreCase))
                            WindowsDeliveryNative.DeleteHeldFile(file);
                    }
                    catch (Win32Exception ex) when (ex.NativeErrorCode is 2 or 3) { }
                }
            }
            finally { foreach (var handle in directories) handle.Dispose(); }
        }
        WindowsDeliveryNative.DeleteHeldFile(_stream.SafeFileHandle);
    }

    public void Dispose()
    {
        _stream.Dispose();
        foreach (var handle in _rootHandles) handle.Dispose();
    }
}
