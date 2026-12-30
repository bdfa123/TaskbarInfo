using System.Runtime.InteropServices;

namespace TaskbarInfo;

static class Native
{
    public const int GWL_EXSTYLE = -20;
    const int GWLP_HWNDPARENT = -8;
    public const nint WS_EX_TOPMOST = 0x8, WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x08000000;
    public const nint HWND_TOPMOST = -1;
    public const uint SWP_NOSIZE = 0x1, SWP_NOACTIVATE = 0x10, SWP_NOOWNERZORDER = 0x200;
    const uint EVENT_SYSTEM_FOREGROUND = 3, EVENT_OBJECT_REORDER = 0x8004;
    const uint GW_HWNDPREV = 3, GW_OWNER = 4;

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left, Top, Right, Bottom;
        public readonly int Width => Right - Left;
        public readonly int Height => Bottom - Top;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MONITORINFO { public int Size; public RECT Monitor, Work; public uint Flags; }

    public delegate void WinEventProc(nint hook, uint ev, nint hwnd, int obj, int child, uint thread, uint time);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern nint FindWindow(string cls, string? title);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(nint hwnd, out RECT rect);
    [DllImport("user32.dll")] public static extern nint GetWindowLongPtr(nint hwnd, int index);
    [DllImport("user32.dll")] public static extern nint SetWindowLongPtr(nint hwnd, int index, nint value);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")] public static extern bool AttachThreadInput(uint from, uint to, bool attach);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(nint hwnd, nint pid);
    [DllImport("user32.dll")] static extern void mouse_event(uint flags, int x, int y, uint data, nint extra);
    [DllImport("user32.dll")] static extern nint GetDesktopWindow();
    [DllImport("user32.dll")] static extern nint SetWinEventHook(uint min, uint max, nint module, WinEventProc proc, uint pid, uint tid, uint flags);
    [DllImport("user32.dll")] static extern nint GetWindow(nint hwnd, uint cmd);
    [DllImport("user32.dll")] static extern nint MonitorFromWindow(nint hwnd, uint flags);
    [DllImport("user32.dll")] static extern bool GetMonitorInfoW(nint monitor, ref MONITORINFO info);

    public static RECT MonitorOf(nint hwnd)
    {
        var info = new MONITORINFO { Size = Marshal.SizeOf<MONITORINFO>() };
        GetMonitorInfoW(MonitorFromWindow(hwnd, 1), ref info);
        return info.Monitor;
    }

    /// <summary>窗口的前后次序变化时立即调用。返回值要一直留着引用，否则委托会被回收。</summary>
    public static WinEventProc OnOrderChanged(Action changed)
    {
        var desktop = GetDesktopWindow(); // 顶层窗口次序变化时，通知里写的是桌面；其他的是某个窗口内部的控件
        WinEventProc proc = (_, ev, hwnd, _, _, _, _) => { if (ev == EVENT_SYSTEM_FOREGROUND || hwnd == desktop) changed(); };
        SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, 0, proc, 0, 0, 0); // 比次序变化晚几十毫秒，只用来兜底
        SetWinEventHook(EVENT_OBJECT_REORDER, EVENT_OBJECT_REORDER, 0, proc, 0, 0, 0);
        return proc;
    }

    public static nint OwnerOf(nint hwnd) => GetWindow(hwnd, GW_OWNER);

    /// <summary>
    /// 让 hwnd 归 owner 所有，层级一直跟着它；owner 为 0 时脱离。返回是否成功：两边层级不同时（比如开始菜单正开着）认不了。
    /// 系统会顺带把两边的输入队列连起来，要拆开，否则 hwnd 这边卡住时 owner 收不到点击。
    /// </summary>
    public static bool SetOwner(nint hwnd, nint owner)
    {
        SetWindowLongPtr(hwnd, GWLP_HWNDPARENT, owner);
        if (owner != 0) AttachThreadInput(GetWindowThreadProcessId(hwnd, 0), GetWindowThreadProcessId(owner, 0), false);
        return OwnerOf(hwnd) == owner;
    }

    /// <summary>
    /// 切换前台之前调用。信息栏归任务栏所有，点它会算在 explorer 头上，系统就不许本程序切换前台。
    /// 发一个空的鼠标输入，最近一次操作就算本程序的了（PowerToys 也这么做）。
    /// </summary>
    public static void ClaimForeground() => mouse_event(0, 0, 0, 0, 0);

    /// <summary>upper 是否在 lower 的上层。</summary>
    public static bool IsAbove(nint upper, nint lower)
    {
        for (var h = GetWindow(lower, GW_HWNDPREV); h != 0; h = GetWindow(h, GW_HWNDPREV))
            if (h == upper) return true;
        return false;
    }
}
