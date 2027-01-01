using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;

namespace SimpleRecorder.Engine;

public sealed record RecordingStats(TimeSpan Elapsed, long Bytes, long Frames, long Fresh, long Dropped, double SecondsBehind);

/// <summary>One recording: a steady frame clock over the screen capture, two audio tracks on the same clock, and ffmpeg
/// encoding all three from pipes. It writes MKV, so whatever was recorded survives a crash or power cut.</summary>
public sealed class RecordingSession
{
    readonly Settings _s;
    readonly MonitorInfo _monitor;
    readonly CaptureTarget _target;
    readonly GpuInfo _gpu;
    readonly AudioSource _desktop;
    readonly AudioSource? _mic;
    readonly string _ffmpeg;
    readonly int _width, _height;
    readonly string _mkv;
    readonly List<string> _args;
    readonly ConcurrentQueue<string> _log = new();
    readonly ConcurrentBag<byte[]> _free = [];
    readonly BlockingCollection<(byte[]? Frame, long Count)> _frames = [];
    readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly string _pipe = "SimpleRecorder-" + Guid.NewGuid().ToString("N");
    volatile bool _stop, _broken;
    long _ticks, _written, _dropped, _fresh, _start;

    /// <summary>Completes with the finished file, or fails with a readable reason.</summary>
    public Task<string> Completion { get; private set; } = null!;
    public Task Started => _started.Task;
    public GpuInfo CaptureGpu => _gpu;
    public MonitorInfo Monitor => _monitor;
    public string CommandLine => string.Join(' ', _args.Select(a => a.Contains(' ') ? $"\"{a}\"" : a));

    RecordingSession(Settings s, EncoderInfo encoder, CaptureTarget target, GpuInfo gpu, string ffmpeg, AudioSource desktop, AudioSource? mic)
    {
        (_s, _target, _monitor, _gpu, _ffmpeg, _desktop, _mic) = (s, target, target.Monitor, gpu, ffmpeg, desktop, mic);
        // Encoders want even sizes.
        _width = (s.Width > 0 ? s.Width : target.Width) & ~1;
        _height = (s.Height > 0 ? s.Height : target.Height) & ~1;
        Directory.CreateDirectory(s.Folder);
        string stem = Path.Combine(s.Folder, DateTime.Now.ToString("yyyy-MM-dd HH-mm-ss"));
        _mkv = stem + ".mkv";
        for (int i = 2; File.Exists(_mkv) || File.Exists(Path.ChangeExtension(_mkv, ".mp4")); i++) _mkv = $"{stem} ({i}).mkv";

        string[] audio = ["-thread_queue_size", "1024", "-probesize", "32", "-analyzeduration", "0", "-f", "f32le", "-ar", "48000", "-ch_layout", "stereo", "-i"];
        _args = ["-hide_banner", "-nostats", "-v", "warning", "-n",
            "-thread_queue_size", "4", "-probesize", "32", "-analyzeduration", "0",
            "-f", "rawvideo", "-pix_fmt", "nv12", "-s", $"{_width}x{_height}", "-framerate", s.Fps.ToString(),
            "-color_range", "tv", "-colorspace", "bt709", "-color_primaries", "bt709", "-color_trc", "bt709", "-i", PipePath("v"),
            .. audio, PipePath("a1")];
        if (mic != null) _args.AddRange([.. audio, PipePath("a2")]);
        // Input 1 is always the desktop and input 2 the microphone; only their order in the file changes.
        (string Input, string Title)[] tracks = mic == null ? [("1:a", "Desktop audio")]
            : s.MicFirst ? [("2:a", "Microphone"), ("1:a", "Desktop audio")]
            : [("1:a", "Desktop audio"), ("2:a", "Microphone")];
        _args.AddRange(["-map", "0:v"]);
        foreach (var t in tracks) _args.AddRange(["-map", t.Input]);
        _args.AddRange(Encoders.Arguments(encoder, s));
        _args.AddRange(["-color_range", "tv", "-colorspace", "bt709", "-color_primaries", "bt709", "-color_trc", "bt709",
            "-c:a", "aac", "-b:a", $"{s.AudioKbps}k"]);
        for (int i = 0; i < tracks.Length; i++)
            _args.AddRange([$"-metadata:s:a:{i}", "title=" + tracks[i].Title, $"-disposition:a:{i}", i == 0 ? "default" : "0"]);
        _args.AddRange(["-max_interleave_delta", "0", _mkv]);
    }

