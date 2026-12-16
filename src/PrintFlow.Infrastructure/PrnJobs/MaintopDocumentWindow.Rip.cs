using System.Diagnostics;
using PrintFlow.Infrastructure.Automation;
using PrintFlow.Workflow.Prn;

namespace PrintFlow.Infrastructure.Prn;

internal sealed partial class MaintopDocumentWindow
{
    private string? confirmedStaging;
    private readonly Win32ExternalAppWindowLocator locator = new();
    private readonly List<string> focusEvents = [];
    private string observation = "";
    internal string Diagnostics => $"{process.ExecutablePath} PID={process.ProcessId} started={process.StartedUtc:O} " +
        $"{string.Join(" | ", focusEvents)} {observation}";

    internal sealed record ProgressWindow(nint Handle, nint NameField, nint PageField, nint StatusField,
        string Name, string Page, string Status);

    // A hidden modal window still exists. Only destruction of the bound progress window
    // followed by return to the same enabled document can end the observation.
    internal sealed class RipMonitor(string documentName)
    {
        internal ProgressWindow? Bound { get; private set; }
        internal string? Last { get; private set; }
        private nint? foreground;
        private bool? minimized;
        private TimeSpan? returned;
        internal int Changes { get; private set; }

        internal bool Observe(TimeSpan elapsed, nint focus, bool iconic, ProgressWindow? current,
            bool progressExists, bool documentReady)
        {
            if (foreground.HasValue && (foreground != focus || minimized != iconic)) Changes++;
            foreground = focus;
            minimized = iconic;
            if (current is not null)
            {
                Require(Bound is null || (Bound.Handle == current.Handle && Bound.NameField == current.NameField &&
                    Bound.PageField == current.PageField && Bound.StatusField == current.StatusField),
                    "MainTop RIP window or controls changed.");
                if (ObserveRip(documentName, current.Name, current.Page, current.Status))
                    Last = current.Status;
                Bound ??= current;
            }
            if (Last is null && elapsed >= TimeSpan.FromSeconds(30))
                throw new TimeoutException("No RIP progress was identified for this document.");
            if (elapsed >= TimeSpan.FromHours(2))
                throw new TimeoutException("MainTop RIP did not return to its document.");
            if (Last is null || current is not null || progressExists || !documentReady)
            {
                returned = null;
                return false;
            }
            returned ??= elapsed;
            return elapsed - returned >= TimeSpan.FromMilliseconds(150);
        }
    }

