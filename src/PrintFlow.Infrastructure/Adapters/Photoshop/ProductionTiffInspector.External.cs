using System.IO;
using System.Text;
using PrintFlow.Workflow.Prn;

namespace PrintFlow.Infrastructure.Adapters.Photoshop;

internal sealed partial class ProductionTiffInspector
{
    // A read-only probe returns false if the caller needs a private file for 300 PPI metadata.
    internal static bool TryPrepareExternalResolution(Stream copy, double widthMm, double heightMm,
        ExternalTiffCanvas? expectedCanvas, bool prepareCopy)
    {
        using var reader = new BinaryReader(copy, Encoding.ASCII, leaveOpen: true);
        try
        {
            var directories = ReadDirectories(reader, out bool littleEndian);
            if (!littleEndian || directories.Count != 1 || directories[0].ContainsKey(330))
                throw new InvalidDataException("Choose a single-page little-endian production TIFF.");
            var tags = directories[0];
            uint width = ScalarUnsigned(reader, tags, 256, true), height = ScalarUnsigned(reader, tags, 257, true);
            if (ScalarUnsigned(reader, tags, 262, true) != 5 || ScalarUnsigned(reader, tags, 277, true) != 5)
                throw new InvalidDataException("This device requires a CMYK TIFF with a W1 spot channel.");
            var canvas = new ExternalTiffCanvas(width, height);
            if (expectedCanvas is { } expected && canvas != expected)
                throw new InvalidDataException("The TIFF pixel dimensions differ from the preview.");
            if (!canvas.Matches(widthMm, heightMm))
                throw new InvalidDataException("The confirmed dimensions must match the full TIFF canvas at 300 PPI.");
            if (tags.TryGetValue(282, out var x) && tags.TryGetValue(283, out var y) && tags.ContainsKey(296) &&
                ScalarUnsigned(reader, tags, 296, true) == 2 && Rational(reader, x, true) == 300 && Rational(reader, y, true) == 300)
                return true;
            if (!prepareCopy) return false;

            // Append a directory only on the private copy, preserving every referenced offset.
            tags.Remove(282);
            tags.Remove(283);
            tags.Remove(296);
            if (copy.Length + 12L * (tags.Count + 3) + 16 > uint.MaxValue)
                throw new InvalidDataException("The prepared file would exceed the classic TIFF size limit.");
            copy.Position = copy.Length;
            using var writer = new BinaryWriter(copy, Encoding.ASCII, leaveOpen: true);
            if (copy.Position % 2 != 0) writer.Write((byte)0);
            uint rational = checked((uint)copy.Position);
            writer.Write(300u);
            writer.Write(1u);
            uint directory = checked((uint)copy.Position);
            tags.Add(282, new(282, TypeRational, 1, BitConverter.GetBytes(rational), true));
            tags.Add(283, new(283, TypeRational, 1, BitConverter.GetBytes(rational), true));
            tags.Add(296, new(296, TypeShort, 1, [2, 0, 0, 0], true));
            writer.Write(checked((ushort)tags.Count));
            foreach (var entry in tags.Values.OrderBy(t => t.Tag))
            {
                writer.Write(entry.Tag);
                writer.Write(entry.Type);
                writer.Write(entry.Count);
                writer.Write(entry.ValueField);
            }
            writer.Write(0u);
            copy.Position = 4;
            writer.Write(directory);
            return true;
        }
        catch (TiffValidationException ex) { throw new InvalidDataException(ex.Message, ex); }
    }
}
