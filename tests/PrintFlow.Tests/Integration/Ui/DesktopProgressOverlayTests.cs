using System.Windows.Interop;
using PrintFlow.App.Composition;
using PrintFlow.Infrastructure.Automation;

namespace PrintFlow.Tests.Integration.Ui;

public sealed class DesktopProgressOverlayTests
{
    [Fact]
    public async Task Overlay_is_layered_click_through_and_does_not_activate()
    {
        TaskCompletionSource done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Thread thread = new(() =>
        {
            DesktopProgressOverlay? window = null;
            try
            {
                var foreground = NativeMethods.GetForegroundWindow();
                window = new DesktopProgressOverlay();
                // The default suite verifies the real HWND without displaying it.
                bool show = Environment.GetEnvironmentVariable("PF_TEST_PROGRESS_WINDOW") == "1";
                if (show) window.Show();
                var handle = new WindowInteropHelper(window).Handle;
                var style = NativeMethods.GetWindowLongPtr(handle, NativeMethods.GWL_EXSTYLE).ToInt64();
                const long required = 0x80000 | 0x08000000 | 0x20 | 0x80; // layered, no activate, transparent, tool
                (style & required).ShouldBe(required);
                window.ShowActivated.ShouldBeFalse();
                window.Topmost.ShouldBeTrue();
                if (show)
                {
                    NativeMethods.IsWindowVisible(handle).ShouldBeTrue();
                    (style & NativeMethods.WS_EX_TOPMOST).ShouldBe(NativeMethods.WS_EX_TOPMOST);
                    NativeMethods.GetForegroundWindow().ShouldBe(foreground);
                }
                window.Close();
                done.SetResult();
            }
            catch (Exception ex) { window?.Close(); done.SetException(ex); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }
}