    string PipePath(string name) => $@"\\.\pipe\{_pipe}-{name}";

    /// <summary>Automatic: the NVIDIA card if there is one, even for an AMD encoder. A small integrated chip that also draws the
    /// desktop runs near its limit when it has to convert 4K60 as well, and then frames get repeated (see README).</summary>
    public static GpuInfo PickCaptureGpu(Settings s, MonitorInfo m, List<GpuInfo> gpus) =>
        gpus.FirstOrDefault(g => g.Name == s.CaptureGpu) ?? gpus.FirstOrDefault(g => g.IsNvidia) ?? m.Gpu;

    public static RecordingSession Start(Settings s, EncoderInfo encoder, List<GpuInfo> gpus, string ffmpeg,
        AudioSource desktop, AudioSource? mic)
    {
        // HDR and its brightness can be switched at any time, so look again now.
        var target = AppWindows.Resolve(s, Displays.Enumerate().Monitors);
        var r = new RecordingSession(s.Clone(), encoder, target, PickCaptureGpu(s, target.Monitor, gpus), ffmpeg, desktop, mic);
        r.Completion = Task.Factory.StartNew(r.Run, TaskCreationOptions.LongRunning);
        r.Completion.ContinueWith(t => r._started.TrySetException(t.Exception!.InnerExceptions), TaskContinuationOptions.OnlyOnFaulted);
        _ = r.Started.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        return r;
    }

    public void Stop() => _stop = true;
    /// <summary>Set when the recording ended by itself.</summary>
    public string? StopReason { get; private set; }

    public RecordingStats Stats
    {
        get
        {
            long ticks = Interlocked.Read(ref _ticks), written = Interlocked.Read(ref _written);
            long bytes = 0;
            try { using var f = new FileStream(_mkv, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); bytes = f.Length; }
            catch (IOException) { }
            return new(TimeSpan.FromSeconds((double)ticks / _s.Fps), bytes, written, Interlocked.Read(ref _fresh), Interlocked.Read(ref _dropped), (double)(ticks - written) / _s.Fps);
        }
    }

