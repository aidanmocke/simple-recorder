using System.Runtime.InteropServices;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using ApiInformation = Windows.Foundation.Metadata.ApiInformation;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;

namespace SimpleRecorder.Engine;

/// <summary>Grabs a monitor or a window with Windows Graphics Capture on whichever GPU is asked for (Windows moves the picture
/// across when the monitor hangs off the other one), then scales it and converts it to NV12 on that GPU,
/// so only the small, finished frame has to come back to system memory. Use from one thread.</summary>
public sealed class ScreenCapture : IDisposable
{
    const string SessionType = "Windows.Graphics.Capture.GraphicsCaptureSession";
    readonly ID3D11Device _device;
    readonly ID3D11DeviceContext _context;
    readonly ID3D11VideoDevice _videoDevice;
    readonly ID3D11VideoContext1 _video;
    readonly IDirect3DDevice _winrtDevice;
    readonly Direct3D11CaptureFramePool _pool;
    readonly GraphicsCaptureSession _session;
    readonly ID3D11Texture2D _nv12;
    readonly ID3D11Texture2D[] _staging = new ID3D11Texture2D[2];
    readonly int _width, _height;
    readonly nint _window;
    Vortice.RawRect _crop;
    readonly HdrToneMap? _hdr;
    readonly DirectXPixelFormat _format;
    ID3D11Texture2D? _input;
    ID3D11VideoProcessorEnumerator? _enumerator;
    ID3D11VideoProcessor? _processor;
    ID3D11VideoProcessorInputView? _inputView;
    ID3D11VideoProcessorOutputView? _outputView;
    readonly Queue<Direct3D11CaptureFrame> _waiting = new();
    const int PoolSize = 4;
    SizeInt32 _size;
    int _next;

    public int FrameBytes => _width * _height * 3 / 2;
    /// <summary>A frame was sent to the GPU and can be fetched with Read.</summary>
    public bool Pending { get; private set; }

    public ScreenCapture(CaptureTarget target, int gpuIndex, int width, int height, int fps, bool cursor, HdrToneMap? hdr = null)
    {
        (_width, _height, _hdr, _window) = (width, height, hdr, target.Window);
        _format = hdr == null ? DirectXPixelFormat.B8G8R8A8UIntNormalized : DirectXPixelFormat.R16G16B16A16Float;
        using (var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>())
        {
            factory.EnumAdapters1((uint)gpuIndex, out var adapter).CheckError();
            using (adapter)
                D3D11.D3D11CreateDevice(adapter, DriverType.Unknown, DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport,
                    [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0], out _device!, out _context!).CheckError();
        }
        using (var mt = _device.QueryInterface<ID3D11Multithread>()) mt.SetMultithreadProtected(true);
        using (var dxgi = _device.QueryInterface<IDXGIDevice>())
        {
            // Keeps the recording smooth when a game has the card at 100%. Windows may refuse; that's harmless.
            try { dxgi.SetGPUThreadPriority(7); } catch (SharpGen.Runtime.SharpGenException) { }
            Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(dxgi.NativePointer, out nint p));
            _winrtDevice = MarshalInterface<IDirect3DDevice>.FromAbi(p);
            Marshal.Release(p);
        }
        _videoDevice = _device.QueryInterface<ID3D11VideoDevice>();
        _video = _context.QueryInterface<ID3D11VideoContext1>();

        var desc = new Texture2DDescription(Format.NV12, (uint)width, (uint)height, 1, 1, BindFlags.RenderTarget);
        _nv12 = _device.CreateTexture2D(desc);
        desc.BindFlags = BindFlags.None;
        desc.Usage = ResourceUsage.Staging;
        desc.CPUAccessFlags = CpuAccessFlags.Read;
        for (int i = 0; i < _staging.Length; i++) _staging[i] = _device.CreateTexture2D(desc);

