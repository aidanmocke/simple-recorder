using System.Diagnostics;
using System.Globalization;
using System.IO;

namespace SimpleRecorder.Engine;

public enum EncoderFamily { Nvenc, Amf, Cpu }

public sealed record EncoderInfo(string Id, string Name, EncoderFamily Family, string[] Presets, string DefaultPreset,
    int MaxQuality, int DefaultQuality)
{
    public override string ToString() => Name;
}

public static class Encoders
{
    static readonly string[] Nv = ["p1 (fastest)", "p2", "p3", "p4 (balanced)", "p5", "p6", "p7 (best quality)"];
    static readonly string[] Amf = ["speed", "balanced", "quality"];
    static readonly string[] X26 = ["ultrafast", "superfast", "veryfast", "faster", "fast", "medium", "slow"];

    public static readonly EncoderInfo[] All =
    [
        new("hevc_nvenc", "NVIDIA HEVC (NVENC)", EncoderFamily.Nvenc, Nv, Nv[3], 51, 20),
        new("av1_nvenc", "NVIDIA AV1 (NVENC)", EncoderFamily.Nvenc, Nv, Nv[3], 51, 24),
        new("h264_nvenc", "NVIDIA H.264 (NVENC)", EncoderFamily.Nvenc, Nv, Nv[3], 51, 19),
        new("hevc_amf", "AMD HEVC (AMF)", EncoderFamily.Amf, Amf, Amf[0], 51, 20),
        new("av1_amf", "AMD AV1 (AMF)", EncoderFamily.Amf, Amf, Amf[0], 255, 80),
        new("h264_amf", "AMD H.264 (AMF)", EncoderFamily.Amf, Amf, Amf[0], 51, 19),
        new("libx264", "CPU H.264 (x264)", EncoderFamily.Cpu, X26, "veryfast", 51, 18),
        new("libx265", "CPU HEVC (x265)", EncoderFamily.Cpu, X26, "ultrafast", 51, 20),
        new("libsvtav1", "CPU AV1 (SVT-AV1)", EncoderFamily.Cpu, ["12", "11", "10", "9", "8", "7", "6"], "10", 63, 25),
    ];

    /// <summary>ffmpeg.exe next to the app wins, then the one on PATH, then winget's.</summary>
    public static string? FindFfmpeg()
    {
        var dirs = new List<string> { AppContext.BaseDirectory };
        dirs.AddRange((Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries));
        dirs.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Microsoft\WinGet\Links"));
        return dirs.Select(d => Path.Combine(d.Trim('"'), "ffmpeg.exe")).FirstOrDefault(File.Exists);
    }

    /// <summary>Only offer encoders that really work on this PC: each one has to encode a test picture.</summary>
    public static async Task<List<EncoderInfo>> ProbeAsync(string ffmpeg)
    {
        var ok = await Task.WhenAll(All.Select(async e =>
        {
            var psi = StartInfo(ffmpeg, ["-v", "error", "-f", "lavfi", "-i", "color=black:s=640x360:r=30", "-frames:v", "3",
                "-pix_fmt", e.Id.StartsWith("lib") ? "yuv420p" : "nv12", "-c:v", e.Id, "-f", "null", "-"]);
            using var p = Process.Start(psi)!;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            _ = p.StandardError.ReadToEndAsync();
            try { await p.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException) { p.Kill(); return false; }
            return p.ExitCode == 0;
        }));
        return All.Where((_, i) => ok[i]).ToList();
    }

    public static ProcessStartInfo StartInfo(string ffmpeg, IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo(ffmpeg)
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardInput = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        return psi;
    }

    public static List<string> Arguments(EncoderInfo e, Settings s)
    {
        string preset = (e.Presets.Contains(s.Preset) ? s.Preset : e.DefaultPreset).Split(' ')[0];
        string q = Math.Clamp(s.Quality, 0, e.MaxQuality).ToString();
        string rate = $"{s.BitrateMbps}M", max = $"{Math.Max(s.BitrateMbps, s.MaxBitrateMbps)}M";
        int gop = Math.Max(1, (int)Math.Round(s.Fps * s.KeyframeSeconds));
        List<string> a = ["-c:v", e.Id, "-g", gop.ToString(CultureInfo.InvariantCulture)];

        switch (e.Family)
        {
            case EncoderFamily.Nvenc:
                a.AddRange(["-preset", preset, "-tune", "hq"]);
                if (s.ExtraQuality) a.AddRange(["-multipass", "qres", "-rc-lookahead", "8", "-bf", "2", "-spatial-aq", "1"]);
                a.AddRange(s.RateControl switch
                {
                    RateControl.Quality => ["-rc", "vbr", "-cq", q, "-b:v", "0"],
                    RateControl.Variable => ["-rc", "vbr", "-b:v", rate, "-maxrate", max, "-bufsize", max],
                    _ => new[] { "-rc", "cbr", "-b:v", rate, "-maxrate", rate, "-bufsize", rate },
                });
                break;
            case EncoderFamily.Amf:
                a.AddRange(["-usage", "transcoding", "-quality", preset]);
                a.AddRange(s.RateControl switch
                {
                    RateControl.Quality => ["-rc", "cqp", "-qp_i", q, "-qp_p", q],
                    RateControl.Variable => ["-rc", "vbr_peak", "-b:v", rate, "-maxrate", max, "-bufsize", max],
                    _ => new[] { "-rc", "cbr", "-b:v", rate, "-maxrate", rate, "-bufsize", rate },
                });
                break;
            default:
                a.AddRange(["-preset", preset, "-pix_fmt", "yuv420p"]);
                bool svt = e.Id == "libsvtav1";
                a.AddRange(s.RateControl switch
                {
                    RateControl.Quality => ["-crf", q],
                    RateControl.Variable when svt => ["-b:v", rate],
                    RateControl.Variable => ["-b:v", rate, "-maxrate", max, "-bufsize", max],
                    // SVT-AV1 has no real CBR outside its low-delay mode, so it gets a plain target bitrate.
                    _ when svt => ["-b:v", rate],
                    _ => new[] { "-b:v", rate, "-minrate", rate, "-maxrate", rate, "-bufsize", rate },
                });
                break;
        }
        a.AddRange(SplitArgs(s.ExtraArgs));
        return a;
    }

    static IEnumerable<string> SplitArgs(string text) =>
        System.Text.RegularExpressions.Regex.Matches(text ?? "", "\"([^\"]*)\"|(\\S+)")
            .Select(m => m.Groups[1].Success ? m.Groups[1].Value : m.Value);
}
