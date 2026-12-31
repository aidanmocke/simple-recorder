using System.Diagnostics;
using SimpleRecorder.Engine;

namespace SimpleRecorder;

/// <summary>SimpleRecorder.exe --list | --record settings.json seconds</summary>
static class CommandLine
{
    public static async Task<int> Run(string[] args)
    {
        var (gpus, monitors) = Displays.Enumerate();
        string ffmpeg = Encoders.FindFfmpeg() ?? throw new InvalidOperationException("ffmpeg.exe not found");
        if (args[0] == "--list")
        {
            foreach (var g in gpus) Console.WriteLine($"GPU {g.Index}: {g.Name}");
            foreach (var m in monitors) Console.WriteLine($"Monitor {m.DeviceName}: {m} on {m.Gpu.Name}");
            foreach (var w in AppWindows.List()) Console.WriteLine($"Window {w.Exe}: {w.Title}");
            foreach (var e in await Encoders.ProbeAsync(ffmpeg)) Console.WriteLine($"Encoder {e.Id}: {e.Name}");
            foreach (var d in AudioSource.List(true)) Console.WriteLine($"Output {d.Name} {d.Id}");
            foreach (var d in AudioSource.List(false)) Console.WriteLine($"Input {d.Name} {d.Id}");
            return 0;
        }
        if (args[0] != "--record" || args.Length < 3) { Console.Error.WriteLine("--list | --record settings.json seconds"); return 2; }

        var s = Settings.Load(args[1]);
        var encoder = Encoders.All.First(e => e.Id == s.Encoder);
        using var desktop = new AudioSource(true, s.DesktopDevice);
        using var mic = s.MicDevice == null ? null : new AudioSource(false, s.MicDevice);
        await Task.Delay(500);
        try
        {
            var r = RecordingSession.Start(s, encoder, gpus, ffmpeg, desktop, mic);
            await r.Started;
            var self = Process.GetCurrentProcess();
            var cpu = self.TotalProcessorTime;
            await Task.WhenAny(r.Completion, Task.Delay(TimeSpan.FromSeconds(double.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture))));
            var st = r.Stats;
            self.Refresh();
            r.Stop();
            string file = await r.Completion;
            Console.WriteLine($"OK {file}\n  captured on {r.CaptureGpu.Name}; {r.Stats.Frames} frames, {st.Fresh} new pictures, {st.Dropped} dropped, {st.SecondsBehind:0.00}s behind at stop, " +
                $"{(self.TotalProcessorTime - cpu).TotalSeconds / st.Elapsed.TotalSeconds:0.00} cores used by the app");
            return 0;
        }
        catch (Exception e) { Console.Error.WriteLine("FAILED " + e.Message); return 1; }
    }
}
