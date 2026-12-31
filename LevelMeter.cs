using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace SimpleRecorder;

/// <summary>Sound level from -60 to 0 dB: green, and red from -6 dB up. A line stays at the latest peak for a moment.
/// Draws itself, because the Windows theme's progress bar is grey on grey in dark mode.</summary>
public sealed class LevelMeter : ProgressBar
{
    const double Floor = -60, Red = (-6 - Floor) / -Floor, FallPerUpdate = 0.04;
    const int HoldUpdates = 30; // 1.5 s at the window's 50 ms timer

    static readonly Brush Back = Frozen(0x50, 0x80, 0x80, 0x80), Good = Frozen(0xFF, 0x2E, 0xB8, 0x4B), Peaking = Frozen(0xFF, 0xF0, 0x2D, 0x2D);
    double _held;
    int _hold;

    public LevelMeter() { Template = null; Maximum = 1; Height = 10; }

    static Brush Frozen(byte a, byte r, byte g, byte b) { var x = new SolidColorBrush(Color.FromArgb(a, r, g, b)); x.Freeze(); return x; }

    /// <summary>Call at a steady rate with the loudest sample (0 to 1) since the last call.</summary>
    public void Update(float peak)
    {
        double level = Math.Clamp((20 * Math.Log10(Math.Max(peak, 1e-6)) - Floor) / -Floor, 0, 1);
        if (level >= _held) (_held, _hold) = (level, HoldUpdates);
        else if (_hold > 0) _hold--;
        else _held = Math.Max(level, _held - FallPerUpdate);
        Value = Math.Max(level, Value - FallPerUpdate); // up at once, falling back slowly
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        dc.PushClip(new RectangleGeometry(new Rect(0, 0, w, h), 3, 3));
        dc.DrawRectangle(Back, null, new Rect(0, 0, w, h));
        dc.DrawRectangle(Good, null, new Rect(0, 0, w * Math.Min(Value, Red), h));
        if (Value > Red) dc.DrawRectangle(Peaking, null, new Rect(w * Red, 0, w * (Value - Red), h));
        if (_held > 0) dc.DrawRectangle(_held > Red ? Peaking : Good, null, new Rect(Math.Max(0, w * _held - 3), 0, 3, h));
        dc.Pop();
    }
}
