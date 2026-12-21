using System.Diagnostics;
using PrintFlow.Infrastructure.Automation;
using PrintFlow.Workflow.Prn;

namespace PrintFlow.Infrastructure.Prn;

internal sealed partial class MaintopDocumentWindow
{
    internal string? ConfirmedOutput { get; private set; }
    internal string? RipStage { get; private set; }
    private readonly Win32ExternalAppWindowLocator locator = new();
    private readonly List<string> focusEvents = [];
    private string observation = "";
    internal string Diagnostics => $"{process.ExecutablePath} PID={process.ProcessId} started={process.StartedUtc:O} main={main:X} " +
        $"{string.Join(" | ", focusEvents)} {observation}";

    internal sealed record ProgressWindow(nint Handle, nint NameField, nint PageField, nint StatusField,
        string Name, string Page, string Status);

    private static string DescribeWindow(ExternalWindowRef w) =>
        $"hwnd={w.Handle.Value:X} pid={w.OwningProcessId} class='{w.ClassName}' title='{w.Title}' owner={w.OwnerHandle.Value:X}";

    internal sealed class RipDocument(int pid, nint handle, string name)
    {
        private TimeSpan? interrupted;
        internal string? FirstInterruption { get; private set; }
        internal string Snapshot { get; private set; } = "";

        internal bool Ready(TimeSpan elapsed, ExternalWindowRef child, nint? active, bool returning)
        {
            Snapshot = $"document {DescribeWindow(child)} expectedHwnd={handle:X} expectedPid={pid} expectedName='{name}' " +
                $"active={active?.ToString("X") ?? "unavailable"} returning={returning} elapsedMs={(long)elapsed.TotalMilliseconds}";
            Require(child.OwningProcessId == pid && child.Handle.Value == handle && child.ClassName == "MainTop_TpfWindow",
                $"MainTop document identity changed. {Snapshot}");
            Require(active == handle || active is null || (returning && active == 0),
                $"Active MainTop document changed. {Snapshot}");
            Require(child.Title.StartsWith(name + " (", StringComparison.OrdinalIgnoreCase) ||
                (returning && child.Title.Length == 0), $"MainTop document title changed. {Snapshot}");

            // A busy MDI client can time out during RIP. It can never prove a return.
            bool ready = active == handle && child.Title.Length != 0;
            if (returning && !ready)
            {
                interrupted ??= elapsed;
                FirstInterruption ??= Snapshot;
            }
            if (interrupted.HasValue && elapsed - interrupted.Value >= TimeSpan.FromSeconds(2))
                throw new TimeoutException($"MainTop document did not stabilise within 2s. {Snapshot}");
            return ready;
        }
    }

    private sealed class StableReturn
    {
        private TimeSpan? since;

        internal bool Observe(TimeSpan elapsed, bool ready)
        {
            if (!ready) since = null;
            else since ??= elapsed;
            return since.HasValue && elapsed - since.Value >= TimeSpan.FromMilliseconds(150);
        }
    }

    // A hidden modal window still exists. Only destruction of the bound progress window
    // followed by return to the same enabled document can end the observation.
    internal sealed class RipMonitor(string documentName)
    {
        internal ProgressWindow? Bound { get; private set; }
        internal string? Last { get; private set; }
        private nint? foreground;
        private bool? minimized;
        private readonly StableReturn returned = new();
        internal int Changes { get; private set; }
        internal string? StartupObservation { get; private set; }
        private ExternalWindowRef? startupSurface;

        // A surface already seen at FILE confirmation may outlive the print dialog.
        // Never count it as progress, a successful return, or a target for automation.
        internal bool SkipNonProgressWindow(ExternalWindowRef window, nint focus)
        {
            // An unrelated top-level window is irrelevant, but losing the owner
            // cannot turn the recorded surface into an unrelated window.
            if (window.OwnerHandle.IsNone && window.ClassName != "#32770")
            {
                Require(startupSurface?.Handle != window.Handle, "RIP auxiliary window lost its owner.");
                return true;
            }
            return IsCompanion(window, focus);
        }

        private bool IsCompanion(ExternalWindowRef window, nint focus) =>
            Bound is { } progress && startupSurface is { } known &&
            window.Handle == known.Handle && window.Handle.Value != progress.Handle &&
            window.Handle.Value != focus && window.OwningProcessId == known.OwningProcessId &&
            window.OwnerHandle == known.OwnerHandle && window.IsVisible &&
            window.ClassName == known.ClassName && window.Title.Length == 0;