        var item = (_window != 0 ? GraphicsCaptureItem.TryCreateFromWindowId(new Windows.UI.WindowId((ulong)_window))
            : GraphicsCaptureItem.TryCreateFromDisplayId(new DisplayId((ulong)target.Monitor.Handle)))
            ?? throw new InvalidOperationException("Windows couldn't open that for capture.");
        _size = item.Size;
        _pool = Direct3D11CaptureFramePool.CreateFreeThreaded(_winrtDevice, _format, PoolSize, _size);
        _session = _pool.CreateCaptureSession(item);
        _session.IsCursorCaptureEnabled = cursor;
        if (ApiInformation.IsPropertyPresent(SessionType, "IsBorderRequired"))
            try
            {
                GraphicsCaptureAccess.RequestAccessAsync(GraphicsCaptureAccessKind.Borderless).AsTask().Wait(2000);
                _session.IsBorderRequired = false;
            }
            catch (Exception e) when (e is AggregateException or UnauthorizedAccessException or COMException) { }
        if (ApiInformation.IsPropertyPresent(SessionType, "MinUpdateInterval"))
            _session.MinUpdateInterval = TimeSpan.FromSeconds(0.5 / fps);
        _session.StartCapture();
    }

    /// <summary>Takes the next picture, if the screen changed, and sends it through the GPU.</summary>
    public bool Grab()
    {
        // The monitor and the recording don't tick together, so now and then two pictures land in one tick and none in the
        // next. Keeping one in hand evens that out; a third waiting means the screen is faster than the video, so skip.
        while (_pool.TryGetNextFrame() is { } f) _waiting.Enqueue(f);
        while (_waiting.Count > 2) _waiting.Dequeue().Dispose();
        if (!_waiting.TryDequeue(out var frame)) return false;
        using (frame)
        {
            var size = frame.ContentSize;
            if (size.Width != _size.Width || size.Height != _size.Height)
            {
                // The game changed the screen's resolution: carry on at the new one, scaled to the same video size.
                if (size.Width <= 0 || size.Height <= 0) return false;
                _size = size;
                ReleaseProcessor();
                while (_waiting.TryDequeue(out var old)) old.Dispose();
                _pool.Recreate(_winrtDevice, _format, PoolSize, size);
                return false;
            }
            var crop = _window == 0 ? new Vortice.RawRect(0, 0, _size.Width, _size.Height) : AppWindows.ClientArea(_window, _size.Width, _size.Height);
            if (_processor != null && !crop.Equals(_crop)) ReleaseProcessor();
            _crop = crop;
            if (_processor == null) CreateProcessor();
            var access = frame.Surface.As<IDirect3DDxgiInterfaceAccess>();
            var iid = typeof(ID3D11Texture2D).GUID;
            using var texture = new ID3D11Texture2D(access.GetInterface(in iid));
            if (_hdr != null) _hdr.Apply(_context, texture, _size.Width, _size.Height);
            else _context.CopyResource(_input!, texture);
        }
        var stream = new VideoProcessorStream { Enable = true, InputSurface = _inputView! };
        _video.VideoProcessorBlt(_processor!, _outputView!, 0, 1, [stream]).CheckError();
        _context.CopyResource(_staging[_next], _nv12);
        _context.Flush();
        _next ^= 1;
        Pending = true;
        return true;
    }

    /// <summary>Copies out the pending frame: the one before the last Grab when that Grab just succeeded.</summary>
    public unsafe void Read(byte[] target, bool beforeLast)
    {
        var texture = _staging[beforeLast ? _next : _next ^ 1];
        var map = _context.Map(texture, 0, MapMode.Read);
        try
        {
            byte* src = (byte*)map.DataPointer;
            int rows = _height * 3 / 2;
            fixed (byte* dst = target)
                if (map.RowPitch == _width) Buffer.MemoryCopy(src, dst, target.Length, (long)_width * rows);
                else for (int y = 0; y < rows; y++)
                    Buffer.MemoryCopy(src + (long)y * map.RowPitch, dst + (long)y * _width, _width, _width);
        }
        finally { _context.Unmap(texture, 0); }
        if (!beforeLast) Pending = false;
    }

    void CreateProcessor()
    {
        _input = _hdr != null ? _hdr.CreateTextures(_device, _size.Width, _size.Height)
            : _device.CreateTexture2D(new Texture2DDescription(Format.B8G8R8A8_UNorm, (uint)_size.Width, (uint)_size.Height, 1, 1,
            BindFlags.RenderTarget | BindFlags.ShaderResource));
        var content = new VideoProcessorContentDescription
        {
            InputFrameFormat = VideoFrameFormat.Progressive,
            InputWidth = (uint)_size.Width, InputHeight = (uint)_size.Height,
            OutputWidth = (uint)_width, OutputHeight = (uint)_height,
            InputFrameRate = new Rational(60, 1), OutputFrameRate = new Rational(60, 1),
            Usage = VideoUsage.OptimalSpeed,
        };
        _videoDevice.CreateVideoProcessorEnumerator(ref content, out _enumerator).CheckError();
        _videoDevice.CreateVideoProcessor(_enumerator, 0, out _processor).CheckError();
        _videoDevice.CreateVideoProcessorInputView(_input, _enumerator, new VideoProcessorInputViewDescription
        { ViewDimension = VideoProcessorInputViewDimension.Texture2D }, out _inputView).CheckError();
        _videoDevice.CreateVideoProcessorOutputView(_nv12, _enumerator, new VideoProcessorOutputViewDescription
        { ViewDimension = VideoProcessorOutputViewDimension.Texture2D }, out _outputView).CheckError();

        _video.VideoProcessorSetStreamFrameFormat(_processor, 0, VideoFrameFormat.Progressive);
        _video.VideoProcessorSetStreamAutoProcessingMode(_processor, 0, false);
        _video.VideoProcessorSetStreamColorSpace1(_processor, 0, ColorSpaceType.RgbFullG22NoneP709);
        _video.VideoProcessorSetOutputColorSpace1(_processor, ColorSpaceType.YcbcrStudioG22LeftP709);

        // Keep the picture's shape: black bars instead of stretching when the video has another aspect ratio.
        int cw = _crop.Right - _crop.Left, ch = _crop.Bottom - _crop.Top;
        double scale = Math.Min((double)_width / cw, (double)_height / ch);
        int w = (int)Math.Round(cw * scale) & ~1, h = (int)Math.Round(ch * scale) & ~1;
        int x = (_width - w) / 2 & ~1, y = (_height - h) / 2 & ~1;
        _video.VideoProcessorSetStreamSourceRect(_processor, 0, true, _crop);
        _video.VideoProcessorSetStreamDestRect(_processor, 0, true, new Vortice.RawRect(x, y, x + w, y + h));
        _video.VideoProcessorSetOutputTargetRect(_processor, true, new Vortice.RawRect(0, 0, _width, _height));
    }

    void ReleaseProcessor()
    {
        _inputView?.Dispose(); _outputView?.Dispose(); _processor?.Dispose(); _enumerator?.Dispose(); _input?.Dispose();
        _inputView = null; _outputView = null; _processor = null; _enumerator = null; _input = null;
    }

    public void Dispose()
    {
        _session.Dispose();
        while (_waiting.TryDequeue(out var frame)) frame.Dispose();
        _pool.Dispose();
        ReleaseProcessor();
        _hdr?.Dispose();
        foreach (var s in _staging) s.Dispose();
        _nv12.Dispose();
        _winrtDevice.Dispose();
        _video.Dispose(); _videoDevice.Dispose(); _context.Dispose(); _device.Dispose();
    }

    [ComImport, Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDirect3DDxgiInterfaceAccess { nint GetInterface(in Guid iid); }

    [DllImport("d3d11")] static extern int CreateDirect3D11DeviceFromDXGIDevice(nint dxgiDevice, out nint graphicsDevice);
}
