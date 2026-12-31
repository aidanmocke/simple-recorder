using System.Runtime.InteropServices;
using System.Text;
using Vortice.DXGI;

namespace SimpleRecorder.Engine;

public sealed record GpuInfo(int Index, string Name, uint VendorId)
{
    public bool IsNvidia => VendorId == 0x10DE;
    public bool IsAmd => VendorId is 0x1002 or 0x1022;
    public bool IsIntel => VendorId == 0x8086;
    public override string ToString() => Name;
}

public sealed record MonitorInfo(string DeviceName, string FriendlyName, nint Handle, int Width, int Height,
    double RefreshRate, bool Hdr, double SdrWhiteNits, double PeakNits, GpuInfo Gpu)
{
    public override string ToString() =>
        $"{FriendlyName}  ({Width}×{Height}, {RefreshRate:0.#} Hz{(Hdr ? ", HDR" : "")})";
}

/// <summary>Finds the graphics cards, and which monitor is plugged into which one.</summary>
public static class Displays
{
    public static (List<GpuInfo> Gpus, List<MonitorInfo> Monitors) Enumerate()
    {
        var gpus = new List<GpuInfo>();
        var monitors = new List<MonitorInfo>();
        var config = QueryConfig();
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        for (uint i = 0; factory.EnumAdapters1(i, out var adapter).Success; i++)
        {
            using (adapter)
            {
                var desc = adapter.Description1;
                if (desc.Flags.HasFlag(AdapterFlags.Software)) continue;
                var gpu = new GpuInfo((int)i, desc.Description.TrimEnd('\0'), (uint)desc.VendorId);
                gpus.Add(gpu);
                for (uint j = 0; adapter.EnumOutputs(j, out var output).Success; j++)
                {
                    using (output)
                    {
                        var o = output.Description;
                        string dev = o.DeviceName.TrimEnd('\0');
                        config.TryGetValue(dev, out var c);
                        var r = o.DesktopCoordinates;
                        monitors.Add(new MonitorInfo(dev, string.IsNullOrWhiteSpace(c.Name) ? dev : c.Name,
                            o.Monitor, r.Right - r.Left, r.Bottom - r.Top, c.Refresh, c.Hdr, c.White, Peak(output), gpu));
                    }
                }
            }
        }
        return (gpus, monitors);

        static double Peak(IDXGIOutput output)
        {
            using var o6 = output.QueryInterfaceOrNull<IDXGIOutput6>();
            return o6?.Description1.MaxLuminance is > 0 and var nits ? nits : 1000;
        }
    }

    // DisplayConfig is the only place that has the monitor's real name, exact refresh rate and HDR state.
    static Dictionary<string, (string Name, double Refresh, bool Hdr, double White)> QueryConfig()
    {
        const int pathSize = 72, modeSize = 64;
        var result = new Dictionary<string, (string, double, bool, double)>();
        if (GetDisplayConfigBufferSizes(2, out uint np, out uint nm) != 0) return result;
        var paths = new byte[np * pathSize];
        var modes = new byte[nm * modeSize];
        if (QueryDisplayConfig(2, ref np, paths, ref nm, modes, 0) != 0) return result;
        for (int i = 0; i < np; i++)
        {
            var p = paths.AsSpan(i * pathSize, pathSize);
            var target = p[20..];
            uint num = MemoryMarshal.Read<uint>(target[28..]), den = MemoryMarshal.Read<uint>(target[32..]);

            string gdi = Text(Info(1, 84, p[..8], p[8..12]), 20, 64);
            string name = Text(Info(2, 420, target[..8], target[8..12]), 36, 128);
            var color = Info(9, 32, target[..8], target[8..12]);
            bool hdr = color != null && (color[20] & 2) != 0;
            var level = Info(11, 24, target[..8], target[8..12]); // 1000 = 80 nits
            double white = level == null ? 80 : BitConverter.ToUInt32(level, 20) * 80 / 1000.0;
            if (gdi.Length > 0) result[gdi] = (name, den == 0 ? 0 : (double)num / den, hdr, white);
        }
        return result;

        static byte[]? Info(int type, int size, ReadOnlySpan<byte> luid, ReadOnlySpan<byte> id)
        {
            var b = new byte[size];
            BitConverter.TryWriteBytes(b.AsSpan(0), type);
            BitConverter.TryWriteBytes(b.AsSpan(4), size);
            luid.CopyTo(b.AsSpan(8));
            id.CopyTo(b.AsSpan(16));
            return DisplayConfigGetDeviceInfo(b) == 0 ? b : null;
        }
        static string Text(byte[]? b, int offset, int length) =>
            b == null ? "" : Encoding.Unicode.GetString(b, offset, length).Split('\0')[0];
    }

    [DllImport("user32")] static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);
    [DllImport("user32")] static extern int QueryDisplayConfig(uint flags, ref uint np, [Out] byte[] paths, ref uint nm, [Out] byte[] modes, nint topology);
    [DllImport("user32")] static extern int DisplayConfigGetDeviceInfo([In, Out] byte[] packet);
}
