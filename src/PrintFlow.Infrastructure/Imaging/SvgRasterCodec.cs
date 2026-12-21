using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml;
using Cimbalino.Resvg;

namespace PrintFlow.Infrastructure.Imaging;

internal static class SvgRasterCodec
{
    private const int ProductionDpi = 300;
    private const int MaxEncodedBytes = 32 * 1024 * 1024;

    // SVG has no fixed signature. Skip declarations, comments and legacy SVG doctypes
    // without resolving a DTD or accepting an HTML document containing an SVG fragment.
    internal static bool HasSvgRoot(Stream source)
    {
        try
        {
            using var reader = OpenXml(source, 64 * 1024);
            return reader.MoveToContent() == XmlNodeType.Element && reader.LocalName == "svg" &&
                reader.NamespaceURI is "" or "http://www.w3.org/2000/svg";
        }
        catch (XmlException)
        {
            return false;
        }
    }

    private static XmlReader OpenXml(Stream source, int limit) => XmlReader.Create(source, new XmlReaderSettings
    {
        DtdProcessing = DtdProcessing.Ignore,
        XmlResolver = null,
        MaxCharactersInDocument = limit,
    });

    internal static void WritePng(Stream source, Stream output, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (source.Length is <= 0 or > MaxEncodedBytes)
            throw new InvalidDataException("The SVG file is empty or exceeds the encoded size limit.");

        try
        {
            ValidateContent(source, cancellationToken);
            source.Position = 0;
            // Physical units use print density. Pixel dimensions and viewBox-only artwork
            // retain their intrinsic size.
            using var document = ResvgDocument.Load(source, new ResvgOptions
            {
                Dpi = ProductionDpi,
                AllowExternalFiles = false,
            });
            int width = (int)Math.Round(document.Width, MidpointRounding.AwayFromZero);
            int height = (int)Math.Round(document.Height, MidpointRounding.AwayFromZero);
            if (width is <= 0 or > ResvgDocument.MaxRenderDimension ||
                height is <= 0 or > ResvgDocument.MaxRenderDimension ||
                (long)width * height > ResvgDocument.MaxRenderPixels)
                throw new InvalidDataException("The SVG canvas exceeds the supported raster dimensions.");

            cancellationToken.ThrowIfCancellationRequested();
            var bitmap = document.Render(width, height, ResvgPixelFormat.Bgra8888, ResvgAlphaMode.Straight);
            cancellationToken.ThrowIfCancellationRequested();
            var frame = BitmapSource.Create(width, height, ProductionDpi, ProductionDpi, PixelFormats.Bgra32,
                null, bitmap.Pixels, bitmap.Stride);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(frame));
            encoder.Save(output);
        }
        catch (Exception ex) when (ex is XmlException or ResvgException)
        {
            throw new InvalidDataException("The SVG document could not be rendered.", ex);
        }
    }

    private static void ValidateContent(Stream source, CancellationToken cancellationToken)
    {
        // Refuse linked artwork instead of silently printing a page with missing images.
        using var reader = OpenXml(source, MaxEncodedBytes);
        while (reader.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (reader.NodeType != XmlNodeType.Element) continue;
            if (reader.LocalName is "script" or "foreignObject")
                throw new InvalidDataException("Only static SVG artwork is supported.");
            if (reader.LocalName is not ("image" or "feImage" or "use")) continue;
            string? href = reader.GetAttribute("href") ?? reader.GetAttribute("href", "http://www.w3.org/1999/xlink");
            if (href is not null && !href.StartsWith('#') && !href.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("External SVG artwork must be embedded before import.");
        }
    }
}
