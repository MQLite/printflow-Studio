using System.IO;
using System.Text;
using PrintFlow.Domain.Files;
using PrintFlow.Domain.Ids;
using PrintFlow.Infrastructure.Automation;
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
    [InlineData(90, 0)]
    [InlineData(0, 0)]
    [InlineData(0, 90)]
    [InlineData(90, 90)]
    public void Import_rotation_matches_each_placement_even_if_MainTop_remembers_the_previous_job(int initial, int target)
    {
        bool rotate = initial == 90;
        int presses = 0;
        MaintopDocumentWindow.MatchImportRotation(target, () => rotate, () =>
        {
            presses++;
            rotate = !rotate;
        });

        (rotate ? 90 : 0).ShouldBe(target);
        presses.ShouldBe(initial == target ? 0 : 1);
    }

    [Fact]
    public void Import_rotation_stops_if_the_checkbox_does_not_change_or_the_dialog_is_lost()
    {
        int presses = 0;
        Should.Throw<InvalidOperationException>(() =>
            MaintopDocumentWindow.MatchImportRotation(0, () => true, () => presses++));
        presses.ShouldBe(1);
        Should.Throw<OperationCanceledException>(() =>
            MaintopDocumentWindow.MatchImportRotation(90, () => throw new OperationCanceledException(), () => presses++));
        Should.Throw<InvalidOperationException>(() =>
            MaintopDocumentWindow.MatchImportRotation(45, () => false, () => presses++));
        presses.ShouldBe(1);
    }

    [Fact]
    public void Connect_chooses_only_the_visible_same_process_root_with_a_workspace()
    {
        ExternalWindowRef Root(int id, string title, bool visible = true, int pid = 14668) =>
            new(new(id), pid, title, "OGL_V30_Window", new(0, 0, 240, 120), visible, false, true);
        var actual = Root(4, "蒙泰 - [untitled.tpf (26%)]");
        ExternalWindowRef[] roots = [Root(1, "Ime"), Root(2, ""), Root(3, "Unicode"),
            Root(5, "", false), Root(6, actual.Title, pid: 5), Root(8, "") with { OwnerHandle = new(4) },
            Root(9, "") with { ClassName = "#32770" }, actual];
        bool HasWorkspace(nint root) => root >= 4;
        MaintopDocumentWindow.SelectWorkspaceWindow(14668, roots, HasWorkspace).ShouldBe(actual);
        MaintopDocumentWindow.SelectWorkspaceWindow(14668, roots[..^1], HasWorkspace).ShouldBeNull();
        Should.Throw<InvalidOperationException>(() =>
            MaintopDocumentWindow.SelectWorkspaceWindow(14668, [.. roots, Root(7, actual.Title)], HasWorkspace));
    }

    [Theory]
    [InlineData(0, 5)]
    [InlineData(3, 5)]
    [InlineData(2, 4)]
    public void Focus_or_document_switch_interrupts_the_current_operation(int foreground, int activeDocument)
    {
        Should.Throw<InvalidOperationException>(() => MaintopDocumentWindow.VerifyTarget(2, foreground, 5, activeDocument));
    }

    [Fact]
    public async Task Saved_external_pair_can_use_the_last_writable_x_without_scaling_or_losing_vertical_clearance()
    {
        double edge = 3308 * 25.4 / 300;
        var item = new ExternalTiffItem(Guid.NewGuid(), "pair.tif", new string('A', 64), 3, edge, 390, true);
        var input = new PrnJobInput(item, item.SourcePath);
        var layout = (await PrnLayoutPlanner.PlanExternalAsync([item], Preset, TiffRotation.Original)).Value;
        layout.Placements[1].XMm.ShouldBe(289.922);
        layout.Placements[2].YMm.ShouldBe(400);
        var objects = layout.Placements.Select(p => new MaintopSavedObject(input.Path, p.XMm, p.YMm,
            Math.Round(edge, 4), 390, 0)).ToArray();
        var read = MaintopLayoutReadback.Verify([input], Preset, layout, 570, layout.HeightMm, objects, default);
        read.IsSuccess.ShouldBeTrue(read.ToString());
        objects[1] = objects[1] with { X = 289.921 };
        MaintopLayoutReadback.Verify([input], Preset, layout, 570, layout.HeightMm, objects, default).IsFailure.ShouldBeTrue();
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
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Tpf_readback_checks_the_rotated_image_matrix_after_group_positioning(bool mirrored, bool clearedAngle)
    {
        // Single TIFF record from the five-copy workstation run, without the runtime pointer
        // or workstation path. Only the two sections used by the read-only reader are needed.
        var record = Convert.FromHexString(
            "010000000004030000000000A0BB0D000000000000000000D6971400D29714007C532200" +
            "000000000000000000000000000000000000000000000001000000FF0000000003060000" +
            "0000000000000000D2971400A6BB0D00000000000040000000000000");
        if (mirrored) record[63] = 1;
        if (clearedAngle)
        {
            // MainTop can clear the angle and flags while retaining the 90° TIFF matrix.
            record[5] = 0;
            Array.Clear(record, 12, 4);
        }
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
            if (mirrored || clearedAngle) Should.Throw<InvalidDataException>(() => MaintopLayoutReadback.Read(file));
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

    [Fact]
    public void Progress_must_name_this_page_and_only_measured_status_text_is_accepted()
    {
        const string job = "PF-layout.tpf";
        const string preparing = "正在准备和发送打印数据...";
        MaintopDocumentWindow.ObserveRip(job, job, "1", preparing).ShouldBeFalse();
        MaintopDocumentWindow.ObserveRip(job, job, "1", preparing + " 8% OK").ShouldBeTrue();
        MaintopDocumentWindow.ObserveRip(job, job, "1", "正在发送打印数据... 0% OK").ShouldBeTrue();
        Should.Throw<InvalidOperationException>(() =>
            MaintopDocumentWindow.ObserveRip(job, job, "1", "正在发送打印数据... 101% OK"));
        Should.Throw<InvalidOperationException>(() => MaintopDocumentWindow.ObserveRip(job, "another.tpf", "1", preparing));
        Should.Throw<InvalidOperationException>(() => MaintopDocumentWindow.ObserveRip(job, job, "2", preparing));
        Should.Throw<InvalidOperationException>(() => MaintopDocumentWindow.ObserveRip(job, job, "1", "RIP error"));
        Should.Throw<InvalidOperationException>(() => MaintopDocumentWindow.ObserveRip(job, job, "1", "放弃打印吗？"));
    }

    [Theory]
    [InlineData(1, 1, false)]
    [InlineData(9, 1, false)]
    [InlineData(1, 9, false)]
    [InlineData(9, 8, true)]
    public void Background_RIP_requires_valid_progress_destruction_and_stable_document_return(int before, int during, bool minimized)
    {
        var monitor = new MaintopDocumentWindow.RipMonitor("job.tpf");
        var progress = new MaintopDocumentWindow.ProgressWindow(2, 3, 4, 5, "job.tpf", "1", "正在发送打印数据... 93% OK");
        bool Step(int ms, int fg, bool hidden, bool exists, bool ready) =>
            monitor.Observe(TimeSpan.FromMilliseconds(ms), fg, minimized && hidden, hidden ? null : progress, exists, ready);
        Step(0, before, true, false, true).ShouldBeFalse();
        Step(10, during, false, true, false).ShouldBeFalse();
        Step(50, before, true, true, true).ShouldBeFalse();
        Step(500, during, true, true, true).ShouldBeFalse();
        Step(550, before, false, true, false).ShouldBeFalse();
        Step(600, during, true, false, false).ShouldBeFalse();
        Step(800, during, true, false, true).ShouldBeFalse();
        Step(1000, during, true, false, true).ShouldBeTrue();
        monitor.Last.ShouldBe(progress.Status);
        if (before != during) monitor.Changes.ShouldBeGreaterThan(2);
    }

    [Fact]
    public void Missing_or_replaced_progress_cannot_prove_completion()
    {
        var monitor = new MaintopDocumentWindow.RipMonitor("job.tpf");
        var p = new MaintopDocumentWindow.ProgressWindow(2, 3, 4, 5, "job.tpf", "1", "正在发送打印数据...");
        monitor.Observe(default, 1, false, p, true, false).ShouldBeFalse();
        Should.Throw<TimeoutException>(() => monitor.Observe(TimeSpan.FromSeconds(31), 8, false, null, false, true));
        foreach (var changed in new[] { p with { Handle = 9 }, p with { PageField = 12 }, p with { Page = "2" },
            p with { Name = "other.tpf" }, p with { Status = "RIP failed" } })
            Should.Throw<InvalidOperationException>(() => monitor.Observe(default, 1, false, changed, true, false));
    }

    [Theory]
    [InlineData("returned", 0)]
    [InlineData("activated", 1)]
    [InlineData("denied", 1)]
    [InlineData("cancelled", 0)]
    [InlineData("changed", 0)]
    public void Active_focus_rechecks_before_a_single_activation(string scenario, int expected)
    {
        var recovery = new MaintopDocumentWindow.FocusRecovery();
        int ms = 0, calls = 0;
        void Verify()
        {
            if (ms >= 300 && scenario == "cancelled") throw new OperationCanceledException();
            if (ms >= 300 && scenario == "changed") throw new InvalidOperationException();
        }
        void Wait() => recovery.Wait(() => scenario == "returned" && ms >= 200 || scenario == "activated" && calls == 1,
            Verify, () => calls++, () => ms, () => ms += 100);
        if (scenario == "cancelled") Should.Throw<OperationCanceledException>(Wait);
        else if (scenario is "changed" or "denied") Should.Throw<InvalidOperationException>(Wait);
        else Wait();
        calls.ShouldBe(expected);
    }

    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 1)]
    public void Recovered_window_only_refocuses_a_control_that_lost_the_caret(bool retained, int requests)
    {
        int checks = 0, focuses = 0;
        bool focused = false;
        MaintopDocumentWindow.FocusRecovery.WaitForControlFocus(
            () => ++checks == 2,
            () => focused,
            () => focused = ++focuses == 2 || retained);
        focuses.ShouldBe(requests);
        checks.ShouldBeGreaterThanOrEqualTo(2);
    }

    [Fact]
    public void Replaced_control_aborts_before_refocusing()
    {
        int focuses = 0;
        Should.Throw<InvalidOperationException>(() =>
            MaintopDocumentWindow.FocusRecovery.WaitForControlFocus(
                () => focuses == 0 ? false : throw new InvalidOperationException(),
                () => false,
                () => focuses++));
        focuses.ShouldBe(1);
    }

    [Theory]
    [InlineData("port")]
    [InlineData("device")]
    [InlineData("driver")]
    [InlineData("medium")]
    [InlineData("white")]
    [InlineData("mirror")]
    [InlineData("scale")]
    [InlineData("copies")]
    [InlineData("object")]
    [InlineData("focus")]
    [InlineData("wrong file dialog")]
    [InlineData("name taken in dialog")]
    [InlineData("wrong RIP")]
    [InlineData("cancelled RIP")]
    [InlineData("truncated")]
    [InlineData("header only")]
    [InlineData("wrong pass")]
    [InlineData("wrong raster")]
    [InlineData("RIP error")]
    [InlineData("lost on verification")]
    [InlineData("file remains open")]
    [InlineData("success")]
    public void Only_the_verified_file_route_and_complete_job_raster_return_output_evidence(string scenario)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var page = new MaintopLayoutEvidence(Guid.NewGuid(), Path.Combine(folder.FullName, "job.tpf"),
                10, 25.4, [new(Source.ReviewId, 1, 0, 0, 10, 25.4, 0, true, true)]);
            using var workstation = new FileExportWindow(scenario);
            var destination = folder.CreateSubdirectory("输出目录");
            var output = Path.Combine(destination.FullName, "订单 A#1.prn");
            var attempt = () => MaintopFileRip.Export(workstation, page, Preset, output, default);
            if (scenario == "success")
            {
                var evidence = attempt();
                evidence.Layout.ShouldBe(page);
                evidence.StagedFile.ByteLength.ShouldBe(864048);
                evidence.StagedFile.Path.ShouldBe(workstation.Path);
                evidence.Raster.Rows.ShouldBe(2400);
                evidence.CompletedRip.DocumentName.ShouldBe("job.tpf");
                evidence.CompletedRip.Diagnostics.ShouldBe("verified after hashing");
                evidence.StagedFile.Path.ShouldBe(output);
            }
            else if (scenario == "cancelled RIP") Should.Throw<OperationCanceledException>(() => attempt());
            else if (scenario == "name taken in dialog")
            {
                Should.Throw<IOException>(() => attempt());
                File.ReadAllText(output).ShouldBe("existing");
                File.Exists(PrnAttemptPaths.RipMarker(folder.FullName)).ShouldBeFalse();
            }
            else if (scenario == "file remains open") Should.Throw<IOException>(() => attempt());
            else if (scenario is "focus" or "wrong file dialog" or "RIP error" or "lost on verification")
                Should.Throw<InvalidOperationException>(() => attempt());
            else Should.Throw<InvalidDataException>(() => attempt());
            workstation.OutputClicks.ShouldBe(scenario is "success" or "wrong RIP" or "cancelled RIP"
                or "truncated" or "header only" or "wrong pass" or "wrong raster" or "RIP error" or "lost on verification" or "file remains open" ? 1 : 0);
            if (workstation.OutputClicks > 0)
            {
                workstation.Path.ShouldBe(output);
                File.Exists(PrnAttemptPaths.RipMarker(folder.FullName)).ShouldBeTrue();
            }
            Directory.Exists(Path.Combine(folder.FullName, "staging")).ShouldBeFalse();
            Directory.GetFiles(folder.FullName, "*.prn", SearchOption.AllDirectories)
                .ShouldAllBe(p => p == output);
            File.Exists(System.IO.Path.Combine(folder.FullName, "rip.json")).ShouldBe(scenario == "success");
            // A failed second window check must retain proof of the first stable return,
            // without producing a publishable report or sending FILE again.
            if (scenario is "success" or "lost on verification")
            {
                var receipt = File.ReadAllText(Path.Combine(folder.FullName, "rip-return.json"));
                receipt.ShouldContain("job.tpf");
                receipt.ShouldContain(page.JobId.ToString());
            }
            if (scenario is "wrong RIP" or "RIP error" or "cancelled RIP")
                File.Exists(Path.Combine(folder.FullName, "rip-return.json")).ShouldBeFalse();
        }
        finally { folder.Delete(true); }
    }

    private sealed class FileExportWindow(string scenario) : IMaintopFileWindow, IDisposable
    {
        private FileStream? held;
        public void Dispose() => held?.Dispose();
        internal int OutputClicks;
        internal string? Path;
        public MaintopPrintSettings ReadSettings(MaintopLayoutEvidence page)
        {
            if (scenario == "object") throw new InvalidDataException("Object changed");
            return new(scenario == "device" ? "other" : "HS 3200 DTF", scenario == "port" ? "USB" : "LPT1:",
                scenario == "driver" ? "other" : "V720x2400 8 Pass", scenario == "medium" ? "other" : "V720x2400_DTF_8pass",
                scenario == "white" ? "none" : "W1 spot", scenario != "mirror", scenario == "scale" ? 99 : 100,
                scenario == "copies" ? 2 : 1);
        }
        public void SelectFile(string path)
        {
            if (scenario == "wrong file dialog") throw new InvalidOperationException();
            Path = path;
            if (scenario == "name taken in dialog") File.WriteAllText(path, "existing");
        }
        public void ConfirmFile(string path)
        {
            if (scenario == "focus") throw new InvalidOperationException();
            OutputClicks++;
            using var f = File.Create(path);
            f.Write(Convert.FromHexString("66796674D00200006009000048000000600900001B0100004D92233C0500000002000000080000000100000000000000"));
            if (scenario == "wrong raster") { f.Position = 20; f.WriteByte(24); }
            if (scenario == "header only") return;
            if (scenario == "wrong pass") { f.Position = 36; f.WriteByte(4); }
            f.SetLength(scenario == "truncated" ? 864048 - 360 : 864048);
        }
        public string VerifyReturn(string path)
        {
            Path.ShouldBe(path);
            if (scenario == "lost on verification") throw new InvalidOperationException("Process exited");
            return "verified after hashing";
        }

        public MaintopRipReadback WaitForRip(string documentName)
        {
            if (scenario == "file remains open") held = File.OpenRead(Path!);
            if (scenario == "RIP error") throw new InvalidOperationException("RIP failed");

            if (scenario == "cancelled RIP") throw new OperationCanceledException();
            return new(scenario == "wrong RIP" ? "another.tpf" : documentName, 1, "正在准备和发送打印数据... 93% OK", DateTimeOffset.UtcNow);
        }
    }
}