        internal bool IsProgressDialog(TimeSpan elapsed, ExternalWindowRef window, int pid, nint main, nint fileDialog)
        {
            string Details() => $"{DescribeWindow(window)} expectedPid={pid} expectedOwner={main:X} " +
                $"fileDialog={fileDialog:X} progress={Bound?.Handle:X} elapsedMs={(long)elapsed.TotalMilliseconds}";
            // The owned, untitled OGL surface seen at FILE handoff can only delay observation.
            // It must never bind as the print dialog or replace an existing progress window.
            bool starting = Bound is null && window.Title.Length == 0;
            if (window.OwningProcessId != pid || window.OwnerHandle.Value != main ||
                (window.ClassName != "#32770" && !(starting && window.ClassName == "OGL_V30_Window")))
                throw new InvalidOperationException($"RIP dialog identity changed. {Details()}");
            if (Bound is null && window.Handle.Value == fileDialog && window.Title == "指定打印文件名") return false;
            // The FILE dialog can lose its caption before the progress dialog is ready.
            // The budget starts at confirmation, never at the most recent blank sample.
            if (starting)
            {
                if (elapsed >= TimeSpan.FromMilliseconds(1500))
                    throw new TimeoutException($"Untitled MainTop dialog at RIP startup. {Details()}");
                if (window.ClassName == "OGL_V30_Window")
                {
                    Require(!window.Handle.IsNone && window.Handle.Value != fileDialog && window.Handle.Value != main &&
                        (startupSurface is null || startupSurface.Handle == window.Handle),
                        $"Unexpected RIP startup surface. {Details()}");
                    startupSurface = window;
                }
                StartupObservation ??= $"Untitled RIP startup: {Details()}";
                return false;
            }
            if (window.Title != "打印")
                throw new InvalidOperationException($"RIP interrupted by unexpected dialog. {Details()}");
            return true;
        }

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
            return returned.Observe(elapsed, Last is not null && current is null && !progressExists && documentReady);
        }
    }

    private RipMonitor? completedMonitor;

    public MaintopRipReadback WaitForRip(string documentName)
    {
        Require(ConfirmedOutput is not null && savedName == documentName && document != 0,
            "Missing verified FILE confirmation.");
        RipStage = "WaitRip";
        var monitor = new RipMonitor(documentName);
        var expected = new RipDocument(process.ProcessId, document, documentName);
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
            observation = $"WaitRip {ConfirmedOutput} elapsedMs={clock.ElapsedMilliseconds} foreground={foreground:X} " +
                $"minimized={minimized} changes={monitor.Changes} progress={monitor.Bound?.Handle:X} last={monitor.Last}";
            CheckWorkstation();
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
                if (monitor.SkipNonProgressWindow(window, foreground)) continue;
                if (!monitor.IsProgressDialog(clock.Elapsed, window, process.ProcessId, main, fileDialog))
                {
                    waiting = true;
                    if (monitor.StartupObservation is { } startup && !focusEvents.Contains(startup)) focusEvents.Add(startup);
                    continue;
                }
                Require(current is null && Owned(h), $"Unexpected RIP progress window. {DescribeWindow(window)}");
                var labels = Descendants(h).Where(c => Class(c) == "Static" && Owned(c)).ToArray();
                nint FieldHandle(int id) => labels.SingleOrDefault(c => NativeMethods.GetDlgCtrlID(c) == id);
                nint name = FieldHandle(10700), page = FieldHandle(10701), status = FieldHandle(10703);
                var sample = new ProgressWindow(h, name, page, status, Caption(name), Caption(page), Caption(status));
                bool complete = name != 0 && page != 0 && status != 0 && labels.Any(c => Caption(c) == "正在打印文件");
                if (!NativeMethods.IsWindow(h)) continue;
                waiting = true;
                if (monitor.Bound is null && (!complete || sample.Name.Length == 0 ||
                    sample.Page.Length == 0 || sample.Status.Length == 0)) continue;
                Require(complete && Owned(h) && NativeMethods.GetWindow(h, NativeMethods.GW_OWNER) == main,
                    $"RIP progress controls changed. {DescribeWindow(window)} name={name:X} page={page:X} status={status:X}");
                current = sample;
            }
            bool exists = monitor.Bound is { } bound && NativeMethods.IsWindow(bound.Handle);
            if (exists && monitor.Bound is { } previous)
                Require(Owned(previous.Handle) && Class(previous.Handle) == "#32770" &&
                    NativeMethods.GetWindow(previous.Handle, NativeMethods.GW_OWNER) == main,
                    "RIP window ownership changed.");
            bool returning = monitor.Last is not null && !waiting && !exists;
            var active = QueryActiveChild(timeoutMs: 100);
            bool ready = ObserveDocument(expected, clock, returning, Value(locator.Refresh(new(document))), active) &&
                returning && NativeMethods.IsWindowEnabled(main);
            var last = monitor.Last;
            if (monitor.Observe(clock.Elapsed, foreground, minimized, current, exists, ready))
            {
                CheckWorkstation();
                completedMonitor = monitor;
                RipStage = "VerifyPrn";
                return new(documentName, 1, monitor.Last!, DateTimeOffset.UtcNow, Diagnostics);
            }
            if (monitor.Last != last) DesktopOperationProgress.Step("RipProgress", monitor.Last, refresh: true);
            Thread.Sleep(25);
        }
    }

    private bool ObserveDocument(RipDocument expected, Stopwatch clock, bool returning, ExternalWindowRef child, nint? active)
    {
        bool ready = expected.Ready(clock.Elapsed, child, active, returning);
        observation += $" {expected.Snapshot}";
        if (expected.FirstInterruption is { } first && !focusEvents.Contains(first)) focusEvents.Add(first);
        return ready;
    }

    // Used only after WaitForRip proved the original active document returned,
    // and the caller verified the exclusive raster and digest. Never bind another MDI child.
    internal sealed class PostRipReturn
    {
        private readonly StableReturn stable = new();
        private bool closed;

        internal bool Observe(TimeSpan elapsed, bool originalReady, nint? active, bool empty)
        {
            if (originalReady)
            {
                Require(!closed, "MainTop document handle was reused after closure.");
                return stable.Observe(elapsed, true);
            }
            Require(active == 0 && empty, "Original MainTop document closed without a verified empty workspace.");
            if (!closed) stable.Observe(elapsed, false);
            closed = true;
            return stable.Observe(elapsed, true);
        }

        internal void Interrupted(TimeSpan elapsed) => stable.Observe(elapsed, false);
    }

    public string VerifyReturn(string path)
    {
        Require(RipStage == "VerifyPrn", "The original document has not completed its verified RIP return.");
        var monitor = completedMonitor ?? throw new InvalidOperationException("Missing RIP monitor.");
        RipStage = "VerifyReturn";
        Require(ConfirmedOutput == path && savedName is not null && document != 0, "Missing verified RIP target.");
        var expected = new RipDocument(process.ProcessId, document, savedName!);
        var stable = new PostRipReturn();
        var clock = Stopwatch.StartNew();
        string rip = observation;
        while (true)
        {
            observation = $"{rip} VerifyReturn elapsedMs={clock.ElapsedMilliseconds}";
            CheckWorkstation();
            var root = Value(locator.Refresh(new(main)));
            Require(root.IsEnabled, "MainTop disabled during PRN verification.");
            var foreground = Foreground();
            var unexpected = Value(locator.FindTopLevelWindows(process)).FirstOrDefault(w => w.Handle.Value != main &&
                !MatchesBoundPalette(w) && !IsPalette(w, root) && !monitor.SkipNonProgressWindow(w, foreground));
            if (unexpected is not null)
                throw new InvalidOperationException($"Unexpected dialog during PRN verification. {DescribeWindow(unexpected)}");
            bool verified;
            var active = QueryActiveChild(timeoutMs: 100);
            var child = locator.Refresh(new(document));
            if (child.IsFailure && !NativeMethods.IsWindow(document))
            {
                // Re-sample after destruction. The first query can still name the closing child.
                active = QueryActiveChild(timeoutMs: 100);
                bool empty = !Descendants(main).Any(h => Class(h) == "MainTop_TpfWindow");
                observation += $" originalClosed={document:X} active={active?.ToString("X") ?? "unknown"} empty={empty}";
                verified = stable.Observe(clock.Elapsed, false, active, empty);
            }
            else if (ObserveDocument(expected, clock, returning: true, Value(child), active))
                verified = stable.Observe(clock.Elapsed, true, document, false);
            else
            {
                stable.Interrupted(clock.Elapsed);
                verified = false;
            }
            if (verified)
            {
                CheckWorkstation();
                RipStage = "RecordRip";
                return Diagnostics;
            }
            Thread.Sleep(25);
        }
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
