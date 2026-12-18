using System.IO;
using PrintFlow.Infrastructure.Automation;
using PrintFlow.Infrastructure.Prn;

namespace PrintFlow.Tests.Unit.Automation;

public sealed class MaintopRipTransitionTests
{
    private static readonly ExternalWindowRef Dialog = new(new(0x31), 12, "", "#32770",
        new(0, 0, 100, 100), true, false, true) { OwnerHandle = new(0x21) };
    private static readonly MaintopDocumentWindow.ProgressWindow Progress = new(0x31, 1, 2, 3,
        "job.tpf", "1", "正在准备和发送打印数据... 97% OK");
    private static readonly ExternalWindowRef Document = Dialog with
    {
        Handle = new(0x51), Title = "job.tpf (26%)", ClassName = "MainTop_TpfWindow", OwnerHandle = WindowHandle.None
    };

    [Fact]
    public void Interrupted_RIP_records_delayed_file_growth_without_opening_or_releasing_the_writers_file()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(folder.FullName, "delayed.prn");
            FileStream? writer = null;
            try
            {
                var observation = MaintopPrnExporter.ObserveInterruptedOutput(path, () =>
                {
                    writer ??= File.Create(path);
                    writer.SetLength(writer.Length + 32);
                    return false;
                });
                observation.ShouldBe("intervalMs=250 bytes=[missing,32,64,96,128,160,192]");
                writer.ShouldNotBeNull().CanWrite.ShouldBeTrue();
                Directory.GetFiles(folder.FullName).ShouldBe([path]);
            }
            finally { writer?.Dispose(); }
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public void Startup_cannot_claim_a_print_without_a_verified_progress_sample()
    {
        var monitor = new MaintopDocumentWindow.RipMonitor("job.tpf");
        monitor.IsProgressDialog(default, Dialog, 12, 0x21, 0x41).ShouldBeFalse();
        monitor.StartupObservation.ShouldNotBeNull().ShouldContain("expectedOwner=21");
        monitor.Observe(TimeSpan.FromSeconds(2), 0x21, false, null, false, true).ShouldBeFalse();
        Should.Throw<TimeoutException>(() =>
            monitor.Observe(TimeSpan.FromSeconds(30), 0x21, false, null, false, true));
    }

    [Fact]
    public void Empty_caption_and_missing_active_child_reset_the_stable_return_interval()
    {
        var monitor = new MaintopDocumentWindow.RipMonitor("job.tpf");
        var document = new MaintopDocumentWindow.RipDocument(12, 0x51, "job.tpf");
        bool Step(int ms, ExternalWindowRef child, nint? active)
        {
            var t = TimeSpan.FromMilliseconds(ms);
            return monitor.Observe(t, 0x21, false, null, false, document.Ready(t, child, active, true));
        }
        monitor.Observe(TimeSpan.FromSeconds(19), 0x31, false, Progress, true, false).ShouldBeFalse();
        Step(19255, Document, 0x51).ShouldBeFalse();
        Step(19394, Document with { Title = "" }, 0x51).ShouldBeFalse();
        Step(19450, Document, null).ShouldBeFalse();
        Step(19500, Document, 0).ShouldBeFalse();
        Step(19600, Document, 0x51).ShouldBeFalse();
        Step(19749, Document, 0x51).ShouldBeFalse();
        Step(19750, Document, 0x51).ShouldBeTrue();
    }

    [Fact]
    public void Document_recovery_has_one_deadline_even_when_the_missing_field_changes()
    {
        var document = new MaintopDocumentWindow.RipDocument(12, 0x51, "job.tpf");
        document.Ready(default, Document, null, true).ShouldBeFalse();
        document.Ready(TimeSpan.FromMilliseconds(1999), Document with { Title = "" }, 0x51, true).ShouldBeFalse();
        var failure = Should.Throw<TimeoutException>(() =>
            document.Ready(TimeSpan.FromSeconds(2), Document, 0, true));
        failure.Message.ShouldContain("expectedHwnd=51");
        failure.Message.ShouldContain("active=0");
    }

    [Fact]
    public void A_different_document_or_lost_identity_is_never_a_transition()
    {
        var document = new MaintopDocumentWindow.RipDocument(12, 0x51, "job.tpf");
        Should.Throw<InvalidOperationException>(() => document.Ready(default, Document with { Title = "" }, 0x51, false));
        foreach (var wrong in new[] { Document with { Handle = new(0x52) }, Document with { OwningProcessId = 1 },
            Document with { ClassName = "other" }, Document with { Title = "other.tpf (26%)" } })
            Should.Throw<InvalidOperationException>(() => document.Ready(default, wrong, null, true));
        var failure = Should.Throw<InvalidOperationException>(() =>
            document.Ready(default, Document with { Title = "" }, 0x52, true));
        failure.Message.ShouldContain("active=52");
    }

    [Fact]
    public void Untitled_startup_is_only_observed_until_real_progress_and_stable_return()
    {
        var monitor = new MaintopDocumentWindow.RipMonitor("job.tpf");
        monitor.IsProgressDialog(default, Dialog, 12, 0x21, 0x41).ShouldBeFalse();
        monitor.Observe(default, 0x41, false, null, false, false).ShouldBeFalse();
        monitor.IsProgressDialog(TimeSpan.FromMilliseconds(670), Dialog with { Title = "打印" }, 12, 0x21, 0x41)
            .ShouldBeTrue();
        monitor.Observe(TimeSpan.FromSeconds(1), 0x31, false, Progress, true, false).ShouldBeFalse();
        monitor.Observe(TimeSpan.FromSeconds(17), 0x21, false, null, false, true).ShouldBeFalse();
        monitor.Observe(TimeSpan.FromMilliseconds(17150), 0x21, false, null, false, true).ShouldBeTrue();
    }

    [Fact]
    public void Startup_grace_never_accepts_a_foreign_unknown_late_or_replaced_dialog()
    {
        var monitor = new MaintopDocumentWindow.RipMonitor("job.tpf");
        foreach (var wrong in new[] { Dialog with { OwnerHandle = new(0x22) }, Dialog with { OwningProcessId = 99 },
            Dialog with { ClassName = "other" }, Dialog with { Title = "放弃打印吗？" } })
        {
            var failure = Should.Throw<InvalidOperationException>(() =>
                monitor.IsProgressDialog(default, wrong, 12, 0x21, 0x41));
            failure.Message.ShouldContain("hwnd=31");
            failure.Message.ShouldContain($"pid={wrong.OwningProcessId}");
            failure.Message.ShouldContain($"owner={wrong.OwnerHandle.Value:X}");
        }
        Should.Throw<TimeoutException>(() =>
            monitor.IsProgressDialog(TimeSpan.FromMilliseconds(1500), Dialog, 12, 0x21, 0x41));
        monitor.Observe(TimeSpan.FromMilliseconds(500), 0x31, false, Progress, true, false);
        Should.Throw<InvalidOperationException>(() =>
            monitor.IsProgressDialog(TimeSpan.FromMilliseconds(550), Dialog, 12, 0x21, 0x41));
    }
}
