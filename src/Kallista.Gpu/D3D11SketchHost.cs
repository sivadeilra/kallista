using System.Diagnostics;
using System.Runtime.InteropServices;
using Kallista.Canvas;
using Silk.NET.Core.Native;
using Silk.NET.Direct3D.Compilers;
using Silk.NET.Direct3D11;
using Silk.NET.DXGI;
using SkiaSharp;

namespace Kallista.Gpu;

/// <summary>
/// A WinForms control that owns a Direct3D 11 device and a swapchain bound to its
/// own HWND, and drives an <see cref="IGpuSketch"/> with a continuous, vsync-paced
/// render loop. Simulation and rendering happen entirely on the GPU; the CPU only
/// advances the clock, pumps messages and (optionally) reads back for screenshots.
/// </summary>
public sealed unsafe class D3D11SketchHost : Control
{
    private const uint DxgiUsageRenderTargetOutput = 1U << 5; // DXGI_USAGE_RENDER_TARGET_OUTPUT
    private const Format BackbufferFormat = Format.FormatB8G8R8A8Unorm;

    private readonly Stopwatch _clock = new();
    private readonly IGpuSketch _sketch;

    private D3D11 _d3d = null!;
    private D3DCompiler _compiler = null!;
    private GpuContext _ctx = null!;

    private ComPtr<ID3D11Device> _device;
    private ComPtr<ID3D11DeviceContext> _context;
    private ComPtr<IDXGISwapChain> _swapchain;
    private ComPtr<ID3D11RenderTargetView> _backbufferRtv;

    private bool _deviceReady;
    private bool _initialized;
    private double _lastTotalSeconds;
    private long _frameCount;
    private bool _idleHooked;
    private string? _pendingScreenshotPath;

    public event Action<FrameInfo>? FrameRendered;
    public event Action<string>? ScreenshotSaved;

    [System.ComponentModel.Browsable(false)]
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool Paused { get; set; }

    public void RequestScreenshot(string path) => _pendingScreenshotPath = path;
    public D3D11SketchHost(IGpuSketch sketch)
    {
        _sketch = sketch ?? throw new ArgumentNullException(nameof(sketch));
        SetStyle(
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.Opaque |
            ControlStyles.UserPaint |
            ControlStyles.Selectable,
            true);
        TabStop = true;
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        InitializeDevice();
        if (!_idleHooked)
        {
            Application.Idle += OnApplicationIdle;
            _idleHooked = true;
        }
        _clock.Start();
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        if (_idleHooked)
        {
            Application.Idle -= OnApplicationIdle;
            _idleHooked = false;
        }
        base.OnHandleDestroyed(e);
    }