    string Run()
    {
        Thread.CurrentThread.Priority = ThreadPriority.Highest;
        using var capture = new ScreenCapture(_target, _gpu.Index, _width, _height, _s.Fps, _s.ShowCursor,
            _monitor.Hdr ? new HdrToneMap(_monitor.SdrWhiteNits, _monitor.PeakNits, _s.KeepHdrHighlights) : null);

        // The first picture has to be there before the clock starts, or the video would open with black.
        var wait = Stopwatch.StartNew();
        while (!capture.Grab())
        {
            if (wait.ElapsedMilliseconds > 5000) throw new InvalidOperationException("No picture arrived within 5 seconds. Is the monitor on, or the game still loading?");
            Thread.Sleep(2);
        }

        using var videoPipe = Pipe("v", capture.FrameBytes);
        using var desktopPipe = Pipe("a1", 1 << 16);
        using var micPipe = _mic == null ? null : Pipe("a2", 1 << 16);
        using var process = Process.Start(Encoders.StartInfo(_ffmpeg, _args))!;
        process.ErrorDataReceived += (_, e) =>
        {
            if (string.IsNullOrWhiteSpace(e.Data)) return;
            _log.Enqueue(e.Data);
            while (_log.Count > 30) _log.TryDequeue(out string? _);
        };
        process.BeginErrorReadLine();
        // If ffmpeg dies, the pipe writers must not wait for it for ever.
        using var gone = new CancellationTokenSource();
        var exit = process.WaitForExitAsync().ContinueWith(_ => { if (!_frames.IsCompleted) _broken = true; gone.Cancel(); });

        _start = Clock.Now;
        // The capture keeps one picture in hand, so the image is a frame old: start the sound a frame earlier to match.
        long audioStart = _start - Clock.Second / _s.Fps;
        var desktop = new TrackWriter(audioStart);
        var mic = _mic == null ? null : new TrackWriter(audioStart);
        var writers = new List<Task> { Writer(() => WriteVideo(videoPipe, gone.Token)), Writer(() => WriteAudio(desktopPipe, desktop, gone.Token)) };
        if (mic != null) writers.Add(Writer(() => WriteAudio(micPipe!, mic, gone.Token)));
        _desktop.Writer = desktop;
        if (_mic != null) _mic.Writer = mic;
        try
        {
            _started.TrySetResult();
            FrameLoop(capture, desktop, mic);
            // The sound is cut to exactly the video's length; the last packets need a moment to arrive.
            long end = audioStart + (long)(_ticks * (double)Clock.Second / _s.Fps);
            desktop.SetEnd(end);
            mic?.SetEnd(end);
            Thread.Sleep(150);
            desktop.Finish(end);
            mic?.Finish(end);
        }
        finally
        {
            _desktop.Writer = null;
            if (_mic != null) _mic.Writer = null;
            _frames.CompleteAdding();
            desktop.Finish(Clock.Now);
            mic?.Finish(Clock.Now);
        }
        Task.WaitAll([.. writers]);
        process.WaitForExit();
        exit.Wait();
        if (process.ExitCode != 0 || _broken)
            throw new InvalidOperationException("The encoder stopped: " +
                (_log.IsEmpty ? $"ffmpeg ended with code {process.ExitCode}" : string.Join(Environment.NewLine, _log.TakeLast(6))));
        return _s.Container == "mp4" ? ToMp4() : _mkv;
    }

    void FrameLoop(ScreenCapture capture, TrackWriter desktop, TrackWriter? mic)
    {
        using var timer = new PreciseTimer();
        long pending = 1; // ticks the frame on the GPU stands for; frame 0 was grabbed before the clock started
        _ticks = 1;
        while (!_stop && !_broken)
        {
            if (_target.Window != 0 && !AppWindows.Exists(_target.Window)) { StopReason = "stopped because the game or window closed"; break; }
            timer.WaitUntil(_start + (long)(_ticks * (double)Clock.Second / _s.Fps));
            // Normally 1. More when Windows held this thread up: the last picture then stays on longer.
            long due = Math.Max(1, (Clock.Now - _start) * _s.Fps / Clock.Second + 1 - _ticks);
            bool hadPending = capture.Pending;
            if (capture.Grab())
            {
                Interlocked.Increment(ref _fresh);
                if (hadPending) Fetch(capture, true, pending + due - 1);
                else if (due > 1) _frames.Add((null, due - 1));
                pending = 1;
            }
            else if (hadPending) Fetch(capture, false, pending + due);
            else _frames.Add((null, due));
            Interlocked.Add(ref _ticks, due);
            long quiet = Clock.Now - Clock.Second / 2;
            desktop.PadTo(quiet);
            mic?.PadTo(quiet);
        }
        if (capture.Pending) Fetch(capture, false, pending);
    }

