using System.IO;
using System.Security.Cryptography;
using ImageMagick;
using ImageMagick.Drawing;
using PrintFlow.Domain.Files;
using PrintFlow.Domain.Ids;
using PrintFlow.Domain.Outputs;
using PrintFlow.Infrastructure.Workspace;
using PrintFlow.Workflow.Ports;

namespace PrintFlow.Tests.Fixtures;

internal static class RoundedArtworkFixture
{
    public static PhotoshopRequest Create(FileWorkspace workspace, ProductionPresetRef preset, WhiteUnderbaseBranch branch,
        string run, bool large = false, bool rounded = true)
    {
        int width = large ? 3307 : 660, height = large ? 2362 : 480;
        string folder = $"Sessions/QA/Working/{run}";
        var input = WorkspaceFileRef.Create(folder + "/original.png", WorkspaceArea.Working);
        var output = WorkspaceFileRef.Create(folder + "/design.tif", WorkspaceArea.Working);
        string path = workspace.ResolveAbsolute(input);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var image = new MagickImage(MagickColors.Transparent, (uint)width, (uint)height);
        new Drawables()
            .FillColor(new MagickColor("#b82122")).Rectangle(20, 20, width - 21, height - 21)
            .FillColor(MagickColors.Blue).Rectangle(width - 92, 20, width - 21, 70)
            .FillColor(MagickColors.Yellow).Rectangle(20, height - 50, 75, height - 21)
            .FillColor(MagickColors.White).Polygon(new PointD(85, 265), new PointD(125, 205), new PointD(165, 265))
            .Rectangle(109, 260, 141, 310)
            // A separate directional lettering mark near the top edge.
            .Rectangle(210, 31, 260, 40).Rectangle(230, 40, 240, 65)
            .Rectangle(268, 31, 278, 65).Rectangle(288, 31, 298, 65).Rectangle(278, 55, 288, 65)
            .Draw(image);
        using (var clear = new MagickImage(MagickColors.White, 31, 31))
            image.Composite(clear, width / 2 - 15, height / 2 - 15, CompositeOperator.DstOut);
        using (var edge = new MagickImage(new MagickColor(0, 32768, 0, 32768), 66, 15))
            image.Composite(edge, 300, 21, CompositeOperator.Copy);
        image.Depth = 8;
        image.ColorType = ColorType.TrueColorAlpha;
        image.Density = new(300, 300, DensityUnit.PixelsPerInch);
        image.Settings.SetDefine(MagickFormat.Png, "exclude-chunk", "date,time");
        image.Write(path);
        Sha256 hash = Sha256.FromBytes(SHA256.HashData(File.ReadAllBytes(path)));
        var dimensions = PrintDimensions.FromMillimetres(280, 200, SizePreset.Custom);
        var preparation = new FitWithinBoundsPreparation(PrintPreparationPlan.For(
            RevisionId.From(Guid.NewGuid()), hash, width, height, dimensions));
        return new PhotoshopRequest(input, dimensions, preparation, preset, branch,
            output.FileName, WorkspaceDirRef.Create(folder), output)
        {
            ArtworkCorners = ArtworkCornerDecision.For(preparation,
                new(rounded, large ? 20 : 10, ArtworkCorners.TopLeft | ArtworkCorners.BottomRight)),
        };
    }
}
