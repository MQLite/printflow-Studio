using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;


namespace PrintFlow.Infrastructure.Automation;

/// <summary>
/// Every Win32 entry point the automation seam uses, in one file.
/// </summary>
/// <remarks>
/// Collected here rather than scattered across the implementations so that "which OS calls can
/// this application make?" is answerable by reading a single list. An architecture test asserts
/// that <c>DllImport</c>/<c>LibraryImport</c> appears nowhere outside
/// <c>PrintFlow.Infrastructure</c> (Epic 11300 Part A §26).
///
/// Blind pointer APIs such as <c>mouse_event</c> and <c>SetCursorPos</c> remain absent. The one
/// pointer-capable <c>SendInput</c> overload is consumed only by <c>UiaElementProvider</c> after
/// a live UIA clickable point has been derived, hit-tested back to the same element and checked
/// against its signed same-process foreground surface. No caller can supply a coordinate.
/// </remarks>
internal static partial class NativeMethods
{
    // Windows per-user credential store for OpenAI Images.
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct WindowsCredential
    {
        public uint Flags;
        public uint Type;
        public string? TargetName;
        public nint Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint BlobSize;
        public nint Blob;
        public uint Persist;
        public uint AttributeCount;
        public nint Attributes;
        public nint TargetAlias;
        public nint UserName;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool CredReadW(string target, uint type, uint flags, out nint credential);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool CredWriteW(ref WindowsCredential credential, uint flags);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool CredDeleteW(string target, uint type, uint flags);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    internal static extern void CredFree(nint credential);

    // Local CPU inference checks free physical memory before loading a model.
    [LibraryImport("kernel32.dll")]
    internal static partial int GlobalMemoryStatusEx(ref MemoryStatus status);

    [StructLayout(LayoutKind.Sequential)]
    internal struct MemoryStatus
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhysical;
        public ulong AvailablePhysical;
        public ulong TotalPageFile;
        public ulong AvailablePageFile;
        public ulong TotalVirtual;
        public ulong AvailableVirtual;
        public ulong AvailableExtendedVirtual;
    }

