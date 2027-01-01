using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using SimpleRecorder.Engine;

namespace SimpleRecorder;

/// <summary>A small red light and timer in a corner of the monitor that is being recorded. Windows keeps it out of every
/// screen capture, clicks go through it, and it never takes the focus from a game.</summary>
public sealed class RecordingSign : Window
{
    readonly TextBlock _time = new() { Text = "0:00:00", FontSize = 15, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center };
    readonly nint _monitor;
    readonly SignPlace _place;

    RecordingSign(nint monitor, SignPlace place)
    {
        (_monitor, _place) = (monitor, place);
        (Title, WindowStyle, ResizeMode, AllowsTransparency, Background) = ("Recording", WindowStyle.None, ResizeMode.NoResize, true, Brushes.Transparent);
        (Topmost, ShowInTaskbar, ShowActivated, Focusable, IsHitTestVisible) = (true, false, false, false, false);
        (Width, Height, WindowStartupLocation) = (112, 34, WindowStartupLocation.Manual);
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
        row.Children.Add(new Ellipse { Width = 13, Height = 13, Margin = new(0, 1, 9, 0), VerticalAlignment = VerticalAlignment.Center, Stroke = Solid(0xFF, 0x5A, 0x10, 0x0A),
            Fill = new RadialGradientBrush(Color.FromRgb(0xFF, 0xA0, 0x98), Color.FromRgb(0xE8, 0x1C, 0x1C)) { GradientOrigin = new(0.35, 0.3) } });
        row.Children.Add(_time);
        Content = new Border { Child = row, CornerRadius = new(7), Background = Solid(0xE0, 0x1C, 0x1D, 0x20), BorderBrush = Solid(0xFF, 0x80, 0x86, 0x90), BorderThickness = new(1) };
    }

    static SolidColorBrush Solid(byte a, byte r, byte g, byte b) => new(Color.FromArgb(a, r, g, b));

    /// <summary>null when it is switched off, or when Windows can't keep it out of the recording.</summary>
    public static RecordingSign? Open(MonitorInfo monitor, SignPlace place)
    {
        if (place == SignPlace.Off) return null;
        var sign = new RecordingSign(monitor.Handle, place);
        nint h = new WindowInteropHelper(sign).EnsureHandle();
        if (!SetWindowDisplayAffinity(h, 0x11 /* exclude from capture */)) { sign.Close(); return null; }
        SetWindowLongPtrW(h, -20, GetWindowLongPtrW(h, -20) | 0x20 /* clicks go through */ | 0x80 /* not in Alt+Tab */ | 0x08000000 /* never active */);
        sign.Place(h);
        sign.Show();
        sign.Place(h);
        return sign;
    }

    void Place(nint h)
    {
        var info = new MonitorRect { Size = Marshal.SizeOf<MonitorRect>() };
        if (!GetMonitorInfoW(_monitor, ref info)) return;
        // First onto the right monitor, so that the size follows that monitor's scaling.
        SetWindowPos(h, 0, info.Left, info.Top, 0, 0, 0x15);
        double scale = GetDpiForWindow(h) / 96.0;
        int w = (int)(Width * scale), t = (int)(Height * scale), gap = (int)(14 * scale);
        bool right = _place is SignPlace.TopRight or SignPlace.BottomRight, bottom = _place is SignPlace.BottomLeft or SignPlace.BottomRight;
        // At the bottom it stays above the taskbar.
        SetWindowPos(h, -1, right ? info.Right - w - gap : info.Left + gap, bottom ? info.WorkBottom - t - gap : info.Top + gap, 0, 0, 0x11);
    }

    public void Update(TimeSpan elapsed) => _time.Text = $"{(int)elapsed.TotalHours}:{elapsed:mm\\:ss}";

    [StructLayout(LayoutKind.Sequential)]
    struct MonitorRect { public int Size, Left, Top, Right, Bottom, WorkLeft, WorkTop, WorkRight, WorkBottom, Flags; }
    [DllImport("user32")] static extern bool GetMonitorInfoW(nint monitor, ref MonitorRect info);
    [DllImport("user32")] static extern bool SetWindowDisplayAffinity(nint window, uint affinity);
    [DllImport("user32")] static extern nint GetWindowLongPtrW(nint window, int index);
    [DllImport("user32")] static extern nint SetWindowLongPtrW(nint window, int index, nint value);
    [DllImport("user32")] static extern bool SetWindowPos(nint window, nint after, int x, int y, int w, int h, uint flags);
    [DllImport("user32")] static extern uint GetDpiForWindow(nint window);
}
