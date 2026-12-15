using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using PrintFlow.Infrastructure.Automation;
using PrintFlow.Workflow.Prn;

namespace PrintFlow.Infrastructure.Prn;

internal sealed partial class MaintopDocumentWindow : IMaintopFileWindow
{
    private nint fileDialog;

    public MaintopPrintSettings ReadSettings(MaintopLayoutEvidence page)
    {
        CheckDocument();
        Menu(141, "打印机设定");
        nint setup = Dialog("打印机设定");
        string device = Field(setup, 10700, "Static");
        Require(device == "#HS 3200 DTF", $"Unexpected default device '{device}'.");
        NamedButton(setup, 100, "设定打印机...");
        nint driver = ChildDialog(setup, "HS 3200 DTF");
        string quality = Field(driver, 400, "ComboBox", direct: true);
        string port = Field(driver, 402, "ComboBox");
        Require(Field(driver, 401, "ComboBox") == "自动纸张" &&
            Field(Direct(driver, 300, "ListBox").Handle.Value, 400, "ComboBox") == "CMYK" &&
            Checked(driver, 10000, "印彩色"), "Unexpected driver paper or colour settings.");

        // Owner-drawn media, black-ink and white-channel rows have no text provider.
        // Match the rendered glyphs from the fixed workstation. Different UI metrics
        // or unreadable pixels require review, and these rectangles never receive input.
        MatchRows(driver, 18, 175, 273, 43, "40CB0E78CA5EBEFF0FDA5CB05875F574C032D28B70CF41A869D49C8681660FD7", "media");
        NamedButton(driver, 107, "白墨设定...", setup);
        nint white = ChildDialog(driver, "白墨设定");
        Require(Field(white, 400, "ComboBox") == "白彩同出" && Field(white, 10500, "Edit") == "2",
            "Unexpected white ink mode or channel count.");
        MatchRows(white, 12, 31, 218, 62, "C2C0645D461EEBF3B22A28B892F82E95156E5C1A5B2EBC31CC2FC59D0396929D", "white ink shrink");
        MatchRows(white, 265, 9, 368, 60, "AB17EEDD4B48EF47E1C07B13AE6DDBC0B0F8792952453DCC9A5607463AB02B13", "white ink channels");
        DismissSettings(white, driver, setup);
        DismissSettings(driver, setup, main);
        DismissSettings(setup, main, 0);

        VerifyReselectedObjects(page.Objects);
        var output = Panel("缩放比例:", "自动缩放");
        Require(Number(output, 10504, "mm") == page.PageWidthMm && Number(output, 10505, "mm") == page.PageHeightMm &&
            !Checked(output, 10002, "印成阴片") && !Checked(output, 10004, "倒印"), "Output page or orientation changed.");
        return new(device[1..], port, quality, "V720x2400_DTF_8pass", "W1 spot", Checked(output, 10001, "印成镜像"),
            Number(output, 10503, ""), Number(output, 10502, ""));
    }

    public void SelectFile(string path)
    {
        // The separately measured file-only command (841) never dispatches Print (842).
        CheckDocument();
        var target = Control(main, 841, "OGL_V30_Window");
        Require(Caption(target.Handle.Value) == "打印到文件", "File output command changed.");
        Value(controls.VerifyActionable(process, target));
        Guard(main);
        const int pointInsideButton = 0x00050005;
        Require(NativeMethods.PostMaintopCommand(target.Handle.Value, 0x0201, 1, pointInsideButton) &&
            NativeMethods.PostMaintopCommand(target.Handle.Value, 0x0202, 0, pointInsideButton), "File command failed.");
        fileDialog = Dialog("指定打印文件名");
        Require(Field(fileDialog, 1136, "ComboBox") == "*.prn", "Unexpected file type.");
        var field = Control(fileDialog, 1152, "Edit");
        Guard(fileDialog);
        Value(controls.WriteText(process, field, path));
    }

    public void ConfirmFile(string path)
    {
        Guard(fileDialog);
        Require(Caption(fileDialog) == "指定打印文件名" && Field(fileDialog, 1136, "ComboBox") == "*.prn" &&
            Field(fileDialog, 1152, "Edit") == path, "Output dialog, file type or staging path changed.");
        var save = Control(fileDialog, 1, "Button");
        Require(Caption(save.Handle.Value).Replace("&", "") == "保存(S)", "File confirmation changed.");
        Press(fileDialog, save.Handle.Value);
    }

