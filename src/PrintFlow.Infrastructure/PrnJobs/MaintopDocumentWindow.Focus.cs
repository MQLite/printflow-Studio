using System.Diagnostics;
using System.Runtime.CompilerServices;
using PrintFlow.Infrastructure.Automation;

namespace PrintFlow.Infrastructure.Prn;

internal sealed partial class MaintopDocumentWindow
{
    private void CheckWorkstation()
    {
        token.ThrowIfCancellationRequested();
        Require(lease.IsActive, "蒙泰工位控制权已失效，请检查后重试。");
        Require(locator.IsAlive(process), $"蒙泰进程已退出或无法核实 (PID {process.ProcessId})，请检查蒙泰是否崩溃。");
        Require(string.Equals(process.ExecutablePath, Executable, StringComparison.OrdinalIgnoreCase) &&
            Owned(main) && Class(main) == "OGL_V30_Window", $"蒙泰主窗口身份已变化 (HWND {main:X})，已停止操作。");
    }

    private void CheckSession()
    {
        CheckWorkstation();
        if (document != 0)
            Require(Owned(document) && Class(document) == "MainTop_TpfWindow" && ActiveChild() == document &&
                (savedName is null || HasName(document, savedName)), "The active MainTop document changed.");
    }

    internal sealed class FocusRecovery
    {
        internal int Activations { get; private set; }

        // Returning to the main window can leave the caret on the document. Only
        // repeat the focus request, never the edit, Apply or submission.
        internal static void WaitForControlFocus(Func<bool> verifyAndRecover, Func<bool> focused, Action setFocus)
        {
            verifyAndRecover();
            setFocus();
            var clock = Stopwatch.StartNew();
            bool retried = false;
            while (true)
            {
                bool recovered = verifyAndRecover();
                if (focused()) return;
                if (recovered && !retried)
                {
                    retried = true;
                    setFocus();
                    clock.Restart();
                }
                if (clock.ElapsedMilliseconds >= 2000)
                    throw new TimeoutException("蒙泰控件未获得焦点，请核对当前步骤，未重复提交。");
                Thread.Sleep(20);
            }
        }

        internal void Wait(Func<bool> focused, Action verify, Action activate, Func<long> elapsed, Action pause)
        {
            var start = elapsed();
            while (true)
            {
                verify();
                if (focused()) return;
                long waited = elapsed() - start;
                Require(waited < 2500, "蒙泰未恢复前台，请核对当前步骤，未重复提交。");
                if (waited >= 500 && Activations == 0)
                {
                    verify();
                    if (focused()) return;
                    Activations++;
                    activate();
                }
                pause();
            }
        }
    }

    internal static void VerifyRecoveryTarget(ExternalProcessRef owner, ExternalWindowRef expected,
        ExternalWindowRef current)
    {
        Require(current.OwningProcessId == owner.ProcessId && current.Handle == expected.Handle &&
            current.OwnerHandle == expected.OwnerHandle && current.ClassName == expected.ClassName &&
            current.Title == expected.Title && current.IsVisible && current.IsEnabled,
            "MainTop recovery target changed.");
    }

    private readonly FocusRecovery recovery = new();

    private bool Guard(nint expected, nint dialogOwner = 0, [CallerMemberName] string step = "")
    {
        CheckSession();
        void VerifyOwner()
        {
            Require(expected != 0 && Owned(expected) && (expected == main ||
                NativeMethods.GetWindow(expected, NativeMethods.GW_OWNER) == (dialogOwner == 0 ? main : dialogOwner)),
                "Unexpected MainTop ownership. 请核对当前窗口。");
        }
        VerifyOwner();
        if (Foreground() == expected) return false;
        var clock = Stopwatch.StartNew();
        var original = Value(locator.Refresh(new(expected)));
        string outcome = "stopped";
        try
        {
            void Recheck()
            {
                CheckSession();
                VerifyOwner();
                VerifyRecoveryTarget(process, original, Value(locator.Refresh(new(expected))));
                var root = Value(locator.Refresh(new(main)));
                foreach (var candidate in Value(locator.FindTopLevelWindows(process)))
                {
                    var h = candidate.Handle.Value;
                    if (h == main || h == expected || IsPalette(candidate, root) ||
                        (candidate.OwnerHandle.IsNone && candidate.ClassName != "#32770")) continue;
                    Require(!candidate.IsEnabled && (h == dialogOwner || NativeMethods.GetWindow(dialogOwner,
                        NativeMethods.GW_OWNER) == h), "Unexpected MainTop dialog during focus recovery.");
                }
            }
            recovery.Wait(() => Foreground() == expected, Recheck, () =>
            {
                var target = Value(locator.Refresh(new(expected)));
                VerifyRecoveryTarget(process, original, target);
                CheckSession();
                VerifyOwner();
                if (Foreground() != expected) Value(locator.Activate(target));
            }, () => clock.ElapsedMilliseconds, () => Thread.Sleep(40));
            Recheck();
            VerifyTarget(expected, Foreground(), document, document == 0 ? 0 : ActiveChild());
            outcome = "verified";
            return true;
        }
        finally
        {
            focusEvents.Add($"{step} hwnd={expected:X} waitMs={clock.ElapsedMilliseconds} activations={recovery.Activations} {outcome}");
        }
    }

    // A posted command is never reissued. While awaiting its result, only recover the
    // specific next dialog or the original workspace, never an arbitrary foreground HWND.
    private nint AwaitedWindow(string step, nint previous = 0, nint parent = 0)
    {
        var fg = Foreground();
        if (Owned(fg)) return fg;
        CheckSession();
        var root = Value(locator.Refresh(new(main)));
        var dialogs = Value(locator.FindTopLevelWindows(process)).Where(w => w.Handle.Value != main &&
            w.IsEnabled && (!w.OwnerHandle.IsNone || w.ClassName == "#32770") && !IsPalette(w, root)).ToArray();
        if (dialogs.Length == 0)
        {
            if (!root.IsEnabled) return 0;
            if (parent != 0) return 0;
            Guard(main, step: step);
            return main;
        }
        var dialog = dialogs.Single();
        if (dialog.Handle.Value == previous || (step == "建立新文件" && dialog.Title.Length == 0)) return 0;
        bool import = step == "full-canvas import" && dialog.Title is "载入图片" or "载入图片设定";
        Require(dialog.ClassName == "#32770" && (dialog.Title == step || import) &&
            dialog.OwnerHandle.Value == (parent == 0 ? main : parent), "Unexpected MainTop dialog while waiting for " + step);
        Guard(dialog.Handle.Value, parent, step);
        return dialog.Handle.Value;
    }
}