    // We render in the loop and Present ourselves; suppress WinForms painting.
    protected override void OnPaintBackground(PaintEventArgs pevent) { }
    protected override void OnPaint(PaintEventArgs e) { }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        Focus();
        if (e.Button == MouseButtons.Left && _sketch is IPointerSketch ps)
        {
            Capture = true;
            ps.PointerDown(e.X, e.Y, Math.Max(1, ClientSize.Width), Math.Max(1, ClientSize.Height));
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if ((e.Button & MouseButtons.Left) != 0 && _sketch is IPointerSketch ps)
            ps.PointerDrag(e.X, e.Y, Math.Max(1, ClientSize.Width), Math.Max(1, ClientSize.Height));
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button == MouseButtons.Left && _sketch is IPointerSketch ps)
        {
            Capture = false;
            ps.PointerUp();
        }
    }

    private void InitializeDevice()
    {
        // The non-obsolete GetApi overload takes an INativeWindow from Silk.NET.Windowing,
        // which we deliberately don't use (we bind to a WinForms HWND). The swapchain-provider
        // overload is the correct headless entry point here.
#pragma warning disable CS0618
        _d3d = D3D11.GetApi();
#pragma warning restore CS0618
        _compiler = D3DCompiler.GetApi();

        var (w, h) = ClientPixelSize();

        var scDesc = new SwapChainDesc
        {
            BufferDesc = new ModeDesc
            {
                Width = (uint)w,
                Height = (uint)h,
                Format = BackbufferFormat,
                RefreshRate = new Rational(60, 1),
            },
            SampleDesc = new SampleDesc(1, 0),
            BufferUsage = DxgiUsageRenderTargetOutput,
            BufferCount = 2,
            OutputWindow = Handle,
            Windowed = 1,
            SwapEffect = SwapEffect.FlipDiscard,
            Flags = 0,
        };

        ComPtr<IDXGISwapChain> swapchain = default;
        ComPtr<ID3D11Device> device = default;
        ComPtr<ID3D11DeviceContext> context = default;

        SilkMarshal.ThrowHResult(
            _d3d.CreateDeviceAndSwapChain(
                (ComPtr<IDXGIAdapter>)default,
                D3DDriverType.Hardware,
                (nint)0,
                (uint)CreateDeviceFlag.BgraSupport,
                (D3DFeatureLevel*)null,
                0,
                D3D11.SdkVersion,
                &scDesc,
                swapchain.GetAddressOf(),
                device.GetAddressOf(),
                (D3DFeatureLevel*)null,
                context.GetAddressOf()));

        _swapchain = swapchain;
        _device = device;
        _context = context;

        CreateBackbufferRtv(w, h);

        _ctx = new GpuContext
        {
            D3D = _d3d,
            Compiler = _compiler,
            Device = _device,
            Context = _context,
            Width = w,
            Height = h,
            BackbufferRtv = _backbufferRtv,
        };

        _deviceReady = true;
    }

    private void CreateBackbufferRtv(int w, int h)
    {
        ComPtr<ID3D11Texture2D> backbuffer = default;
        SilkMarshal.ThrowHResult(
            _swapchain.GetBuffer(0, SilkMarshal.GuidPtrOf<ID3D11Texture2D>(), (void**)backbuffer.GetAddressOf()));

        ComPtr<ID3D11RenderTargetView> rtv = default;
        SilkMarshal.ThrowHResult(
            _device.CreateRenderTargetView(
                (ID3D11Resource*)backbuffer.Handle, (RenderTargetViewDesc*)null, rtv.GetAddressOf()));
        backbuffer.Dispose();
        _backbufferRtv = rtv;
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        if (!_deviceReady)
            return;

        var (w, h) = ClientPixelSize();

        _backbufferRtv.Dispose();
        _backbufferRtv = default;

        SilkMarshal.ThrowHResult(
            _swapchain.ResizeBuffers(0, (uint)w, (uint)h, Format.FormatUnknown, 0));

        CreateBackbufferRtv(w, h);
        _ctx.Width = w;
        _ctx.Height = h;
        _ctx.BackbufferRtv = _backbufferRtv;

        if (_initialized)
            _sketch.Resize(_ctx);
    }

    private void OnApplicationIdle(object? sender, EventArgs e)
    {
        while (IsMessageQueueEmpty())
        {
            if (Paused)
            {
                Thread.Sleep(8);
                continue;
            }
            RenderFrame();
        }
    }

    private void RenderFrame()
    {
        if (!_deviceReady || Width <= 0 || Height <= 0)
            return;

        if (!_initialized)
        {
            _sketch.Initialize(_ctx);
            _initialized = true;
            _lastTotalSeconds = _clock.Elapsed.TotalSeconds;
        }

        double now = _clock.Elapsed.TotalSeconds;
        double delta = now - _lastTotalSeconds;
        _lastTotalSeconds = now;

        var frame = new FrameInfo(_ctx.Width, _ctx.Height, now, delta, _frameCount);

        // Default the output to the backbuffer with a full-surface viewport.
        var viewport = new Viewport(0, 0, _ctx.Width, _ctx.Height, 0, 1);
        _context.RSSetViewports(1, &viewport);
        _context.OMSetRenderTargets(1, _backbufferRtv.GetAddressOf(), (ID3D11DepthStencilView*)null);

        _sketch.Render(_ctx, frame);

        if (_pendingScreenshotPath is { } path)
        {
            _pendingScreenshotPath = null;
            CaptureScreenshot(path);
        }

        _swapchain.Present(1, 0);
        _frameCount++;
        FrameRendered?.Invoke(frame);
    }

    private void CaptureScreenshot(string path)
    {
        ComPtr<ID3D11Texture2D> backbuffer = default;
        if (HResult.IndicatesFailure(_swapchain.GetBuffer(0, SilkMarshal.GuidPtrOf<ID3D11Texture2D>(), (void**)backbuffer.GetAddressOf())))
            return;

        Texture2DDesc desc = default;
        backbuffer.GetDesc(ref desc);
        desc.Usage = Usage.Staging;
        desc.BindFlags = 0;
        desc.CPUAccessFlags = (uint)CpuAccessFlag.Read;
        desc.MiscFlags = 0;

        ComPtr<ID3D11Texture2D> staging = default;
        if (HResult.IndicatesFailure(_device.CreateTexture2D(in desc, null, staging.GetAddressOf())))
        {
            backbuffer.Dispose();
            return;
        }

        _context.CopyResource((ID3D11Resource*)staging.Handle, (ID3D11Resource*)backbuffer.Handle);

        MappedSubresource mapped = default;
        if (HResult.IndicatesSuccess(_context.Map((ID3D11Resource*)staging.Handle, 0, Map.Read, 0, ref mapped)))
        {
            var info = new SKImageInfo((int)desc.Width, (int)desc.Height, SKColorType.Bgra8888, SKAlphaType.Unpremul);
            using (var image = SKImage.FromPixelCopy(info, (nint)mapped.PData, (int)mapped.RowPitch))
            using (var data = image.Encode(SKEncodedImageFormat.Png, 100))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using var stream = File.OpenWrite(path);
                data.SaveTo(stream);
            }
            _context.Unmap((ID3D11Resource*)staging.Handle, 0);
            ScreenshotSaved?.Invoke(path);
        }

        staging.Dispose();
        backbuffer.Dispose();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && _deviceReady)
        {
            _deviceReady = false;
            if (_idleHooked)
            {
                Application.Idle -= OnApplicationIdle;
                _idleHooked = false;
            }
            _context.ClearState();
            _context.Flush();
            _sketch.Dispose();
            _backbufferRtv.Dispose();
            _swapchain.Dispose();
            _context.Dispose();
            _device.Dispose();
        }
        base.Dispose(disposing);
    }

    [DllImport("user32.dll")]
    private static extern bool PeekMessage(out NativeMessage message, IntPtr handle, uint filterMin, uint filterMax, uint flags);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMessage
    {
        public IntPtr Handle;
        public uint Message;
        public IntPtr WParameter;
        public IntPtr LParameter;
        public uint Time;
        public System.Drawing.Point Location;
    }

    private static bool IsMessageQueueEmpty() => !PeekMessage(out _, IntPtr.Zero, 0, 0, 0);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hWnd, out Rect rect);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    /// <summary>
    /// The client area in true physical pixels. Under Per-Monitor-V2 DPI awareness this
    /// matches the screen 1:1, so the swapchain presents without any DWM rescaling
    /// (which is what caused the fine banding on high-DPI displays).
    /// </summary>
    private (int Width, int Height) ClientPixelSize()
    {
        if (GetClientRect(Handle, out Rect r))
        {
            int w = r.Right - r.Left;
            int h = r.Bottom - r.Top;
            if (w > 0 && h > 0)
                return (w, h);
        }
        return (Math.Max(1, Width), Math.Max(1, Height));
    }
}
