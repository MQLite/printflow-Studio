namespace PrintFlow.Infrastructure.Automation;

/// <summary>Configure PrintFlow's own layered window to pass mouse input to the application underneath.</summary>
public static class PassiveOverlayWindow
{
    public static bool Configure(nint handle)
    {
        if (handle == 0 || NativeMethods.GetWindowThreadProcessId(handle, out var owner) == 0 ||
            owner != Environment.ProcessId) return false;
        const long noActivate = 0x08000000, transparent = 0x20, toolWindow = 0x80;
        const long flags = noActivate | transparent | toolWindow;
        var style = NativeMethods.GetWindowLongPtr(handle, NativeMethods.GWL_EXSTYLE).ToInt64();
        NativeMethods.SetWindowLongPtr(handle, NativeMethods.GWL_EXSTYLE, new nint(style | flags));
        return (NativeMethods.GetWindowLongPtr(handle, NativeMethods.GWL_EXSTYLE).ToInt64() & flags) == flags;
    }
}
