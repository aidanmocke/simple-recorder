using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace SimpleRecorder;

/// <summary>Sound level from -60 to 0 dB as a strip of lights sunk into the panel: green, and red from -6 dB up.
/// One light stays on at the latest peak for a moment. The strip is dark in light mode too, so the lights stand out.</summary>
public sealed class LevelMeter : ProgressBar
{
    const double Floor = -60, Red = (-6 - Floor) / -Floor, FallPerUpdate = 0.04;
    const int HoldUpdates = 30; // 1.5 s at the window's 50 ms timer
    const int Lights = 60, RedLight = (int)(Lights * Red + 0.5); // one per dB

    static readonly Brush Well = Vertical(0xFF050506, 0xFF17181A), Edge = Vertical(0xFF000000, 0xFF6A7078),
        GreenOn = Vertical(0xFF7BEF92, 0xFF1FA33C), GreenOff = Vertical(0xFF1D3A25, 0xFF16291B),
        RedOn = Vertical(0xFFFF8A80, 0xFFE01E1E), RedOff = Vertical(0xFF4A2020, 0xFF341616);
    static readonly Pen EdgePen = new(Edge, 1);
    double _held;
    int _hold;

    static LevelMeter() => EdgePen.Freeze();

    public LevelMeter() { Template = null; Maximum = 1; Height = 14; }

    static Brush Vertical(uint top, uint bottom)
    {
        static Color C(uint v) => Color.FromArgb((byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v);
        var b = new LinearGradientBrush(C(top), C(bottom), 90);
        b.Freeze();
        return b;
    }

    /// <summary>Call at a steady rate with the loudest sample (0 to 1) since the last call.</summary>
    public void Update(float peak)
    {
        double level = Math.Clamp((20 * Math.Log10(Math.Max(peak, 1e-6)) - Floor) / -Floor, 0, 1);
        if (level >= _held) (_held, _hold) = (level, HoldUpdates);
        else if (_hold > 0) _hold--;
        else _held = Math.Max(level, _held - FallPerUpdate);
        int before = Lit(Value), beforeHeld = _drawnHeld;
        Value = Math.Max(level, Value - FallPerUpdate); // up at once, falling back slowly
        if (Lit(Value) != before || Lit(_held) != beforeHeld) InvalidateVisual();
    }

    int _drawnHeld = -1;
    static int Lit(double level) => (int)Math.Ceiling(level * Lights - 1e-6);

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight, step = (w - 6) / Lights;
        int lit = Lit(Value), held = _drawnHeld = Lit(_held);
        dc.DrawRoundedRectangle(Well, EdgePen, new Rect(0.5, 0.5, Math.Max(0, w - 1), h - 1), 3, 3);
        if (step < 2) return;
        for (int i = 0; i < Lights; i++)
        {
            bool on = i < lit || i == held - 1;
            dc.DrawRectangle(i < RedLight ? on ? GreenOn : GreenOff : on ? RedOn : RedOff, null, new Rect(3 + i * step, 3, step - 1.5, h - 6));
        }
    }
}