    public MaintopRipReadback WaitForRip(string documentName)
    {
        nint progress = 0;
        string? lastProgress = null;
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < TimeSpan.FromHours(2))
        {
            var fg = Foreground();
            if (fg == fileDialog || (progress != 0 && fg == progress))
            {
                if (!GuardObservedWindow(fg)) { Thread.Sleep(10); continue; }
            }
            else Guard(fg);
            if (fg == main && lastProgress is not null && !NativeMethods.IsWindowVisible(progress) && NativeMethods.IsWindowEnabled(main))
                return new(documentName, 1, lastProgress, DateTimeOffset.UtcNow);
            if (fg != main && fg != fileDialog)
            {
                Require(Class(fg) == "#32770" && Caption(fg) == "打印" && (progress == 0 || fg == progress),
                    $"RIP interrupted by '{Caption(fg)}'.");
                progress = fg;
                var labels = Descendants(fg).Where(h => Class(h) == "Static")
                    .Select(h => (Id: NativeMethods.GetDlgCtrlID(h), Text: Caption(h))).ToArray();
                if (Foreground() == fg && NativeMethods.IsWindowVisible(fg))
                {
                    Require(labels.Any(c => c.Text == "正在打印文件"), "Unexpected RIP progress dialog.");
                    var jobName = labels.Single(c => c.Id == 10700).Text;
                    var page = labels.Single(c => c.Id == 10701).Text;
                    var status = labels.Single(c => c.Id == 10703).Text;
                    if (ObserveRip(documentName, jobName, page, status) && status != lastProgress)
                    {
                        lastProgress = status;
                        DesktopOperationProgress.Step("RipProgress", status, refresh: true);
                    }
                }
            }
            if (lastProgress is null && clock.Elapsed > TimeSpan.FromSeconds(30))
                throw new TimeoutException("No RIP progress was identified for this document.");
            Thread.Sleep(25);
        }
        throw new TimeoutException("MainTop RIP did not return to its document.");
    }

    internal static bool ObserveRip(string expectedName, string jobName, string page, string status)
    {
        Require(jobName == expectedName && page.Trim() == "1", $"Unexpected RIP document or page: {jobName} {page}.");
        if (status is "正在准备和发送打印数据..." or "正在发送打印数据...") return false;
        Require(Regex.IsMatch(status, @"^正在(?:准备和)?发送打印数据\.\.\.\s*(?:100|[1-9]?[0-9])%\s*OK\s*$"),
            $"Unrecognised RIP status '{status}'.");
        return true;
    }

    private VerifiedControlRef Direct(nint host, int id, string type)
    {
        var h = Descendants(host).Single(h => NativeMethods.GetWindowLongPtr(h, -8) == host &&
            NativeMethods.GetDlgCtrlID(h) == id && Class(h) == type);
        return new(new(h), new(host), id, type);
    }

    private string Field(nint host, int id, string type, bool direct = false) =>
        Value(controls.ReadText(process, direct ? Direct(host, id, type) : Control(host, id, type)));

    private bool Checked(nint host, int id, string caption)
    {
        var button = Control(host, id, "Button");
        Value(controls.VerifyActionable(process, button));
        Require(Caption(button.Handle.Value) == caption, $"Could not verify '{caption}'.");
        var state = NativeMethods.SendControlMessage(button.Handle.Value, 0x00F0, 0, 0);
        Require(state == 0 || state == 1, $"Indeterminate '{caption}'.");
        return state == 1;
    }

    private void NamedButton(nint dialog, int id, string caption, nint owner = 0)
    {
        var h = Control(dialog, id, "Button").Handle.Value;
        Require(Caption(h) == caption, $"Expected button '{caption}'.");
        Press(dialog, h, owner);
    }

    private nint ChildDialog(nint parent, string title)
    {
        AwaitForegroundChange(parent);
        var child = Foreground();
        Guard(child, parent);
        Require(Class(child) == "#32770" && Caption(child) == title, $"Expected '{title}', found '{Caption(child)}'.");
        return child;
    }

    private void DismissSettings(nint dialog, nint parent, nint grandparent)
    {
        NamedButton(dialog, 2, "取消", parent);
        AwaitForegroundChange(dialog);
        Guard(parent, grandparent);
    }

    private void AwaitForegroundChange(nint old)
    {
        var clock = Stopwatch.StartNew();
        while (Foreground() == old)
        {
            token.ThrowIfCancellationRequested();
            if (clock.Elapsed > TimeSpan.FromSeconds(10)) throw new TimeoutException("MainTop settings did not change.");
            Thread.Sleep(20);
        }
    }

    private static void MatchRows(nint dialog, int x, int y, int width, int height, string fingerprint, string label)
    {
        Require(NativeMethods.GetWindowRect(dialog, out var bounds), "Cannot measure driver dialog.");
        int w = bounds.Right - bounds.Left, h = bounds.Bottom - bounds.Top;
        Require(w >= x + width && h >= y + height && w <= 2048 && h <= 2048, "Unsupported driver dialog size.");
        var pixels = Value(GdiWindowEvidenceSink.CapturePixels(dialog, w, h, clientOnly: true));
        var glyphs = new byte[width * height];
        for (int row = 0; row < height; row++)
            for (int col = 0; col < width; col++)
                glyphs[row * width + col] = pixels[((y + row) * w + x + col) * 4 + 2] < 128 ? (byte)1 : (byte)0;
        Require(Convert.ToHexString(SHA256.HashData(glyphs)) == fingerprint, $"Unrecognised MainTop {label} settings.");
    }
}
