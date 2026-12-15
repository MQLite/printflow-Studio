using System.IO;
using System.Security.Cryptography;
using ImageMagick;
using PrintFlow.Domain.Files;
using PrintFlow.Domain.Outputs;
using PrintFlow.Domain.Results;
using PrintFlow.Infrastructure.Adapters.Photoshop;
using PrintFlow.Infrastructure.Workspace;
using PrintFlow.Workflow.Ports;

namespace PrintFlow.Infrastructure.Imaging;

internal static class RoundedArtworkRaster
{
    public static void Resize(MagickImage image, PhotoshopPreparation preparation)
    {
        if (!preparation.Resamples)
            return;
        image.FilterType = preparation.ResizePolicy == PhotoshopResizeMode.BicubicSharper
            ? FilterType.Catrom : FilterType.Mitchell;
        image.Resize(new MagickGeometry((uint)preparation.ProjectedPixelWidth, (uint)preparation.ProjectedPixelHeight)
        {
            IgnoreAspectRatio = true,
        });
    }

    public static MagickImage Open(string path, PhotoshopPreparation preparation, CancellationToken token)
    {
        ReparsePointGuard.RefuseAncestry(path);
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (Sha256.FromBytes(SHA256.HashData(file)) != preparation.SourceSha256)
            throw new ArtworkCornerException("The artwork differs from the reviewed raster used for sizing.");
        file.Position = 0;
        var info = new MagickImageInfo(file);
        if (info.Width != preparation.SourcePixelWidth || info.Height != preparation.SourcePixelHeight ||
            !LocalImageFiles.Fits(info.Width, info.Height, 16384, 64_000_000) ||
            !LocalImageFiles.Fits((uint)preparation.ProjectedPixelWidth, (uint)preparation.ProjectedPixelHeight, 16384, 64_000_000))
            throw new ArtworkCornerException("The approved artwork or output grid exceeds the rounded artwork raster limits.");

        file.Position = 0;
        var image = new MagickImage(file);
        try
        {
            image.Progress += (_, progress) => progress.Cancel = token.IsCancellationRequested;
            Resize(image, preparation);
            token.ThrowIfCancellationRequested();
            return image;
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }

    public static byte[] Alpha(MagickImage image)
    {
        if (image.HasAlpha)
        {
            using var pixels = image.GetPixels();
            return pixels.ToByteArray("A") ?? throw new ArtworkCornerException("The artwork alpha plane is unavailable.");
        }
        var opaque = new byte[checked((int)(image.Width * image.Height))];
        Array.Fill(opaque, byte.MaxValue);
        return opaque;
    }

    public static void ReplaceAlpha(MagickImage image, byte[] alpha)
    {
        using var plane = new MagickImage(alpha, new PixelReadSettings(image.Width, image.Height, StorageType.Char, "I"));
        image.Alpha(AlphaAction.Set);
        image.Composite(plane, CompositeOperator.CopyAlpha);
    }

    public static (PhotoshopRequest Request, byte[] Alpha) PreparePhotoshop(
        IWorkspace workspace, PhotoshopRequest original, CancellationToken token)
    {
        var preparation = original.Preparation;
        if (original.ArtworkCorners is not { } corners || !corners.Covers(preparation) ||
            original.ApprovedInput.Area != WorkspaceArea.Working ||
            !original.ApprovedInput.RelativePath.StartsWith(original.WorkingDirectory.RelativePath + "/", StringComparison.OrdinalIgnoreCase))
            throw new ArtworkCornerException("Rounded Photoshop output requires the exact approved working raster.");

        using var image = Open(workspace.ResolveAbsolute(original.ApprovedInput), preparation, token);
        if (image.ColorSpace is not (ColorSpace.RGB or ColorSpace.sRGB or ColorSpace.Gray))
            throw new ArtworkCornerException("Rounded Photoshop output requires RGB or grayscale artwork.");
        int width = (int)image.Width, height = (int)image.Height;
        byte[] alpha = Alpha(image);
        new ArtworkCornerMask(ArtworkCornerMask.FindBounds(alpha, width, height, token), corners.Settings)
            .Apply(alpha, width, token);
        ReplaceAlpha(image, alpha);

        image.Depth = 8;
        image.ColorType = ColorType.TrueColorAlpha;
        image.Density = new Density(preparation.ProductionDpi, preparation.ProductionDpi, DensityUnit.PixelsPerInch);
        var working = WorkspaceFileRef.Create(original.WorkingDirectory.RelativePath + $"/rounded-{Guid.NewGuid():N}.png", WorkspaceArea.Working);
        string path = workspace.ResolveAbsolute(working);
        ReparsePointGuard.RefuseAncestry(workspace.ResolveAbsoluteDirectory(original.WorkingDirectory));
        FileWorkspace.WriteNewWorkingCandidate(path, destination => image.Write(destination, MagickFormat.Png), token);
        using var encoded = File.OpenRead(path);
        var roundedPlan = new PrintPreparationPlan(preparation.SourceRevisionId,
            Sha256.FromBytes(SHA256.HashData(encoded)), width, height,
            original.Dimensions.WidthMm, original.Dimensions.HeightMm, original.Dimensions.Preset,
            PrintPreparationMode.ResolutionOnly, LimitingEdge.None, null, width, height, PhotoshopResizeMode.None);
        return (original with { ApprovedInput = working, Preparation = new FitWithinBoundsPreparation(roundedPlan) }, alpha);
    }

    public static OperationFailure Failure(string message) =>
        OperationFailure.Create(FailureCode.OutputValidationFailed, message, messageKey: "Failure_ArtworkCorners");
}
