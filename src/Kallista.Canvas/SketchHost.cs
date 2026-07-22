using System.Diagnostics;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using SkiaSharp;

namespace Kallista.Canvas;

/// <summary>
/// A WinForms drawing surface that hosts an <see cref="ISketch"/> and drives it
/// with a continuous, high-frame-rate render loop. Rendering uses SkiaSharp's
/// CPU raster backend into a shared bitmap that is blitted to the control, which
/// keeps the dependency surface tiny and rock-solid on modern .NET.
/// </summary>
public sealed class SketchHost : Control
{
    private readonly Stopwatch _clock = new();
    private ISketch? _sketch;
    private bool _initialized;
    private double _lastTotalSeconds;
    private long _frameCount;
    private bool _idleHooked;
    private string? _pendingScreenshotPath;

    private Bitmap? _backBuffer;
    private int _bufferWidth;
    private int _bufferHeight;
    private double _lastRenderTime;
    private int _targetFps = 60;

    /// <summary>
    /// Target frames per second for the render loop. Values &lt;= 0 mean uncapped.
    /// Capping keeps CPU usage sane and makes time-based effects predictable.
    /// </summary>
    [System.ComponentModel.Browsable(false)]
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public int TargetFps
    {
        get => _targetFps;
        set => _targetFps = value;
    }

    /// <summary>Raised after every rendered frame with the frame's info.</summary>
    public event Action<FrameInfo>? FrameRendered;

    /// <summary>Raised after a screenshot is written to disk, with its full path.</summary>
    public event Action<string>? ScreenshotSaved;

    /// <summary>When true, the render loop is paused (the last frame stays on screen).</summary>
    [System.ComponentModel.Browsable(false)]
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool Paused { get; set; }

    /// <summary>Request that the next rendered frame be saved as a PNG to the given path.</summary>
    public void RequestScreenshot(string path) => _pendingScreenshotPath = path;

    public SketchHost()
    {
        SetStyle(
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.Opaque |
            ControlStyles.UserPaint |
            ControlStyles.Selectable,
            true);
        TabStop = true;
    }

    /// <summary>The sketch currently being displayed. Assigning re-initializes on the next frame.</summary>
    [System.ComponentModel.Browsable(false)]
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public ISketch? Sketch
    {
        get => _sketch;
        set
        {
            _sketch = value;
            _initialized = false;
            _frameCount = 0;
            _lastTotalSeconds = 0;
            _clock.Restart();
        }
    }

    private FrameInfo CurrentFrame(double delta) => new(
        Width: Math.Max(1, Width),
        Height: Math.Max(1, Height),
        TotalSeconds: _clock.Elapsed.TotalSeconds,
        DeltaSeconds: delta,
        FrameCount: _frameCount);

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        if (_idleHooked)
            return;
        Application.Idle += OnApplicationIdle;
        _idleHooked = true;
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

    private void OnApplicationIdle(object? sender, EventArgs e)
    {
        // Keep the loop alive while the message queue is empty, but pace it to the
        // target frame rate and yield the CPU between frames instead of busy-spinning.
        while (IsMessageQueueEmpty())
        {
            double interval = _targetFps > 0 ? 1.0 / _targetFps : 0.0;
            double now = _clock.Elapsed.TotalSeconds;
            if (now - _lastRenderTime >= interval)
            {
                _lastRenderTime = now;
                Invalidate(); // posts WM_PAINT, which ends this idle pass
            }
            else
            {
                Thread.Sleep(1);
            }
        }
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        if (_initialized)
            _sketch?.Resize(CurrentFrame(0));
    }

    // Suppress background erase to avoid flicker; we paint every pixel ourselves.
    protected override void OnPaintBackground(PaintEventArgs pevent) { }

    protected override void OnPaint(PaintEventArgs e)
    {
        int w = Math.Max(1, Width);
        int h = Math.Max(1, Height);
        EnsureBackBuffer(w, h);

        if (_sketch is null)
        {
            e.Graphics.Clear(System.Drawing.Color.FromArgb(10, 10, 12));
            return;
        }

        var data = _backBuffer!.LockBits(
            new Rectangle(0, 0, w, h),
            ImageLockMode.ReadWrite,
            PixelFormat.Format32bppPArgb);

        try
        {
            var info = new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var surface = SKSurface.Create(info, data.Scan0, data.Stride);
            var canvas = surface.Canvas;

            if (!_initialized)
            {
                _sketch.Initialize(CurrentFrame(0));
                _initialized = true;
                _lastTotalSeconds = _clock.Elapsed.TotalSeconds;
            }

            double now = _clock.Elapsed.TotalSeconds;
            double delta = Paused ? 0 : now - _lastTotalSeconds;
            _lastTotalSeconds = now;

            var frame = CurrentFrame(delta);

            if (!Paused)
            {
                _sketch.Render(canvas, frame);
                _frameCount++;
            }

            canvas.Flush();

            if (_pendingScreenshotPath is { } path)
            {
                _pendingScreenshotPath = null;
                SaveSurface(surface, path);
                ScreenshotSaved?.Invoke(path);
            }

            if (!Paused)
                FrameRendered?.Invoke(frame);
        }
        finally
        {
            _backBuffer.UnlockBits(data);
        }

        e.Graphics.DrawImageUnscaled(_backBuffer, 0, 0);
    }

    private void EnsureBackBuffer(int w, int h)
    {
        if (_backBuffer is not null && _bufferWidth == w && _bufferHeight == h)
            return;
        _backBuffer?.Dispose();
        _backBuffer = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
        _bufferWidth = w;
        _bufferHeight = h;
    }

    private static void SaveSurface(SKSurface surface, string path)
    {
        using var image = surface.Snapshot();
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var stream = File.OpenWrite(path);
        encoded.SaveTo(stream);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            _backBuffer?.Dispose();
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

    private static bool IsMessageQueueEmpty() =>
        !PeekMessage(out _, IntPtr.Zero, 0, 0, 0);
}