    public MaintopRipReadback WaitForRip(string documentName)
    {
        Require(confirmedStaging is not null && savedName == documentName && document != 0,
            "Missing verified FILE confirmation.");
        var monitor = new RipMonitor(documentName);
        var clock = Stopwatch.StartNew();
        (nint Focus, bool Minimized)? previousFocus = null;
        while (true)
        {
            var foreground = Foreground();
            bool minimized = NativeMethods.IsIconic(main);
            if (previousFocus != (foreground, minimized))
            {
                if (focusEvents.Count < 64)
                    focusEvents.Add($"RIP +{clock.ElapsedMilliseconds}ms fg={foreground:X} minimized={minimized}");
                previousFocus = (foreground, minimized);
            }
            observation = $"WaitRip {confirmedStaging} elapsedMs={clock.ElapsedMilliseconds} foreground={foreground:X} " +
                $"minimized={minimized} changes={monitor.Changes} progress={monitor.Bound?.Handle:X} last={monitor.Last}";
            CheckSession(checkActive: false);
            var active = QueryActiveChild();
            Require(active is null || active == document, "The active MainTop document changed during RIP.");
            var root = Value(locator.Refresh(new(main)));
            ProgressWindow? current = null;
            bool waiting = false;
            foreach (var window in Value(Win32ExternalAppWindowLocator.EnumerateWindowsOf(process.ProcessId)))
            {
                var h = window.Handle.Value;
                if (h == main || MatchesBoundPalette(window) || IsPalette(window, root) || !NativeMethods.IsWindow(h)) continue;
                // Minimize can hide an owned dialog before our first sample.
                if (!window.IsVisible && !(window.OwnerHandle.Value == main && window.ClassName == "#32770" &&
                    window.Title == "打印")) continue;
                if (h == fileDialog && window.Title == "指定打印文件名" && monitor.Bound is null &&
                    window.OwnerHandle.Value == main && window.ClassName == "#32770")
                {
                    waiting = true;
                    continue;
                }
                if (window.OwnerHandle.IsNone && window.ClassName != "#32770") continue;
                Require(window.OwnerHandle.Value == main && window.ClassName == "#32770" && window.Title == "打印" &&
                    current is null && Owned(h), $"RIP interrupted by '{window.Title}'.");
                waiting = true;
                var labels = Descendants(h).Where(c => Class(c) == "Static" && Owned(c)).ToArray();
                nint FieldHandle(int id) => labels.SingleOrDefault(c => NativeMethods.GetDlgCtrlID(c) == id);
                nint name = FieldHandle(10700), page = FieldHandle(10701), status = FieldHandle(10703);
                var sample = new ProgressWindow(h, name, page, status, Caption(name), Caption(page), Caption(status));
                bool complete = name != 0 && page != 0 && status != 0 && labels.Any(c => Caption(c) == "正在打印文件");
                if (!NativeMethods.IsWindow(h)) continue;
                if (monitor.Bound is null && (!complete || sample.Name.Length == 0 ||
                    sample.Page.Length == 0 || sample.Status.Length == 0)) continue;
                Require(complete && Owned(h) && NativeMethods.GetWindow(h, NativeMethods.GW_OWNER) == main,
                    "RIP progress controls changed.");
                current = sample;
            }
            bool exists = monitor.Bound is { } bound && NativeMethods.IsWindow(bound.Handle);
            if (exists && monitor.Bound is { } previous)
                Require(Owned(previous.Handle) && Class(previous.Handle) == "#32770" &&
                    NativeMethods.GetWindow(previous.Handle, NativeMethods.GW_OWNER) == main,
                    "RIP window ownership changed.");
            bool ready = active == document && !waiting && !exists && NativeMethods.IsWindowEnabled(main);
            var last = monitor.Last;
            if (monitor.Observe(clock.Elapsed, foreground, minimized, current, exists, ready))
            {
                CheckSession();
                return new(documentName, 1, monitor.Last!, DateTimeOffset.UtcNow, Diagnostics);
            }
            if (monitor.Last != last) DesktopOperationProgress.Step("RipProgress", monitor.Last, refresh: true);
            Thread.Sleep(25);
        }
    }

    public void VerifyReturn(string path)
    {
        CheckSession();
        var root = Value(locator.Refresh(new(main)));
        Require(confirmedStaging == path && root.IsEnabled &&
            !Value(locator.FindTopLevelWindows(process)).Any(w => w.Handle.Value != main &&
                (!w.OwnerHandle.IsNone || w.ClassName == "#32770") && !MatchesBoundPalette(w) && !IsPalette(w, root)),
            "MainTop state changed during PRN verification. 请核对输出。");
    }

    private ExternalWindowRef? alignmentPalette;
    private (nint Handle, int Id, string Class)[] paletteControls = [];

    private void BindAlignmentPalette()
    {
        var root = Value(locator.Refresh(new(main)));
        alignmentPalette = Value(locator.FindOwnedDialogs(process, root)).SingleOrDefault(w => IsPalette(w, root));
        if (alignmentPalette is not null)
            paletteControls = PaletteControls(alignmentPalette);
    }

    private static (nint, int, string)[] PaletteControls(ExternalWindowRef window) =>
        Descendants(window.Handle.Value).Where(h => IsProcessWindow(h, window.OwningProcessId))
            .Order().Select(h => (h, NativeMethods.GetDlgCtrlID(h), Class(h))).ToArray();

    // Windows can hide or disable this modeless palette between EnumWindows and the
    // child reads on minimize. Only the complete, pre-verified control set may survive that change.
    private bool MatchesBoundPalette(ExternalWindowRef window) =>
        alignmentPalette is { } known && window.Handle == known.Handle && window.OwnerHandle == known.OwnerHandle &&
        window.OwningProcessId == known.OwningProcessId && window.Title == known.Title && window.ClassName == known.ClassName &&
        paletteControls.Length == 24 && paletteControls.SequenceEqual(PaletteControls(window));

    private static bool IsPalette(ExternalWindowRef dialog, ExternalWindowRef root) =>
        dialog.OwningProcessId == root.OwningProcessId && dialog.OwnerHandle == root.Handle &&
        dialog is { ClassName: "#32770", Title: "靠齐与分布", IsVisible: true, IsEnabled: true } &&
        HasAlignmentControls(dialog);
}
