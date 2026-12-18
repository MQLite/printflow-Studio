using System.IO;
using System.Text;
using PrintFlow.Domain.Results;
using PrintFlow.Workflow.Prn;

namespace PrintFlow.Infrastructure.Prn;

internal sealed record MaintopSavedObject(string Path, double X, double Y, double Width, double Height, int Angle);
internal sealed record MaintopSavedPage(double Width, double Height, IReadOnlyList<MaintopSavedObject> Objects);

internal static class MaintopLayoutReadback
{
    private static Encoding PathEncoding()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(0, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
    }

    internal static bool CanStorePath(string path)
    {
        var encoding = PathEncoding();
        try
        {
            byte[] encoded = encoding.GetBytes(path);
            return encoded.Length <= 32767 && encoding.GetString(encoded) == path;
        }
        catch (EncoderFallbackException) { return false; }
    }

    // MainTop 6.1.42.2506 writes coordinates as signed integers in 0.0001 mm. The
    // independent document measurement resolves uncertainty at the origin and exact gaps.
    // Only the single-page, linked full-canvas TIFF record shapes observed on this workstation
    // are accepted. Read the file MainTop saved, never reconstruct a document from a template.
    internal static MaintopSavedPage Read(string path)
    {
        using var reader = new BinaryReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read));
        var stream = reader.BaseStream;
        Require(reader.ReadUInt32() == 0x33465054, "Unexpected MainTop document format.");
        stream.Position = 28;
        int sections = reader.ReadInt32();
        Require(sections is > 0 and <= 128, "Invalid MainTop section count.");
        Dictionary<int, (int Start, int Size)> directory = [];
        for (int i = 0; i < sections; i++)
        {
            int kind = reader.ReadInt32(), start = reader.ReadInt32(), size = reader.ReadInt32();
            if (kind is 3 or 6)
                Require(start >= 32 + sections * 12 && size > 0 && (long)start + size <= stream.Length &&
                    directory.TryAdd(kind, (start, size)), "Invalid paper or object table.");
        }
        Require(directory.ContainsKey(3) && directory.ContainsKey(6), "Missing paper or object table.");
        var paper = directory[3];
        Require(paper.Size >= 8, "Missing paper dimensions.");
        stream.Position = paper.Start;
        double width = reader.ReadInt32() / 10000d, height = reader.ReadInt32() / 10000d;
        var table = directory[6];
        long end = (long)table.Start + table.Size;
        stream.Position = table.Start;
        Require(table.Size >= 24 && reader.ReadInt32() == 1 && reader.ReadInt64() == 0,
            "Expected a single MainTop page.");
        int count = reader.ReadInt32();
        Require(count >= 0 && count <= (table.Size - 24) / 105 && reader.ReadInt32() is 0 or 1,
            "Invalid MainTop object count.");
        var encoding = PathEncoding();
        List<MaintopSavedObject> objects = [];
        for (int i = 0; i < count; i++)
        {
            long start = stream.Position;
            Require(start + 104 <= end && reader.ReadInt32() == 1, "Unsupported MainTop object.");
            int flags = reader.ReadInt32();
            Require(reader.ReadInt32() == 0, "Unexpected object transform.");
            int rotation = reader.ReadInt32();
            Require((flags, rotation) is (0x30000 or 0x30001, 0) or (0x30400 or 0x30401, 900000),
                "Unsupported object orientation.");
            Require(reader.ReadInt32() == 0, "The TIFF has a skew transform.");
            int x = reader.ReadInt32(), y = reader.ReadInt32();
            long w = (long)reader.ReadInt32() - x, h = (long)reader.ReadInt32() - y;
            Require(reader.ReadInt64() == 0 && reader.ReadInt64() == 0, "Unexpected object offsets.");
            const int one = 1 << 24;
            var matrix = (reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32());
            Require(matrix == (rotation == 0 ? (one, 0, 0, one) : (0, one, -one, 0)),
                "Unexpected TIFF rotation, scaling or mirror matrix.");
            Require(reader.ReadInt32() == 0x603 && reader.ReadInt64() == 0 &&
                reader.ReadInt32() == w && reader.ReadInt32() == h, "The linked TIFF was cropped or scaled.");
            stream.Position = start + 100;
            int length = reader.ReadInt32();
            Require(length is > 0 and <= 32767 && stream.Position + length <= end,
                "Invalid linked TIFF path.");
            string input = encoding.GetString(reader.ReadBytes(length));
            Require(Path.IsPathFullyQualified(input) && !input.Contains('\0'), "Missing absolute TIFF identity.");
            objects.Add(new(input, x / 10000d, y / 10000d, w / 10000d, h / 10000d, rotation / 10000));
        }
        Require(stream.Position + 4 == end && reader.ReadInt32() == 0, "Unexpected additional page contents.");
        return new(width, height, objects);
    }

    internal static OperationResult<IReadOnlyList<MainTopObjectReadback>> Verify(IReadOnlyList<PrnJobInput> inputs,
        PrnPreset preset, PrnLayout layout, double width, double height, IReadOnlyList<MaintopSavedObject> objects,
        CancellationToken token)
    {
        if (objects.Count != layout.Placements.Count)
            return Invalid($"Expected {layout.Placements.Count} objects, found {objects.Count}.");
        var files = inputs.ToDictionary(input => input.Geometry.ReviewId);
        var remaining = objects.ToLookup(obj => obj.Path, StringComparer.OrdinalIgnoreCase);
        var observed = new List<MainTopObjectReadback>(objects.Count);
        // Coordinates as well as source path distinguish repeated copies, independently of stack order.
        var positions = objects.ToLookup(obj => (obj.X, obj.Y));
        foreach (var p in layout.Placements)
        {
            token.ThrowIfCancellationRequested();
            var input = files[p.ReviewId];
            double anchor = AnchorY(p);
            var matches = positions[(p.XMm, anchor)].Where(o =>
                string.Equals(o.Path, input.Path, StringComparison.OrdinalIgnoreCase) && o.Angle == p.RotationDegrees).Take(2).ToArray();
            if (matches.Length != 1)
                return Invalid($"Expected {input.Path} copy {p.CopyNumber} at ({p.XMm}, {anchor}), " +
                    $"{p.RotationDegrees} degrees. Saved objects for this file: {string.Join(", ", remaining[input.Path].Take(5))}.");
            var actual = matches[0];
            observed.Add(new(p.ReviewId, p.CopyNumber, actual.X, actual.Y, actual.Width, actual.Height,
                actual.Angle, ExactX: true, ExactY: true));
        }
        var check = PrnLayoutValidator.ValidateInputReadback(inputs.Select(i => i.Geometry).ToArray(), preset,
            layout.HeightMm, width, height, observed, token);
        return check.IsFailure ? check.Failure : OperationResult.Ok<IReadOnlyList<MainTopObjectReadback>>(observed);
    }

    internal static double AnchorY(PrnPlacement p) =>
        Math.Round(p.YMm + (p.RotationDegrees == 90 ? p.HeightMm : 0), 3);

    private static OperationFailure Invalid(string message) => OperationFailure.Create(FailureCode.PreconditionNotMet, message);
    private static void Require(bool valid, string message)
    {
        if (!valid) throw new InvalidDataException(message);
    }
}
