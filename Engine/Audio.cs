using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace SimpleRecorder.Engine;

public sealed record AudioDevice(string? Id, string Name)
{
    public override string ToString() => Name;
}

/// <summary>Keeps one device open (for the level meter) and feeds a TrackWriter while recording.
/// Reopens by itself when the device is unplugged or Windows' default changes.</summary>
public sealed class AudioSource : IDisposable
{
    public const int Rate = 48000;
    readonly bool _desktop;
    readonly string? _id;
    readonly Thread _thread;
    volatile bool _stop;
    volatile TrackWriter? _writer;
    float _peak;

    public string? Error { get; private set; }
    public TrackWriter? Writer { get => _writer; set => _writer = value; }

    public AudioSource(bool desktop, string? deviceId)
    {
        _desktop = desktop;
        _id = deviceId;
        _thread = new Thread(Run) { IsBackground = true, Priority = ThreadPriority.Highest, Name = desktop ? "Desktop audio" : "Microphone" };
        _thread.Start();
    }

    /// <summary>Loudest sample since the last call.</summary>
    public float TakePeak() => Interlocked.Exchange(ref _peak, 0);

    public static List<AudioDevice> List(bool desktop)
    {
        using var e = new MMDeviceEnumerator();
        var list = new List<AudioDevice>();
        if (desktop) list.Add(new(null, "Windows default output"));
        foreach (var d in e.EnumerateAudioEndPoints(desktop ? DataFlow.Render : DataFlow.Capture, DeviceState.Active))
            using (d) list.Add(new(d.ID, d.FriendlyName));
        return list;
    }

    static string? DefaultId(MMDeviceEnumerator e)
    {
        if (!e.HasDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia)) return null;
        using var d = e.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        return d.ID;
    }

    void Run()
    {
        using var devices = new MMDeviceEnumerator();
        while (!_stop)
        {
            try { Capture(devices); }
            catch (Exception e) when (e is COMException or InvalidOperationException or ArgumentException or UnauthorizedAccessException)
            {
                Error = e.Message;
                for (int i = 0; i < 10 && !_stop; i++) Thread.Sleep(100);
            }
        }
    }

    unsafe void Capture(MMDeviceEnumerator devices)
    {
        string id = _id ?? DefaultId(devices) ?? throw new InvalidOperationException("No audio output found");
        using var device = devices.GetDevice(id);
        using var client = device.CreateAudioClient();
        var format = WaveFormat.CreateIeeeFloatWaveFormat(Rate, 2);
        var flags = AudioClientStreamFlags.AutoConvertPcm | AudioClientStreamFlags.SrcDefaultQuality;
        if (_desktop) flags |= AudioClientStreamFlags.Loopback;
        client.Initialize(AudioClientShareMode.Shared, flags, 2_000_000, 0, format, Guid.Empty);
        using var capture = client.AudioCaptureClient;
        client.Start();
        Error = null;
        var check = Stopwatch.StartNew();
        while (!_stop)
        {
            while (capture.GetNextPacketSize() > 0)
            {
                nint data = capture.GetBuffer(out int frames, out var f, out _, out long qpc);
                var samples = new ReadOnlySpan<float>((void*)data, frames * 2);
                bool silent = f.HasFlag(AudioClientBufferFlags.Silent);
                if (!silent)
                {
                    float peak = 0;
                    foreach (float v in samples) peak = Math.Max(peak, Math.Abs(v));
                    if (peak > _peak) _peak = peak;
                }
                if (f.HasFlag(AudioClientBufferFlags.TimestampError)) qpc = Clock.Now - frames * Clock.Second / Rate;
                _writer?.Write(qpc, samples, silent);
                capture.ReleaseBuffer(frames);
            }
            if (_id == null && check.ElapsedMilliseconds > 1000)
            {
                check.Restart();
                if (DefaultId(devices) != id) break;
            }
            Thread.Sleep(5);
        }
        client.Stop();
    }

    public void Dispose() { _stop = true; _thread.Join(2000); }
}

public static class Clock
{
    public const long Second = 10_000_000;
    /// <summary>Performance counter in 100 ns units: the same clock WASAPI stamps its packets with.</summary>
    public static long Now => (long)(Stopwatch.GetTimestamp() * ((double)Second / Stopwatch.Frequency));
}

/// <summary>Lays audio packets on the recording's timeline by their timestamps, so a track always starts at 0,
/// stays in sync over hours and is silent (not shorter) when the device sends nothing.</summary>
public sealed class TrackWriter(long start)
{
    const int Rate = AudioSource.Rate;
    const int JumpFrames = Rate / 50;     // 20 ms: a real gap
    const int DriftFrames = Rate / 500;   // 2 ms: clocks drifting apart
    readonly Lock _lock = new();
    long _written;
    long _limit = long.MaxValue;
    public BlockingCollection<byte[]> Queue { get; } = [];

    public void Write(long qpc, ReadOnlySpan<float> samples, bool silent)
    {
        lock (_lock)
        {
            int frames = samples.Length / 2;
            long at = (long)Math.Round((qpc - start) * (double)Rate / Clock.Second);
            long diff = at - _written;
            if (diff > JumpFrames) { Silence(diff); }
            else if (diff < -JumpFrames)
            {
                int skip = (int)Math.Min(-diff, frames);
                samples = samples[(skip * 2)..];
            }
            else if (diff < -DriftFrames && frames > 1) samples = samples[2..];
            else if (diff > DriftFrames && frames > 0) Emit(samples[..2], silent);
            Emit(samples, silent);
        }
    }

    /// <summary>Fills in silence up to the given moment, for devices that send nothing while quiet.</summary>
    public void PadTo(long qpc)
    {
        lock (_lock)
        {
            long n = (qpc - start) * Rate / Clock.Second - _written;
            if (n > 0) Silence(n);
        }
    }

    public void Finish(long end)
    {
        lock (_lock)
        {
            if (Queue.IsAddingCompleted) return;
            _limit = (end - start) * Rate / Clock.Second;
            PadTo(end);
            Queue.CompleteAdding();
        }
    }

    public void SetEnd(long end) { lock (_lock) _limit = (end - start) * Rate / Clock.Second; }

    void Silence(long frames)
    {
        while (frames > 0)
        {
            int n = (int)Math.Min(frames, Rate);
            Emit(new float[n * 2], true);
            frames -= n;
        }
    }

    void Emit(ReadOnlySpan<float> samples, bool silent)
    {
        long room = _limit - _written;
        if (room <= 0 || samples.IsEmpty || Queue.IsAddingCompleted) return;
        if (samples.Length / 2 > room) samples = samples[..(int)(room * 2)];
        var bytes = new byte[samples.Length * 4];
        if (!silent) MemoryMarshal.AsBytes(samples).CopyTo(bytes);
        Queue.Add(bytes);
        _written += samples.Length / 2;
    }
}