    void Fetch(ScreenCapture capture, bool beforeLast, long count)
    {
        // Grows only when needed: normally 2 or 3 buffers, more while the encoder starts up or hits a hard moment.
        if (!_free.TryTake(out var buffer) && (long)_buffers * capture.FrameBytes < MaxBuffered)
        {
            buffer = GC.AllocateUninitializedArray<byte>(capture.FrameBytes, pinned: true);
            _buffers++;
        }
        if (buffer != null)
        {
            capture.Read(buffer, beforeLast);
            _frames.Add((buffer, count));
        }
        else
        {
            // The encoder is behind: skip this picture and hold the previous one, which keeps the timing right.
            capture.Read(_scrap ??= new byte[capture.FrameBytes], beforeLast);
            _frames.Add((null, count));
            Interlocked.Increment(ref _dropped);
        }
    }
    byte[]? _scrap;
    int _buffers;
    const long MaxBuffered = 1_000_000_000; // 80 frames of 4K

    void WriteVideo(NamedPipeServerStream pipe, CancellationToken gone)
    {
        pipe.WaitForConnectionAsync(gone).GetAwaiter().GetResult();
        byte[]? last = null;
        foreach (var (frame, count) in _frames.GetConsumingEnumerable(gone))
        {
            if (frame != null)
            {
                if (last != null) _free.Add(last);
                last = frame;
            }
            for (long i = 0; i < count; i++)
            {
                pipe.Write(last!);
                Interlocked.Increment(ref _written);
            }
        }
        pipe.WaitForPipeDrain();
        pipe.Disconnect();
    }

    static void WriteAudio(NamedPipeServerStream pipe, TrackWriter track, CancellationToken gone)
    {
        pipe.WaitForConnectionAsync(gone).GetAwaiter().GetResult();
        foreach (var block in track.Queue.GetConsumingEnumerable(gone)) pipe.Write(block);
        pipe.WaitForPipeDrain();
        pipe.Disconnect();
    }

    Task Writer(Action work) => Task.Factory.StartNew(() =>
    {
        try { work(); }
        catch (Exception e) when (e is IOException or OperationCanceledException) { _broken = true; } // ffmpeg quit; its own message says why
    }, TaskCreationOptions.LongRunning);

    NamedPipeServerStream Pipe(string name, int buffer) =>
        new($"{_pipe}-{name}", PipeDirection.Out, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, 0, buffer);

    string ToMp4()
    {
        string mp4 = Path.ChangeExtension(_mkv, ".mp4");
        List<string> args = ["-v", "error", "-n", "-i", _mkv, "-map", "0", "-c", "copy", "-movflags", "+faststart"];
        if (_s.Encoder.StartsWith("hevc") || _s.Encoder == "libx265") args.AddRange(["-tag:v", "hvc1"]);
        args.Add(mp4);
        using var p = Process.Start(Encoders.StartInfo(_ffmpeg, args))!;
        string error = p.StandardError.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0)
            throw new InvalidOperationException($"The recording is safe in {_mkv}, but making the MP4 failed: {error}");
        File.Delete(_mkv);
        return mp4;
    }
}

/// <summary>Sleeps to well under a millisecond, which Thread.Sleep can't.</summary>
sealed class PreciseTimer : IDisposable
{
    readonly nint _timer = CreateWaitableTimerExW(0, 0, 2 /* high resolution */, 0x1F0003);

    public void WaitUntil(long time)
    {
        long left = time - Clock.Now;
        if (left <= 0) return;
        long due = -left;
        if (_timer == 0 || !SetWaitableTimer(_timer, ref due, 0, 0, 0, false)) { Thread.Sleep((int)(left / 10_000)); return; }
        WaitForSingleObject(_timer, 1000);
    }

    public void Dispose() { if (_timer != 0) CloseHandle(_timer); }

    [DllImport("kernel32")] static extern nint CreateWaitableTimerExW(nint attributes, nint name, uint flags, uint access);
    [DllImport("kernel32")] static extern bool SetWaitableTimer(nint timer, ref long due, int period, nint routine, nint arg, bool resume);
    [DllImport("kernel32")] static extern uint WaitForSingleObject(nint handle, uint ms);
    [DllImport("kernel32")] static extern bool CloseHandle(nint handle);
}
