using System.IO;
using System.Text;
using PrintFlow.Domain.Files;
using PrintFlow.Domain.Ids;
using PrintFlow.Infrastructure.Prn;
using PrintFlow.Workflow.Delivery;
using PrintFlow.Workflow.Prn;

namespace PrintFlow.Tests.Unit.Automation;

public sealed class MaintopPrnExportTests
{
    private static readonly PrnPreset Preset = new("fixed workstation");
    private static readonly PrnJobMember Source = new(
        new(new SessionId(Guid.NewGuid()), ArtifactKind.ApprovedPrintTiff, Guid.NewGuid()),
        new ReviewId(Guid.NewGuid()), Sha256.Parse(new string('A', 64)), 128,
        WorkspaceFileRef.Create("Approved/a.tif", WorkspaceArea.Approved), 600, 80, 1);
    private static readonly PrnJobInput Input = new(Source, @"D:\jobs\inputs\approved.tif");
    private static readonly PrnLayout Layout = new(570, 80, 600.011, [new(Source.ReviewId, 1, 0, 0, 80, 600, 90)]);
    private static readonly MaintopSavedObject Object = new(Input.Path, 0, 600, 600, 80, 90);

    [Theory]
    [InlineData(0, 5)]
    [InlineData(3, 5)]
    [InlineData(2, 4)]
    public void Focus_or_document_switch_interrupts_the_current_operation(int foreground, int activeDocument)
    {
        Should.Throw<InvalidOperationException>(() => MaintopDocumentWindow.VerifyTarget(2, foreground, 5, activeDocument));
    }

    [Fact]
    public void Full_canvas_rotated_lower_left_is_verified_from_the_saved_object()
    {
        var result = MaintopLayoutReadback.Verify([Input], Preset, Layout, 570, Layout.HeightMm, [Object], default);
        result.IsSuccess.ShouldBeTrue();
        result.Value.Single().ShouldBe(new(Source.ReviewId, 1, 0, 600, 600, 80, 90, true, true));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("extra")]
    [InlineData("different file")]
    [InlineData("moved")]
    [InlineData("angle")]
    [InlineData("scaled")]
    [InlineData("page")]
    public void Document_differences_cannot_be_promoted_to_a_verified_layout(string change)
    {
        MaintopSavedObject[] objects = change switch
        {
            "missing" => [],
            "extra" => [Object, Object],
            "different file" => [Object with { Path = @"D:\other\approved.tif" }],
            "moved" => [Object with { X = 0.5 }],
            "angle" => [Object with { Angle = 0 }],
            "scaled" => [Object with { Width = 580 }],
            _ => [Object],
        };
        MaintopLayoutReadback.Verify([Input], Preset, Layout, change == "page" ? 571 : 570,
            Layout.HeightMm, objects, default).IsFailure.ShouldBeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Tpf_readback_checks_the_rotated_image_matrix_after_group_positioning(bool mirrored)
    {
        // Single TIFF record from the five-copy workstation run, without the runtime pointer
        // or workstation path. Only the two sections used by the read-only reader are needed.
        var record = Convert.FromHexString(
            "010000000004030000000000A0BB0D000000000000000000D6971400D29714007C532200" +
            "000000000000000000000000000000000000000000000001000000FF0000000003060000" +
            "0000000000000000D2971400A6BB0D00000000000040000000000000");
        if (mirrored) record[63] = 1;
        byte[] sourcePath = Encoding.ASCII.GetBytes(Input.Path);
        string file = Path.GetTempFileName();
        try
        {
            using (var writer = new BinaryWriter(File.Create(file)))
            {
                writer.Write("TPF3"u8);
                writer.Write(new byte[24]);
                writer.Write(2);
                int[] directory = [3, 56, 8, 6, 64, 24 + 104 + sourcePath.Length];
                foreach (int value in directory) writer.Write(value);
                writer.Write(5700000);
                writer.Write(1349693);
                int[] pageHeader = [1, 0, 0, 1, 0];
                foreach (int value in pageHeader) writer.Write(value);
                writer.Write(record);
                writer.Write(sourcePath.Length);
                writer.Write(sourcePath);
                writer.Write(0);
            }
            if (mirrored) Should.Throw<InvalidDataException>(() => MaintopLayoutReadback.Read(file));
            else
            {
                var page = MaintopLayoutReadback.Read(file);
                page.Width.ShouldBe(570);
                page.Height.ShouldBe(134.9693);
                page.Objects.Single().ShouldBe(new(Input.Path, 0, 134.959, 134.9586, 90.0006, 90));
            }
        }
        finally { File.Delete(file); }
    }
}
