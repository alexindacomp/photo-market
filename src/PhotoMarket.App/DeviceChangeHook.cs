using System.Runtime.InteropServices;

namespace PhotoMarket.App;

/// <summary>Reports devices being connected and disconnected by intercepting WM_DEVICECHANGE of the main window.</summary>
public sealed partial class DeviceChangeHook : IDisposable
{
    private const uint WmDeviceChange = 0x0219;
    private const nuint SubclassId = 1;

    private readonly nint _window;
    private readonly NativeMethods.SubclassProc _callback; // The field keeps the garbage collector from removing the delegate.

    public DeviceChangeHook(nint window, Action changed)
    {
        _window = window;
        _callback = (hwnd, message, wParam, lParam, _, _) =>
        {
            if (message == WmDeviceChange)
                changed();
            return NativeMethods.DefSubclassProc(hwnd, message, wParam, lParam);
        };
        NativeMethods.SetWindowSubclass(window, _callback, SubclassId, 0);
    }

    public void Dispose() => NativeMethods.RemoveWindowSubclass(_window, _callback, SubclassId);
}

internal static partial class NativeMethods
{
    internal delegate nint SubclassProc(nint hwnd, uint message, nint wParam, nint lParam, nuint id, nuint data);

    [LibraryImport("user32.dll")]
    internal static partial uint GetDpiForWindow(nint hwnd);

    [LibraryImport("comctl32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool SetWindowSubclass(nint hwnd, SubclassProc callback, nuint id, nuint data);

    [LibraryImport("comctl32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool RemoveWindowSubclass(nint hwnd, SubclassProc callback, nuint id);

    [LibraryImport("comctl32.dll")]
    internal static partial nint DefSubclassProc(nint hwnd, uint message, nint wParam, nint lParam);
}
