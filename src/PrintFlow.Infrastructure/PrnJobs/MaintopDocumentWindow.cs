using System.Diagnostics;
using System.Globalization;
using System.IO;
using PrintFlow.Domain.Results;
using PrintFlow.Infrastructure.Automation;
using PrintFlow.Workflow.Ports;
using PrintFlow.Workflow.Prn;

namespace PrintFlow.Infrastructure.Prn;

/// <summary>Named operations on the fixed MainTop 6.1 Chinese workstation. The MDI child
/// is bound at creation. Dialog ownership, foreground and document are checked at dispatch.</summary>
internal sealed partial class MaintopDocumentWindow(ExternalProcessRef process, nint main,
    IWorkstationAutomationLease lease, CancellationToken token)
{
    private const string Executable = @"D:\MainTop\DTP\dtpw.exe";
    private readonly Win32VerifiedControlSink controls = new();
    private nint document;
    private string? savedName;
    internal string DocumentIdentity { get; private set; } = "";

    internal static MaintopDocumentWindow Connect(IWorkstationAutomationLease lease, CancellationToken token, Connection connection)
    {
        token.ThrowIfCancellationRequested();
        Require(lease.IsActive, "Workstation lease expired.");
        Require(File.Exists(Executable), "未找到蒙泰，请检查工位安装路径。");
        Require(FileVersionInfo.GetVersionInfo(Executable).FileVersion == "6.1.42.2506", "蒙泰版本不匹配，请使用 6.1.42.2506。");
        var (owner, root) = connection.WaitForMain(() => lease.IsActive, token);
        var window = new MaintopDocumentWindow(owner, root.Handle.Value, lease, token);
        window.Guard(root.Handle.Value);
        return window;
    }

    internal static ExternalWindowRef? SelectWorkspaceWindow(int processId, IEnumerable<ExternalWindowRef> roots,
        Func<nint, bool> hasWorkspace)
    {
        var matches = roots.Where(w => w.OwningProcessId == processId && w.IsVisible &&
            !w.Handle.IsNone && w.OwnerHandle.IsNone && w.ClassName == "OGL_V30_Window" && hasWorkspace(w.Handle.Value)).Take(2).ToArray();
        Require(matches.Length <= 1, "发现多个蒙泰工作区，请仅保留一个主窗口后重试。");
        return matches.FirstOrDefault();
    }

    private static (int Clients, int Documents, bool CanCreate) InspectWorkspace(int processId, nint root)
    {
        nint[] clients = VisibleChildren(root, "MDIClient", processId).ToArray();
        return (clients.Length, clients.Sum(c => VisibleChildren(c, "MainTop_TpfWindow", processId).Count()),
            clients.Length == 1 && HasCommand(root, 101, "建立新文件"));
    }

    private static IEnumerable<nint> VisibleChildren(nint parent, string className, int processId) =>
        Descendants(parent).Where(h => NativeMethods.GetWindowLongPtr(h, -8) == parent &&
            NativeMethods.IsWindowVisible(h) && Class(h) == className && IsProcessWindow(h, processId));

    internal void Create(double width, double height)
    {
        var existing = Descendants(main).Where(h => Class(h) == "MainTop_TpfWindow").ToHashSet();
        Require(NativeMethods.IsWindowEnabled(main), "蒙泰主窗口不可用，请先处理弹窗后重试。");
        Menu(101, "建立新文件");
        nint dialog = Dialog("建立新文件");
        Confirm(dialog);
        Wait(() =>
        {
            if (Foreground() != main) return false;
            var active = ActiveChild();
            if (active == 0 || existing.Contains(active) || !Owned(active) ||
                Class(active) != "MainTop_TpfWindow" || !NativeMethods.IsWindowVisible(active)) return false;
            document = active;
            DocumentIdentity = $"{Caption(active)} (PID {process.ProcessId}, HWND {active:X})";
            return true;
        }, "new independent MDI document", dialog);
        SetPaper(width, height);
    }

    internal void SetPaper(double width, double height)
    {
        var panel = Panel("纸张大小:", "应用");
        WriteNumber(main, panel, 10500, width);
        WriteNumber(main, panel, 10501, height);
        for (int id = 10502; id <= 10505; id++)
            if (Number(panel, id, "mm") != 0) WriteNumber(main, panel, id, 0);
        Apply(panel);
        var output = Panel("缩放比例:", "自动缩放");
        double actualWidth = Number(output, 10504, "mm"), actualHeight = Number(output, 10505, "mm");
        Require(actualWidth == width && actualHeight == height,
            $"Requested {width} x {height} mm paper, MainTop reports {actualWidth} x {actualHeight} mm.");
    }

    internal void ImportAndPlace(PrnJobInput input, PrnPlacement p)
    {
        CheckDocument();
        Menu(110, "载入图片");
        nint dialog = Dialog("取图片文件");
        FileName(dialog, input.Path);
        WaitForImport(dialog);
        var panel = Panel("横坐标:", "应用");
        Require(Math.Abs(Number(panel, 10502, "mm") - input.Geometry.WidthMm) < 0.0001 &&
            Math.Abs(Number(panel, 10503, "mm") - input.Geometry.HeightMm) < 0.0001,
            "Imported object dimensions differ from its approved full TIFF canvas.");
        if (Number(panel, 10504, "°") != p.RotationDegrees)
        {
            WriteNumber(main, panel, 10504, p.RotationDegrees, "°");
            Apply(panel);
            Require(Number(panel, 10504, "°") == p.RotationDegrees, "Rotation was not applied.");
        }
        double anchor = MaintopLayoutReadback.AnchorY(p);
        if (p.RotationDegrees == 90 &&
            (Number(panel, 10500, "mm") != p.XMm || Number(panel, 10501, "mm") != anchor))
        {
            // Ctrl+G wraps this one rotated TIFF in an unrotated outer frame. The
            // group's top-left and displayed width/height now use page coordinates.
            double originalWidth = Number(panel, 10502, "mm"), originalHeight = Number(panel, 10503, "mm");
            Menu(300, "成组");
            Wait(() => Number(panel, 10504, "°") == 0 && Number(panel, 10502, "mm") == originalHeight &&
                Number(panel, 10503, "mm") == originalWidth, "zero-degree group around the selected rotated TIFF");
            WriteNumber(main, panel, 10500, p.XMm);
            WriteNumber(main, panel, 10501, Math.Round(anchor - originalWidth, 4));
            Apply(panel);
            Menu(301, "解组");
            Wait(() => Number(panel, 10504, "°") == 90, "positioned TIFF after ungrouping");
        }
        else if (p.RotationDegrees == 0)
        {
            WriteNumber(main, panel, 10500, p.XMm);
            WriteNumber(main, panel, 10501, anchor);
            Apply(panel);
        }
        double x = Number(panel, 10500, "mm"), y = Number(panel, 10501, "mm"), angle = Number(panel, 10504, "°");
        Require(x == p.XMm && y == anchor && angle == p.RotationDegrees,
            $"Expected anchor ({p.XMm}, {anchor}) at {p.RotationDegrees} degrees, measured ({x}, {y}) at {angle}.");
    }

    private void WaitForImport(nint fileDialog)
    {
        nint confirmed = 0;
        Wait(() =>
        {
            nint fg = Foreground();
            if (fg == main) return confirmed != 0 && NativeMethods.IsWindowEnabled(main);
            if (fg == fileDialog || fg == confirmed) return false;
            Guard(fg);
            if (!NativeMethods.IsWindowVisible(fg)) return false;
            if (Caption(fg) == "载入图片")
            {
                var frame = Control(fg, 10101, "Button");
                Require(Caption(frame.Handle.Value) == "载到新栏框中", "Could not identify the new-frame option.");
                Guard(fg);
                Value(controls.Press(process, frame));
                Require(NativeMethods.SendControlMessage(frame.Handle.Value, 0x00F0, 0, 0) == 1,
                    "MainTop did not select a new frame for this copy.");
            }
            else
            {
                Require(Caption(fg) == "载入图片设定", $"Unexpected MainTop import dialog '{Caption(fg)}'.");
                var fit = Control(fg, 400, "ComboBox");
                Require(Value(controls.ReadText(process, fit)) == "不调整", "MainTop is configured to resize the imported image.");
            }
            Confirm(fg);
            confirmed = fg;
            return false;
        }, "full-canvas import", fileDialog, allowImportDialog: true);
    }

    internal void SaveAs(string path)
    {
        Require(!File.Exists(path), "The layout document already exists.");
        Menu(104, "存入指定文件");
        nint dialog = Dialog("存入指定文件");
        FileName(dialog, path);
        string name = Path.GetFileName(path);
        Wait(() => Foreground() == main && ActiveChild() == document && HasName(document, name) && File.Exists(path),
            "freshly saved job document", dialog);
        savedName = name;
        DocumentIdentity = $"{name} (PID {process.ProcessId}, HWND {document:X})";
        CheckDocument();
    }

    internal void CheckDocument() => Guard(main);

    internal void VerifyReselectedObjects(IReadOnlyList<MainTopObjectReadback> objects)
    {
        var panel = Panel("横坐标:", "应用");
        var remaining = objects.ToDictionary(o => (o.XMm, o.YMm));
        CheckDocument();
        System.Windows.Automation.AutomationElement.FromHandle(document).SetFocus();
        for (int i = 0; i < objects.Count; i++)
        {
            CheckDocument();
            // MainTop's documented Tab command cycles the active drawing's selection.
            // Address the bound MDI child directly so no keystroke can reach another app.
            NativeMethods.SendControlMessage(document, 0x0100, 9, 1);
            NativeMethods.SendControlMessage(document, 0x0101, 9, unchecked((int)0xC0000001));
            double x = Number(panel, 10500, "mm"), y = Number(panel, 10501, "mm");
            Require(remaining.Remove((x, y), out var match) && Number(panel, 10504, "°") == match.RotationDegrees &&
                Number(panel, 10502, "mm") == match.PanelWidthMm && Number(panel, 10503, "mm") == match.PanelHeightMm,
                $"Reselected MainTop object at ({x}, {y}) differs from the saved page.");
        }
        CheckDocument();
    }

    private nint Panel(string marker, string button)
    {
        CheckDocument();
        var panels = Descendants(main).Where(h => Class(h) == "#32770" && NativeMethods.IsWindowVisible(h))
            .Where(h =>
            {
                var local = Descendants(h).Where(c => NativeMethods.GetWindowLongPtr(c, -8) == h).ToArray();
                return local.Any(c => Class(c) == "Static" && Caption(c) == marker) &&
                    local.Any(c => Class(c) == "Button" && Caption(c) == button);
            }).ToArray();
        Require(panels.Length == 1, $"Expected one MainTop panel containing '{marker}' and '{button}'.");
        return panels[0];
    }

    private static bool HasCommand(nint root, uint id, string caption)
    {
        var buf = new ushort[256];
        int n = NativeMethods.GetMenuString(NativeMethods.GetMenu(root), id, buf, buf.Length, 0);
        return n > 0 && Decode(buf, n).Split('&', '\t')[0] == caption;
    }

    private void Menu(uint id, string caption)
    {
        Guard(main);
        Require(HasCommand(main, id, caption), $"Unrecognised MainTop command '{caption}'.");
        Guard(main);
        Require(NativeMethods.PostMaintopCommand(main, 0x0111, (nint)id, 0), $"Could not dispatch '{caption}'.");
    }

    internal static bool MatchesDialog(string title, string windowClass, string caption)
    {
        // Cold start can put an untitled owned window in front while New is opening.
        // Keep observing within Wait's deadline. Never dispatch to the blank window.
        if (title == "建立新文件" && caption.Length == 0) return false;
        Require(windowClass == "#32770" && caption == title, $"Expected '{title}', found '{caption}' ({windowClass}).");
        return true;
    }

    private nint Dialog(string title)
    {
        nint dialog = 0;
        Wait(() =>
        {
            nint fg = Foreground();
            if (fg == main) return false;
            if (!GuardObservedWindow(fg)) return false;
            if (!MatchesDialog(title, Class(fg), Caption(fg))) return false;
            if (!NativeMethods.IsWindowVisible(fg) || !Descendants(fg).Any(h =>
                NativeMethods.GetDlgCtrlID(h) == 1 && Class(h) == "Button" && NativeMethods.IsWindowVisible(h) &&
                NativeMethods.IsWindowEnabled(h))) return false;
            dialog = fg;
            return true;
        }, title, allowImportDialog: true);
        return dialog;
    }

    private void FileName(nint dialog, string path)
    {
        var field = Control(dialog, 1152, "Edit");
        Guard(dialog);
        Value(controls.WriteText(process, field, path));
        Require(Value(controls.ReadText(process, field)) == path, "File path readback differs.");
        Confirm(dialog);
    }

    private void Confirm(nint dialog) => Press(dialog, Control(dialog, 1, "Button").Handle.Value);

    private void Press(nint foreground, nint button, nint dialogOwner = 0)
    {
        Guard(foreground, dialogOwner);
        Require(Owned(button) && NativeMethods.IsWindowVisible(button) && NativeMethods.IsWindowEnabled(button) &&
            Class(button) == "Button" && Descendants(foreground).Contains(button), "Button is no longer actionable.");
        Require(NativeMethods.PostMaintopCommand(button, 0x00F5, 0, 0), "Could not press the verified MainTop button.");
    }

    private void Apply(nint panel)
    {
        var button = Control(panel, 1, "Button");
        Guard(main);
        System.Windows.Automation.AutomationElement.FromHandle(button.Handle.Value).SetFocus();
        Guard(main);
        Value(controls.Press(process, button));
        Guard(main);
    }

    private void WriteNumber(nint foreground, nint panel, int id, double value, string unit = "mm")
    {
        var field = Control(panel, id, "Edit");
        string text = value.ToString("0.####", CultureInfo.InvariantCulture) + unit;
        Guard(foreground);
        System.Windows.Automation.AutomationElement.FromHandle(field.Handle.Value).SetFocus();
        Guard(foreground);
        Value(controls.WriteText(process, field, text));
        Require(Value(controls.ReadText(process, field)) == text, $"MainTop field {id} did not accept {text}.");
    }

    private double Number(nint panel, int id, string unit)
    {
        Guard(main);
        string text = Value(controls.ReadText(process, Control(panel, id, "Edit"))).Trim();
        Require(text.EndsWith(unit, StringComparison.Ordinal) &&
            double.TryParse(text[..^unit.Length], NumberStyles.Number, CultureInfo.InvariantCulture, out _),
            $"Expected {unit} in MainTop field {id}, got '{text}'.");
        return double.Parse(text[..^unit.Length], CultureInfo.InvariantCulture);
    }

    private VerifiedControlRef Control(nint host, int id, string type) =>
        Value(controls.Locate(process, new WindowHandle(host), id, type));

    private void Wait(Func<bool> ready, string what, nint previous = 0, bool allowImportDialog = false)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < TimeSpan.FromSeconds(25))
        {
            nint fg = Foreground();
            if (!GuardObservedWindow(fg)) { Thread.Sleep(10); continue; }
            Require(fg == main || fg == previous || allowImportDialog, $"Unexpected dialog '{Caption(fg)}' while waiting for {what}.");
            if (ready()) return;
            Thread.Sleep(40);
        }
        throw new TimeoutException($"Timed out waiting for {what}.");
    }

    private nint ActiveChild()
    {
        var mdi = VisibleChildren(main, "MDIClient", process.ProcessId).Single();
        return NativeMethods.SendControlMessage(mdi, 0x0229, 0, 0); // WM_MDIGETACTIVE
    }

    // A modal HWND may disappear between polling the foreground and querying its
    // owner. Retry observation only. Every dispatch still checks the exact live target.
    private bool GuardObservedWindow(nint observed)
    {
        try { Guard(observed); return true; }
        catch (InvalidOperationException) when (observed != 0 && !NativeMethods.IsWindow(observed))
        {
            return false;
        }
    }
    private void Guard(nint expected, nint dialogOwner = 0)
    {
        token.ThrowIfCancellationRequested();
        Require(lease.IsActive && Owned(main) && Class(main) == "OGL_V30_Window", "Lost MainTop workstation ownership.");
        nint actual = Foreground();
        VerifyTarget(expected, actual, document, document == 0 ? 0 : ActiveChild());
        Require(Owned(expected) &&
            (expected == main || NativeMethods.GetWindow(expected, NativeMethods.GW_OWNER) == (dialogOwner == 0 ? main : dialogOwner)),
            $"Unexpected MainTop ownership for {Class(expected)} {Caption(expected)} ({expected:X}), owner {NativeMethods.GetWindow(expected, NativeMethods.GW_OWNER):X}, expected {(dialogOwner == 0 ? main : dialogOwner):X}.");
        if (document != 0)
            Require(Owned(document) && Class(document) == "MainTop_TpfWindow" &&
                (savedName is null || HasName(document, savedName)), "The active MainTop document changed.");
    }

    internal static void VerifyTarget(nint expectedForeground, nint foreground, nint expectedDocument, nint activeDocument)
    {
        Require(expectedForeground != 0 && foreground == expectedForeground, "Lost focus on the expected MainTop window.");
        Require(expectedDocument == 0 || activeDocument == expectedDocument, "The active MainTop document changed.");
    }

    private bool Owned(nint h) => IsProcessWindow(h, process.ProcessId);

    private static bool IsProcessWindow(nint h, int processId)
    {
        NativeMethods.GetWindowThreadProcessId(h, out uint pid);
        return pid == processId;
    }

    private static bool HasName(nint h, string name) =>
        Caption(h).StartsWith(name + " (", StringComparison.OrdinalIgnoreCase);
    // UIA can place the foreground on a child edit/button. GA_ROOT preserves modal
    // dialogs as separate roots and never follows their owner back to the main window.
    private static nint Foreground() => NativeMethods.GetAncestor(NativeMethods.GetForegroundWindow(), 2);
    private static List<nint> Descendants(nint host)
    {
        List<nint> result = [];
        NativeMethods.EnumChildWindows(host, (h, _) => { result.Add(h); return true; }, 0);
        return result;
    }

    private static string Caption(nint h)
    {
        var b = new ushort[512];
        return Decode(b, NativeMethods.GetWindowText(h, b, b.Length));
    }

    private static string Class(nint h)
    {
        var b = new ushort[256];
        return Decode(b, NativeMethods.GetClassName(h, b, b.Length));
    }

    private static string Decode(ushort[] b, int n) => new(System.Runtime.InteropServices.MemoryMarshal.Cast<ushort, char>(b.AsSpan(0, n)));
    private static T Value<T>(OperationResult<T> result) => result.IsSuccess ? result.Value :
        throw new InvalidOperationException(result.Failure.TechnicalDetail);
    private static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }
}