    // Read-only OS bidi classification for memorial text paragraph direction.
    // Caller supplies exactly one output ushort per UTF-16 source code unit.
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetStringTypeW(uint informationType, string source, int characterCount,
        [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 2)] ushort[] characterTypes);

    // Workspace retention reads link identity before clearing a redundant copy's readonly
    // attribute. This query cannot mutate files or interact with external applications.
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation information);

    [StructLayout(LayoutKind.Sequential)]
    internal struct FileInformation
    {
        public uint Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    // SCRUM-11145 Open containing folder: parse one exact, verified delivered path and ask the
    // shell to select that item in its parent folder. No verb, command string or process launch,
    // and the image itself is never opened.
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    internal static extern int SHParseDisplayName(
        string name, nint bindingContext, out nint pidl, uint attributesIn, out uint attributesOut);

    [DllImport("shell32.dll", ExactSpelling = true)]
    internal static extern int SHOpenFolderAndSelectItems(nint pidlFolder, uint count, nint[]? children, uint flags);

    // -- SCRUM-11144 approved-artifact delivery ------------------------------------------
    //
    // Held-handle staging, identity, volume checks and no-replace publication. Only these
    // declarations live here; the rules that use them (reparse/case-sensitivity refusal, the
    // RootDirectory + leaf rename without ReplaceIfExists, exact held deletion) are in
    // Delivery\WindowsDeliveryNative.cs.

    [StructLayout(LayoutKind.Sequential)]
    internal struct FileIdInfoValue
    {
        public ulong VolumeSerialNumber;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)] public byte[] FileId;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct FileCaseSensitiveInfoValue { public uint Flags; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct FileRenameInformationValue
    {
        public uint Flags; // BOOLEAN ReplaceIfExists shares this zeroed union.
        public nint RootDirectory;
        public uint FileNameLength;
        public ushort FileName;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct IoStatusBlock
    {
        public nint StatusOrPointer;
        public nuint Information;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct FileTimeValue { public uint Low; public uint High; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ByHandleFileInformation
    {
        public uint Attributes;
        public FileTimeValue CreationTime;
        public FileTimeValue LastAccessTime;
        public FileTimeValue LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern SafeFileHandle CreateFileW(string fileName, uint desiredAccess, uint shareMode,
        nint securityAttributes, uint creationDisposition, uint flagsAndAttributes, nint templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass,
        out FileIdInfoValue info, uint size);

    [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "GetFileInformationByHandleEx")]
    internal static extern bool GetFileCaseSensitiveInformation(SafeFileHandle file, int infoClass,
        out FileCaseSensitiveInfoValue info, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool GetFileInformationByHandle(SafeFileHandle file,
        out ByHandleFileInformation info);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern uint GetFinalPathNameByHandleW(SafeFileHandle file,
        StringBuilder path, uint length, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool SetFileInformationByHandle(SafeFileHandle file, int infoClass,
        nint info, uint size);

    [DllImport("ntdll.dll", ExactSpelling = true)]
    internal static extern int NtSetInformationFile(SafeFileHandle file, out IoStatusBlock ioStatus,
        nint info, uint size, int infoClass);

    [DllImport("ntdll.dll", ExactSpelling = true)]
    internal static extern uint RtlNtStatusToDosError(int status);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern uint GetDriveTypeW(string rootPathName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern bool GetVolumeInformationW(string rootPathName,
        StringBuilder volumeName, uint volumeNameSize, out uint volumeSerial,
        out uint maximumComponentLength, out uint fileSystemFlags,
        StringBuilder fileSystemName, uint fileSystemNameSize);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern uint QueryDosDeviceW(string deviceName, StringBuilder targetPath, uint maximumCharacters);

    internal const int SW_RESTORE = 9;

    internal const uint INPUT_KEYBOARD = 1;
    internal const uint INPUT_MOUSE = 0;
    internal const uint KEYEVENTF_KEYUP = 0x0002;
    internal const uint MOUSEEVENTF_MOVE = 0x0001;
    internal const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    internal const uint MOUSEEVENTF_LEFTUP = 0x0004;
    internal const uint MOUSEEVENTF_VIRTUALDESK = 0x4000;
    internal const uint MOUSEEVENTF_ABSOLUTE = 0x8000;

    internal const int SM_XVIRTUALSCREEN = 76;
    internal const int SM_YVIRTUALSCREEN = 77;
    internal const int SM_CXVIRTUALSCREEN = 78;
    internal const int SM_CYVIRTUALSCREEN = 79;

    internal const int GWL_STYLE = -16;
    internal const int GWL_EXSTYLE = -20;
    internal const long WS_VISIBLE = 0x10000000L;
    internal const long WS_DISABLED = 0x08000000L;
    internal const long WS_EX_TOPMOST = 0x00000008L;

    internal const uint GW_OWNER = 4;

    // -- messages addressed to one identified child control -----------------------------
    //
    // These three are the whole of the control-actuation vocabulary. Each is addressed to a
    // specific window handle that has already been shown to belong to the verified process, so
    // — unlike SendInput — none of them can be delivered to whatever happens to hold focus.
    // Nothing here can express a coordinate (Epic 11400 Part A §10).

    internal const uint WM_SETTEXT = 0x000C;
    internal const uint WM_GETTEXT = 0x000D;
    internal const uint WM_GETTEXTLENGTH = 0x000E;
    internal const uint BM_CLICK = 0x00F5;

    internal const int PW_RENDERFULLCONTENT = 0x00000002;

    internal const uint SRCCOPY = 0x00CC0020;

    internal const int BI_RGB = 0;
    internal const uint DIB_RGB_COLORS = 0;

    // -- Running Object Table attachment ------------------------------------------------
    //
    // These calls only retrieve an object that is already running. They do not activate a COM
    // LocalServer, which is essential on the accepted workstation: the Photoshop CC 2019
    // registration names an excluded stale executable, while the exact accepted process is
    // independently identified before this route is used.

    [DllImport("ole32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    internal static extern int CLSIDFromProgID(string progId, out Guid classId);

    [DllImport("oleaut32.dll", PreserveSig = true)]
    internal static extern int GetActiveObject(
        ref Guid classId,
        nint reserved,
        [MarshalAs(UnmanagedType.IUnknown)] out object? activeObject);

    [StructLayout(LayoutKind.Sequential)]
    internal struct RECT
    {
        internal int Left;
        internal int Top;
        internal int Right;
        internal int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct KEYBDINPUT
    {
        internal ushort wVk;
        internal ushort wScan;
        internal uint dwFlags;
        internal uint time;
        internal nint dwExtraInfo;
    }

    /// <summary>
    /// A keyboard-only <c>INPUT</c>. The union's mouse and hardware arms are represented as
    /// padding rather than declared, so this type cannot express a mouse event at all.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct KEYBOARDINPUT
    {
        internal uint type;
        internal KEYBDINPUT ki;
        private readonly int _padding0;
        private readonly int _padding1;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct POINTERINPUTDATA
    {
        internal int dx;
        internal int dy;
        internal uint mouseData;
        internal uint dwFlags;
        internal uint time;
        internal nint dwExtraInfo;
    }

    /// <summary>A pointer <c>INPUT</c>; populated only from a freshly hit-tested UIA element.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct POINTERINPUT
    {
        internal uint type;
        internal POINTERINPUTDATA mi;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct BITMAPINFOHEADER
    {
        internal uint biSize;
        internal int biWidth;
        internal int biHeight;
        internal ushort biPlanes;
        internal ushort biBitCount;
        internal uint biCompression;
        internal uint biSizeImage;
        internal int biXPelsPerMeter;
        internal int biYPelsPerMeter;
        internal uint biClrUsed;
        internal uint biClrImportant;
    }

    internal delegate bool EnumWindowsProc(nint hWnd, nint lParam);

    // -- window discovery ---------------------------------------------------------------

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool EnumWindows(EnumWindowsProc callback, nint lParam);

    [LibraryImport("user32.dll")]
    internal static partial uint GetWindowThreadProcessId(nint hWnd, out uint processId);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool IsWindowVisible(nint hWnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool IsWindow(nint hWnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool IsIconic(nint hWnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool IsWindowEnabled(nint hWnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetWindowRect(nint hWnd, out RECT rect);

    [LibraryImport("user32.dll")]
    internal static partial nint GetWindow(nint hWnd, uint command);

    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    internal static partial nint GetWindowLongPtr(nint hWnd, int index);

    [LibraryImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    internal static partial nint SetWindowLongPtr(nint hWnd, int index, nint value);

    // The wide entry points write UTF-16 code units into a caller-supplied buffer. Declared as
    // ushort[] rather than char[] because char is not blittable under runtime marshalling, and
    // the alternatives — disabling runtime marshalling for the whole assembly, or hand-written
    // unsafe pointers — are both larger changes than a cast at the one call site that reads
    // these (see Win32ExternalAppWindowLocator.ReadText).

    [LibraryImport("user32.dll", EntryPoint = "GetWindowTextW")]
    internal static partial int GetWindowText(nint hWnd, [Out] ushort[] text, int count);

    [LibraryImport("user32.dll", EntryPoint = "GetClassNameW")]
    internal static partial int GetClassName(nint hWnd, [Out] ushort[] text, int count);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool EnumChildWindows(nint parent, EnumWindowsProc callback, nint lParam);

    [LibraryImport("user32.dll")]
    internal static partial int GetDlgCtrlID(nint hWnd);

    // -- one identified control ----------------------------------------------------------
    //
    // Three overloads of the same entry point, one per message shape, so each call site is
    // statically prevented from passing the wrong lParam kind. There is deliberately no
    // general-purpose SendMessage(uint, nint, nint) here: a free-form message primitive would
    // let a caller send anything to anything, which is the opposite of what this seam is for.

    internal const uint SMTO_ABORTIFHUNG = 0x0002;

    [LibraryImport("user32.dll", EntryPoint = "SendMessageTimeoutW", StringMarshalling = StringMarshalling.Utf16)]
    internal static partial nint SendSetText(nint hWnd, uint message, nint wParam, string text,
        uint flags, uint milliseconds, out nint result);

    [LibraryImport("user32.dll", EntryPoint = "SendMessageTimeoutW")]
    internal static partial nint SendGetText(nint hWnd, uint message, nint wParam, [Out] ushort[] text,
        uint flags, uint milliseconds, out nint result);

    [LibraryImport("user32.dll", EntryPoint = "SendMessageTimeoutW")]
    internal static partial nint SendButtonClick(nint hWnd, uint message, nint wParam, nint lParam,
        uint flags, uint milliseconds, out nint result);

    [LibraryImport("user32.dll", EntryPoint = "SendMessageW")]
    internal static partial nint SendControlMessage(nint hWnd, uint message, nint wParam, nint lParam);

    [LibraryImport("user32.dll", EntryPoint = "SendMessageTimeoutW")]
    internal static partial nint QueryMdiActive(nint window, uint message, nint wParam, nint lParam,
        uint flags, uint milliseconds, out nint result);

    // MainTop menu commands and modal-opening buttons must dispatch asynchronously.
    [LibraryImport("user32.dll", EntryPoint = "PostMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool PostMaintopCommand(nint window, uint message, nint command, nint parameter);

    [LibraryImport("user32.dll")]
    internal static partial nint GetMenu(nint window);

    [LibraryImport("user32.dll")]
    internal static partial nint GetAncestor(nint window, uint flags);

    [LibraryImport("user32.dll", EntryPoint = "GetMenuStringW")]
    internal static partial int GetMenuString(nint menu, uint command, [Out] ushort[] text, int count, uint flags);

    // -- foreground and activation ------------------------------------------------------

    [LibraryImport("user32.dll")]
    internal static partial nint GetForegroundWindow();

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool SetForegroundWindow(nint hWnd);

    internal const uint FlashTaskbar = 2;

    [StructLayout(LayoutKind.Sequential)]
    internal struct FlashWindowInfo
    {
        internal uint Size;
        internal nint Window;
        internal uint Flags;
        internal uint Count;
        internal uint Timeout;
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool FlashWindowEx(ref FlashWindowInfo info);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool ShowWindow(nint hWnd, int command);

    internal const int SW_MINIMIZE = 6;
    internal const uint SWP_NOSIZE = 0x0001;
    internal const uint SWP_NOMOVE = 0x0002;
    internal const uint SWP_NOACTIVATE = 0x0010;
    internal const uint SWP_NOOWNERZORDER = 0x0200;

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool ShowWindowAsync(nint hWnd, int command);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool SetWindowPos(nint hWnd, nint insertAfter, int x, int y, int width, int height, uint flags);

    [StructLayout(LayoutKind.Sequential)]
    internal struct LastInputInfo
    {
        internal uint Size;
        internal uint Tick;
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetLastInputInfo(ref LastInputInfo info);

    // -- input (keyboard only) ----------------------------------------------------------

    [LibraryImport("user32.dll")]
    internal static partial uint SendInput(uint count, [In] KEYBOARDINPUT[] inputs, int size);

    [LibraryImport("user32.dll", EntryPoint = "SendInput")]
    internal static partial uint SendPointerInput(uint count, [In] POINTERINPUT[] inputs, int size);

    // -- evidence capture ---------------------------------------------------------------

    [LibraryImport("user32.dll")]
    internal static partial nint GetWindowDC(nint hWnd);

    [LibraryImport("user32.dll")]
    internal static partial int ReleaseDC(nint hWnd, nint hdc);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool PrintWindow(nint hWnd, nint hdcBlt, int flags);

    [LibraryImport("gdi32.dll")]
    internal static partial nint CreateCompatibleDC(nint hdc);

    [LibraryImport("gdi32.dll")]
    internal static partial nint CreateCompatibleBitmap(nint hdc, int width, int height);

    [LibraryImport("gdi32.dll")]
    internal static partial nint SelectObject(nint hdc, nint handle);

    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool DeleteObject(nint handle);

    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool DeleteDC(nint hdc);

    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool BitBlt(
        nint destination, int x, int y, int width, int height,
        nint source, int sourceX, int sourceY, uint rasterOperation);

    [LibraryImport("gdi32.dll")]
    internal static partial int GetDIBits(
        nint hdc, nint bitmap, uint startScan, uint scanLines,
        [Out] byte[] bits, ref BITMAPINFOHEADER info, uint usage);

    // -- workstation verification (Epic 11500 Part A §18) --------------------------------
    //
    // Narrow, named readers for exactly the facts the accepted preset states: the user's UI
    // language, whether this is a local console session at an ordinary desktop, and the display
    // topology and system DPI. Each answers one closed question.
    //
    // Note what is absent and must stay absent from this group: no arbitrary registry read, no
    // command or script execution, and no process start. Verification inspects signed machine
    // facts; it never runs anything.

    internal const int SM_REMOTESESSION = 0x1000;

    internal const int UOI_NAME = 2;
    internal const uint DESKTOP_READOBJECTS = 0x0001;

    internal const uint MONITORINFOF_PRIMARY = 0x00000001;

    /// <summary>The signed-in user's UI language — what Meitu's and Photoshop's chrome follow.</summary>
    [LibraryImport("kernel32.dll")]
    internal static partial ushort GetUserDefaultUILanguage();

    /// <summary>The language Windows was installed in. Reported for context, never verified against.</summary>
    [LibraryImport("kernel32.dll")]
    internal static partial ushort GetSystemDefaultUILanguage();

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool ProcessIdToSessionId(uint processId, out uint sessionId);

    [LibraryImport("user32.dll")]
    internal static partial int GetSystemMetrics(int index);

    [LibraryImport("user32.dll")]
    internal static partial uint GetDpiForSystem();

    /// <summary>Opens the desktop currently receiving input, to learn its name and nothing else.</summary>
    [LibraryImport("user32.dll", SetLastError = true)]
    internal static partial nint OpenInputDesktop(
        uint flags, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint desiredAccess);

    [LibraryImport("user32.dll", EntryPoint = "GetUserObjectInformationW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetUserObjectInformation(
        nint handle, int index, [Out] ushort[] buffer, uint byteCount, out uint required);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool CloseDesktop(nint desktop);

    /// <summary>
    /// One monitor's bounds, work area and device name.
    /// </summary>
    /// <remarks>
    /// Non-blittable because of the inline device-name buffer, so its two entry points use
    /// <c>DllImport</c> rather than the source-generated <c>LibraryImport</c>. The buffer is
    /// marshalled by the runtime; no pointer arithmetic is written here.
    /// </remarks>
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct MONITORINFOEX
    {
        internal uint Size;
        internal RECT Monitor;
        internal RECT WorkArea;
        internal uint Flags;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        internal string Device;
    }

    internal delegate bool MonitorEnumProc(nint monitor, nint hdc, ref RECT clip, nint data);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool EnumDisplayMonitors(
        nint hdc, nint clip, MonitorEnumProc callback, nint data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetMonitorInfo(nint monitor, ref MONITORINFOEX info);
}
