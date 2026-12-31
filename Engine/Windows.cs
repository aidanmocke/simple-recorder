using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace SimpleRecorder.Engine;

public sealed record WindowInfo(nint Handle, string Title, string Exe);

/// <summary>What gets recorded: a whole monitor, or one window (Window != 0) and the monitor it is on.</summary>
public sealed record CaptureTarget(MonitorInfo Monitor, nint Window, int Width, int Height);

/// <summary>The windows of running games and programs, front one first.</summary>
public static class AppWindows
{
    public static List<WindowInfo> List()
    {
        var found = new List<WindowInfo>();
        EnumWindows((h, _) =>
        {
            if (!IsWindowVisible(h) || (GetWindowLongW(h, -20) & 0x80 /* tool window */) != 0) return true;
            if (DwmGetWindowAttribute(h, 14 /* cloaked */, out int cloaked, 4) == 0 && cloaked != 0) return true;
            var text = new StringBuilder(256);
            if (GetWindowTextW(h, text, text.Capacity) == 0) return true;
            string title = text.ToString();
            GetClassNameW(h, text, text.Capacity);
            if (text.ToString() is "Progman" or "WorkerW") return true; // the desktop itself
            GetWindowThreadProcessId(h, out uint pid);
            if (pid == Environment.ProcessId) return true;
            found.Add(new(h, title, ExeName(pid)));
            return true;
        }, 0);
        return found;
    }

    public static bool Exists(nint window) => IsWindow(window);

    public static CaptureTarget Resolve(Settings s, List<MonitorInfo> monitors)
    {
        if (s.Source == SourceKind.Monitor)
        {
            var m = monitors.FirstOrDefault(m => m.DeviceName == s.Monitor) ?? monitors.FirstOrDefault()
                ?? throw new InvalidOperationException("No monitor was found.");
            return new(m, 0, m.Width, m.Height);
        }
        var windows = List();
        var w = s.Source == SourceKind.Front ? windows.FirstOrDefault(x => !IsIconic(x.Handle)) : Find(s, windows);
        if (w == null)
            throw new InvalidOperationException(s.Source == SourceKind.Front ? "There is no game or window to record." : $"{s.WindowTitle} isn't running.");
        if (IsIconic(w.Handle)) throw new InvalidOperationException($"{w.Title} is minimized. Bring it back first.");
        var monitor = MonitorOf(w.Handle, monitors);
        GetClientRect(w.Handle, out var c);
        if (c.Right < 16 || c.Bottom < 16) throw new InvalidOperationException($"{w.Title} has nothing to show yet.");
        return new(monitor, w.Handle, c.Right, c.Bottom);
    }

    /// <summary>Same program and title, or else just the same program: many games put the level or frame rate in their title.</summary>
    public static WindowInfo? Find(Settings s, List<WindowInfo> windows) =>
        windows.FirstOrDefault(w => w.Exe == s.WindowExe && w.Title == s.WindowTitle) ?? windows.FirstOrDefault(w => w.Exe == s.WindowExe);

    public static MonitorInfo MonitorOf(nint window, List<MonitorInfo> monitors)
    {
        nint handle = MonitorFromWindow(window, 2);
        return monitors.FirstOrDefault(m => m.Handle == handle) ?? monitors[0];
    }

    /// <summary>Where the game's picture sits inside the captured window: without title bar and borders.</summary>
    public static Vortice.RawRect ClientArea(nint window, int width, int height)
    {
        var all = new Vortice.RawRect(0, 0, width, height);
        var origin = new Point();
        if (!GetClientRect(window, out var c) || !ClientToScreen(window, ref origin)
            || DwmGetWindowAttribute(window, 9 /* visible frame */, out Rect f, 16) != 0) return all;
        int x = Math.Clamp(origin.X - f.Left, 0, width), y = Math.Clamp(origin.Y - f.Top, 0, height);
        int right = Math.Min(width, x + c.Right), bottom = Math.Min(height, y + c.Bottom);
        return right - x < 16 || bottom - y < 16 ? all : new(x, y, right, bottom);
    }

    static string ExeName(uint pid)
    {
        nint p = OpenProcess(0x1000 /* limited information: allowed even for programs run as administrator */, false, pid);
        if (p == 0) return "";
        var path = new StringBuilder(1024);
        int length = path.Capacity;
        bool ok = QueryFullProcessImageNameW(p, 0, path, ref length);
        CloseHandle(p);
        return ok ? Path.GetFileName(path.ToString()) : "";
    }

    struct Point { public int X, Y; }
    struct Rect { public int Left, Top, Right, Bottom; }
    delegate bool EnumProc(nint window, nint arg);
    [DllImport("user32")] static extern bool EnumWindows(EnumProc callback, nint arg);
    [DllImport("user32")] static extern bool IsWindow(nint h);
    [DllImport("user32")] static extern bool IsWindowVisible(nint h);
    [DllImport("user32")] static extern bool IsIconic(nint h);
    [DllImport("user32")] static extern int GetWindowLongW(nint h, int index);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern int GetWindowTextW(nint h, StringBuilder text, int max);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern int GetClassNameW(nint h, StringBuilder text, int max);
    [DllImport("user32")] static extern uint GetWindowThreadProcessId(nint h, out uint pid);
    [DllImport("user32")] static extern bool GetClientRect(nint h, out Rect r);
    [DllImport("user32")] static extern bool ClientToScreen(nint h, ref Point p);
    [DllImport("user32")] static extern nint MonitorFromWindow(nint h, uint flags);
    [DllImport("dwmapi")] static extern int DwmGetWindowAttribute(nint h, int attribute, out int value, int size);
    [DllImport("dwmapi")] static extern int DwmGetWindowAttribute(nint h, int attribute, out Rect value, int size);
    [DllImport("kernel32")] static extern nint OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageNameW(nint process, uint flags, StringBuilder path, ref int length);
    [DllImport("kernel32")] static extern bool CloseHandle(nint h);
}
