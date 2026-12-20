using System.Globalization;
using System.IO;
using PrintFlow.Infrastructure.Automation;

namespace PrintFlow.Infrastructure.Prn;

internal sealed partial class MaintopDocumentWindow
{
    // Only observation and activation are retried. Create and all document commands
    // run after this object hands off a single verified foreground workspace.
    internal sealed class Connection(IExternalAppWindowLocator locator,
        Func<int, nint, (int Clients, int Documents, bool CanCreate)> inspect, Func<ExternalWindowRef, bool> hasAlignmentControls,
        TimeProvider clock, Action pause)
    {
        internal Connection() : this(new Win32ExternalAppWindowLocator(), InspectWorkspace, HasAlignmentControls,
            TimeProvider.System, () => Thread.Sleep(100)) { }

        private ExternalProcessRef? observedProcess;
        private ExternalWindowRef? captureTarget;
        private readonly Dictionary<string, string> diagnostics = [];

        private string stage = "MaintopMain";

        internal (ExternalProcessRef Process, ExternalWindowRef Main) WaitForMain(Func<bool> active, CancellationToken token)
        {
            void CheckAccess()
            {
                token.ThrowIfCancellationRequested();
                Require(active(), "蒙泰工位控制权已失效，请重试。");
            }

            CheckAccess();
            var start = clock.GetTimestamp();
            var instances = Snapshot();
            // A launcher can coexist briefly with its child. Never pick one or launch
            // a third process while the initial census is ambiguous.
            if (instances.Count > 1)
            {
                while (instances.Count != 1 && clock.GetElapsedTime(start) < TimeSpan.FromSeconds(2))
                {
                    pause();
                    CheckAccess();
                    instances = Snapshot();
                }
                Require(instances.Count == 1, "检测到多个蒙泰进程，请仅保留一个实例后重试。");
            }
            var owner = instances.SingleOrDefault() ?? Value(locator.Launch(Executable));
            TimeSpan? missingSince = null;
            bool ConfirmProcess(TimeSpan now)
            {
                var current = FindSingleProcess();
                if (current is null)
                {
                    missingSince ??= now;
                    Require(now - missingSince.Value < TimeSpan.FromSeconds(2), "无法核实蒙泰进程，请检查后重试。");
                    return false;
                }
                Require(current.ProcessId == owner.ProcessId && current.StartedUtc == owner.StartedUtc &&
                    string.Equals(Path.GetFullPath(current.ExecutablePath), Path.GetFullPath(owner.ExecutablePath),
                        StringComparison.OrdinalIgnoreCase), "蒙泰进程已发生变化，请检查后重试。");
                missingSince = null;
                return true;
            }
            bool rebound = false;
            TimeSpan? exitedAt = null;
            TimeSpan? activatedAt = null;
            WindowHandle activated = WindowHandle.None;
            while (clock.GetElapsedTime(start) < TimeSpan.FromSeconds(90))
            {
                CheckAccess();
                var elapsed = clock.GetElapsedTime(start);
                diagnostics["elapsedMs"] = ((long)elapsed.TotalMilliseconds).ToString(CultureInfo.InvariantCulture);
                observedProcess = owner;
                diagnostics["process"] = $"{owner.ProcessId} @ {owner.StartedUtc:O}";
                if (!locator.IsAlive(owner))
                {
                    stage = "MaintopRestart";
                    captureTarget = null;
                    exitedAt ??= elapsed;
                    Require(!rebound && elapsed - exitedAt.Value < TimeSpan.FromSeconds(3),
                        "蒙泰进程已退出，请重新打开蒙泰后重试。");
                    var replacement = FindSingleProcess();
                    if (replacement is not null && replacement != owner && locator.IsAlive(replacement))
                    {
                        diagnostics["previousProcess"] = diagnostics["process"];
                        owner = replacement;
                        missingSince = null;
                        rebound = true;
                        activatedAt = null;
                    }
                }
                else if (ObserveWorkspace(owner) is { } root)
                {
                    stage = "MaintopForeground";
                    CheckAccess();
                    if (activatedAt is null)
                    {
                        if (!locator.IsAlive(owner)) continue;
                        if (!ConfirmProcess(elapsed)) { pause(); continue; }
                        CheckAccess();
                        Value(locator.Activate(root));
                        activated = root.Handle;
                        activatedAt = elapsed;
                        // Restore/activation can surface a modal dialog. Recheck before handing off.
                        continue;
                    }

                    Require(activated == root.Handle, "蒙泰主窗口已变化，请确认后重试。");
                    var foreground = Value(locator.ReadForeground());
                    if (foreground.ProcessId == owner.ProcessId && foreground.Handle == activated &&
                        !root.IsMinimised && locator.IsAlive(owner))
                    {
                        if (!ConfirmProcess(elapsed)) { pause(); continue; }
                        CheckAccess();
                        return (owner, root);
                    }
                    Require(elapsed - activatedAt.Value < TimeSpan.FromSeconds(5),
                        "蒙泰主窗口未能进入前台，请切换到蒙泰并处理弹窗后重试。");
                }

                DesktopOperationProgress.Step(stage, ((int)elapsed.TotalSeconds).ToString(CultureInfo.InvariantCulture), refresh: true);
                pause();
            }

            throw new TimeoutException(stage switch
            {
                "MaintopWorkspace" => "等待蒙泰工作区超时，请检查主窗口及启动弹窗后重试。",
                "MaintopRestart" => "蒙泰进程已退出，请重新打开蒙泰后重试。",
                "MaintopForeground" => "蒙泰主窗口未能进入前台，请切换到蒙泰后重试。",
                _ => "等待蒙泰主窗口超时，请确认蒙泰已正常启动后重试。"
            });
        }

        private IReadOnlyList<ExternalProcessRef> Snapshot()
        {
            var processes = Value(locator.FindProcessesByExecutable(Executable));
            diagnostics["observedProcesses"] = processes.Count == 0 ? "none" :
                string.Join(" | ", processes.Select(p => $"{p.ProcessId} @ {p.StartedUtc:O} {p.ExecutablePath}"));
            return processes;
        }

        private ExternalProcessRef? FindSingleProcess()
        {
            var processes = Snapshot();
            Require(processes.Count <= 1, "检测到多个蒙泰进程，请仅保留一个实例后重试。");
            return processes.SingleOrDefault();
        }

        private ExternalWindowRef? ObserveWorkspace(ExternalProcessRef owner)
        {
            stage = "MaintopMain";
            var roots = Value(locator.FindTopLevelWindows(owner));
            diagnostics["windows"] = string.Join(" | ", roots.Select(Describe));
            diagnostics.Remove("dialogs");
            diagnostics.Remove("workspace");
            captureTarget = null;
            // A workspace can be empty. Only Create may bind a newly created MDI document.
            bool ready = false;
            var root = SelectWorkspaceWindow(owner.ProcessId, roots, handle =>
            {
                stage = "MaintopWorkspace";
                var (clients, documents, canCreate) = inspect(owner.ProcessId, handle);
                if (clients > 0 || !diagnostics.ContainsKey("workspace"))
                    diagnostics["workspace"] = $"0x{handle:X} MDIClient={clients} MainTop_TpfWindow={documents} create={canCreate}";
                Require(clients <= 1, "蒙泰主窗口包含多个工作区，请检查后重试。");
                if (clients == 1) ready = canCreate;
                return clients == 1;
            });
            if (root is null)
            {
                captureTarget = roots.FirstOrDefault(w => w.OwningProcessId == owner.ProcessId &&
                    w.OwnerHandle.IsNone && w.ClassName == "OGL_V30_Window");
                var startup = roots.FirstOrDefault(w => w.OwningProcessId == owner.ProcessId &&
                    w.IsVisible && w.ClassName == "#32770" && !IsAlignmentPalette(w, captureTarget));
                if (startup is not null) Block(startup);
                return null;
            }

            captureTarget = root;
            stage = "MaintopDialogs";
            var dialogs = Value(locator.FindOwnedDialogs(owner, root));
            diagnostics["dialogs"] = string.Join(" | ", dialogs.Select(Describe));
            foreach (var dialog in dialogs)
            {
                if (IsAlignmentPalette(dialog, root)) continue;
                Block(dialog);
            }
            Require(root.IsEnabled, "蒙泰主窗口不可用，请先处理弹窗后重试。");
            stage = "MaintopWorkspace";
            return ready ? root : null;
        }

        private bool IsAlignmentPalette(ExternalWindowRef dialog, ExternalWindowRef? root) =>
            root is not null && dialog.OwningProcessId == root.OwningProcessId && dialog.OwnerHandle == root.Handle &&
            dialog is { ClassName: "#32770", Title: "靠齐与分布", IsVisible: true, IsEnabled: true } &&
            hasAlignmentControls(dialog);

        private void Block(ExternalWindowRef dialog)
        {
            captureTarget = dialog;
            string title = string.IsNullOrWhiteSpace(dialog.Title) ? dialog.ClassName : dialog.Title;
            throw new InvalidOperationException($"蒙泰存在弹窗「{title}」，请处理后重试。");
        }

        private static string Describe(ExternalWindowRef w) =>
            $"{w.Handle} {w.ClassName} owner={w.OwnerHandle} enabled={w.IsEnabled} minimised={w.IsMinimised}";

        internal void RecordFailure(Dictionary<string, string> context, IAutomationEvidenceSink? evidence)
        {
            context["waitStage"] = stage;
            foreach (var item in diagnostics) context[item.Key] = item.Value;
            if (evidence is null || observedProcess is not { } owner || captureTarget is not { } target ||
                target.OwningProcessId != owner.ProcessId) return;
            try
            {
                var current = locator.Refresh(target.Handle);
                if (current.IsFailure || !current.Value.IsVisible || current.Value.OwningProcessId != owner.ProcessId ||
                    current.Value.ClassName != target.ClassName || current.Value.OwnerHandle != target.OwnerHandle ||
                    !locator.IsAlive(owner)) return;
                var capture = evidence.CaptureWindow(current.Value, "maintop-connect");
                if (capture.IsSuccess) context["screenshotPath"] = capture.Value.AbsolutePath;
                else context["captureFailure"] = capture.Failure.TechnicalDetail;
            }
            catch (Exception error)
            {
                // Diagnostics must never replace the original failure.
                context["captureFailure"] = error.Message;
            }
        }
    }

    // Fixed MainTop 6.1 palette. A matching caption alone must never exempt a dialog.
    private static bool HasAlignmentControls(ExternalWindowRef dialog)
    {
        var controls = Descendants(dialog.Handle.Value);
        return controls.Count == 24 && controls.All(h => IsProcessWindow(h, dialog.OwningProcessId)) &&
            VisibleChildren(dialog.Handle.Value, "Edit", dialog.OwningProcessId)
                .Select(NativeMethods.GetDlgCtrlID).ToHashSet().SetEquals([101, 102]) &&
            VisibleChildren(dialog.Handle.Value, "145_OGL", dialog.OwningProcessId)
                .Select(NativeMethods.GetDlgCtrlID).ToHashSet().SetEquals(
                    [20100, 20101, 20102, 20103, 20104, 20105, 20106, 20107, 20108, 20109, 20110, 20112,
                     20120, 20121, 20122, 20123, 20124, 20125, 20126, 20127, 20128, 20129]);
    }
}
