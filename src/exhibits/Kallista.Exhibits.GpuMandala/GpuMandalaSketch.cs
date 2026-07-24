using System.Numerics;
using Kallista.Canvas;
using Kallista.Gpu;
using Silk.NET.Core.Native;
using Silk.NET.Direct3D11;
using Silk.NET.DXGI;

namespace Kallista.Exhibits.GpuMandala;

/// <summary>
/// Mandala — the Abelian sandpile (Bak–Tang–Wiesenfeld self-organized criticality). Grains
/// of sand fall on a grid of integer heights; any cell holding four or more topples, sending
/// one grain to each neighbour. Dhar's abelian theorem says the final stable state is
/// independent of the order of topplings — so every unstable cell may topple at once, a
/// perfect massively-parallel integer cellular automaton. From a single heaped point emerges
/// a vast fourfold fractal, revealed grain by grain and — in the Tibetan manner — swept away
/// and begun again. The cursor pours sand.
/// </summary>
public sealed unsafe class GpuMandalaSketch : IGpuSketch, IConfigurableSketch, IPointerSketch
{
    private const int SimSize = 512;   // square grid; boundary is an open sink

    public string Title => "Kallista · Mandala";

    private static readonly string[] ModeNames = { "Reveal", "Rain" };
    private static readonly string[] LatticeNames = { "Square", "Diagonal" };
    private static readonly string[] ColorNames = { "Sand", "Lapis", "Copperplate", "Ash" };
    private static readonly string[] SweepNames = { "Off", "Breathe" };
    private static readonly string[] SoundNames = { "Off", "On" };

    private int _mode;         // 0 = Reveal (big N at once), 1 = Rain (drip continuously)
    private int _lattice;      // 0 = Square (thr 4), 1 = Diagonal (thr 8)
    private int _colorMode;
    private int _sweep;        // 0 = Off, 1 = Breathe (periodic dissolve + regrow)
    private int _topples = 60; // parallel topple rounds per frame
    private int _drop = 500;   // Rain: grains added at centre each frame
    private uint _seedN = 80000; // Reveal: grains heaped at centre
    private float _exposure = 1.3f;

    private bool _needReseed = true;
    private uint _inject;
    private float _sweepFade = 1f;
    private double _sweepStart;

    private bool _pourActive;
    private Vector2 _pourCell = new(-1, -1);

    private ComPtr<ID3D11Device> _device;
    private ComPtr<ID3D11DeviceContext> _context;

    private ComPtr<ID3D11VertexShader> _fullscreenVs;
    private ComPtr<ID3D11PixelShader> _topplePs;
    private ComPtr<ID3D11PixelShader> _seedPs;
    private ComPtr<ID3D11PixelShader> _colorizePs;
    private ComPtr<ID3D11PixelShader> _activityPs;
    private ComPtr<ID3D11PixelShader> _brightPs;
    private ComPtr<ID3D11PixelShader> _blurHPs;
    private ComPtr<ID3D11PixelShader> _blurVPs;
    private ComPtr<ID3D11PixelShader> _tonemapPs;

    private ComPtr<ID3D11Buffer> _cb;
    private ComPtr<ID3D11SamplerState> _clampSampler;

    private ComPtr<ID3D11Texture2D> _stateTexA;
    private ComPtr<ID3D11RenderTargetView> _stateRtvA;
    private ComPtr<ID3D11ShaderResourceView> _stateSrvA;
    private ComPtr<ID3D11Texture2D> _stateTexB;
    private ComPtr<ID3D11RenderTargetView> _stateRtvB;
    private ComPtr<ID3D11ShaderResourceView> _stateSrvB;
    private bool _readIsA = true;

    private ComPtr<ID3D11Texture2D> _screenTex;
    private ComPtr<ID3D11RenderTargetView> _screenRtv;
    private ComPtr<ID3D11ShaderResourceView> _screenSrv;
    private ComPtr<ID3D11Texture2D> _bloomTexA;
    private ComPtr<ID3D11RenderTargetView> _bloomRtvA;
    private ComPtr<ID3D11ShaderResourceView> _bloomSrvA;
    private ComPtr<ID3D11Texture2D> _bloomTexB;
    private ComPtr<ID3D11RenderTargetView> _bloomRtvB;
    private ComPtr<ID3D11ShaderResourceView> _bloomSrvB;
    private int _bloomWidth;
    private int _bloomHeight;
    private int _texWidth;
    private int _texHeight;

    // ---- Avalanche-activity readback (drives the voice) ----
    private const int ReduceSize = 64;
    private ComPtr<ID3D11Texture2D> _snapshotTex;   // state at the start of the frame
    private ComPtr<ID3D11ShaderResourceView> _snapshotSrv;
    private ComPtr<ID3D11Texture2D> _reduceTex;     // per-block count of changed cells
    private ComPtr<ID3D11RenderTargetView> _reduceRtv;
    private ComPtr<ID3D11ShaderResourceView> _reduceSrv;
    private ComPtr<ID3D11Texture2D> _reduceStaging;

    private MandalaAudio? _audio;
    private bool _soundOn;
    private float _level = 0.6f;
    private int _framesSinceStrike = 999;
    private float _prevFade = 1f;
    private double _activityBaseline;
    private readonly Random _rng = new();

    // Mapping from avalanche size (cells changed this frame) to sound. The grain bed uses a
    // compressed (sqrt) curve so faint patters and big swells both read; bowls are struck on
    // spikes ABOVE a slow running baseline, so both sustained growth (Reveal, few bells) and
    // discrete drops (Rain, one bell per avalanche) stay sparse.
    private const float GrainRef = 12000f;     // activity for a full-density grain bed
    private const float SpikeThreshold = 1200f; // activity above baseline that rings a bowl
    private const float SpikeScale = 6000f;     // spike -> bowl size 0..1
    private const int BellMinFrames = 12;       // rate-limit strikes (~0.2 s)

    private string? _telemetryPath;
    private bool _telemetryOn;
    private long _frameCounter;

    public IReadOnlyList<SketchOption> Options => new[]
    {
        new SketchOption { Name = "Mode", Choices = ModeNames, DefaultIndex = 0, OnSelected = i => { _mode = i; RequestReseed(); } },
        new SketchOption { Name = "Lattice", Choices = LatticeNames, DefaultIndex = 0, OnSelected = i => { _lattice = i; RequestReseed(); } },
        new SketchOption { Name = "Color", Choices = ColorNames, DefaultIndex = 0, OnSelected = i => _colorMode = i },
        new SketchOption { Name = "Sweep", Choices = SweepNames, DefaultIndex = 1, OnSelected = i => _sweep = i },
        new SketchOption { Name = "Sound", Choices = SoundNames, DefaultIndex = 0, OnSelected = SetSound },
    };

    public IReadOnlyList<SketchSlider> Sliders => new[]
    {
        new SketchSlider { Name = "Grains", Min = 10000, Max = 260000, Default = 80000, Format = "0", OnChanged = v => { _seedN = (uint)v; if (_mode == 0) RequestReseed(); } },
        new SketchSlider { Name = "Drop", Min = 0, Max = 3000, Default = 500, Steps = 60, Format = "0", OnChanged = v => _drop = (int)v },
        new SketchSlider { Name = "Topples", Min = 1, Max = 200, Default = 60, Steps = 199, Format = "0", OnChanged = v => _topples = (int)v },
        new SketchSlider { Name = "Exposure", Min = 0.4, Max = 3, Default = 1.3, Format = "0.00", OnChanged = v => _exposure = (float)v },
        new SketchSlider { Name = "Volume", Min = 0.0, Max = 1.0, Default = 0.6, Format = "0.00", OnChanged = v => _level = (float)v },
    };

    private void SetSound(int i)
    {
        _soundOn = i == 1;
        if (_soundOn && _audio == null)
        {
            _audio = new MandalaAudio();
            _audio.Start();
        }
    }

    private void RequestReseed() => _needReseed = true;

    private struct MandalaParams
    {
        public Vector2 Res;
        public Vector2 SimRes;
        public float Time;
        public float CenterX;
        public float CenterY;
        public uint Inject;
        public uint Mode;
        public uint SeedN;
        public uint ColorMode;
        public float Exposure;
        public float BloomStrength;
        public float BloomThreshold;
        public float SweepFade;
        public uint LatticeMode;
    }

    public void Initialize(GpuContext ctx)
    {
        _device = ctx.Device;
        _context = ctx.Context;

        CompileShaders(ctx);
        CreateConstantBuffer();
        CreateStates();
        CreateSizedResources(ctx);
        CreateActivityResources();
        _telemetryPath = Environment.GetEnvironmentVariable("KALLISTA_MANDALA_LOG");
        _telemetryOn = !string.IsNullOrEmpty(_telemetryPath);
        _needReseed = true;
    }

    private void CompileShaders(GpuContext ctx)
    {
        byte[] fsVs = ctx.Compile(ShaderSource, "FullscreenVS", "vs_5_0");
        byte[] topplePs = ctx.Compile(ShaderSource, "TopplePS", "ps_5_0");
        byte[] seedPs = ctx.Compile(ShaderSource, "SeedPS", "ps_5_0");
        byte[] colorizePs = ctx.Compile(ShaderSource, "ColorizePS", "ps_5_0");
        byte[] activityPs = ctx.Compile(ShaderSource, "ActivityPS", "ps_5_0");
        byte[] brightPs = ctx.Compile(ShaderSource, "BrightPS", "ps_5_0");
        byte[] blurHPs = ctx.Compile(ShaderSource, "BlurHPS", "ps_5_0");
        byte[] blurVPs = ctx.Compile(ShaderSource, "BlurVPS", "ps_5_0");
        byte[] tmPs = ctx.Compile(ShaderSource, "TonemapPS", "ps_5_0");

        fixed (byte* p = fsVs) SilkMarshal.ThrowHResult(_device.CreateVertexShader(p, (nuint)fsVs.Length, (ID3D11ClassLinkage*)null, _fullscreenVs.GetAddressOf()));
        fixed (byte* p = topplePs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)topplePs.Length, (ID3D11ClassLinkage*)null, _topplePs.GetAddressOf()));
        fixed (byte* p = seedPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)seedPs.Length, (ID3D11ClassLinkage*)null, _seedPs.GetAddressOf()));
        fixed (byte* p = colorizePs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)colorizePs.Length, (ID3D11ClassLinkage*)null, _colorizePs.GetAddressOf()));
        fixed (byte* p = activityPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)activityPs.Length, (ID3D11ClassLinkage*)null, _activityPs.GetAddressOf()));
        fixed (byte* p = brightPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)brightPs.Length, (ID3D11ClassLinkage*)null, _brightPs.GetAddressOf()));
        fixed (byte* p = blurHPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)blurHPs.Length, (ID3D11ClassLinkage*)null, _blurHPs.GetAddressOf()));
        fixed (byte* p = blurVPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)blurVPs.Length, (ID3D11ClassLinkage*)null, _blurVPs.GetAddressOf()));
        fixed (byte* p = tmPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)tmPs.Length, (ID3D11ClassLinkage*)null, _tonemapPs.GetAddressOf()));
    }

    private void CreateConstantBuffer()
    {
        var desc = new BufferDesc
        {
            ByteWidth = (uint)((sizeof(MandalaParams) + 15) & ~15),
            Usage = Usage.Dynamic,
            BindFlags = (uint)BindFlag.ConstantBuffer,
            CPUAccessFlags = (uint)CpuAccessFlag.Write,
        };
        SilkMarshal.ThrowHResult(_device.CreateBuffer(&desc, (SubresourceData*)null, _cb.GetAddressOf()));
    }

    private void CreateStates()
    {
        var clamp = new SamplerDesc
        {
            Filter = Filter.MinMagMipLinear,
            AddressU = TextureAddressMode.Clamp,
            AddressV = TextureAddressMode.Clamp,
            AddressW = TextureAddressMode.Clamp,
            ComparisonFunc = ComparisonFunc.Never,
            MaxLOD = float.MaxValue,
        };
        SilkMarshal.ThrowHResult(_device.CreateSamplerState(&clamp, _clampSampler.GetAddressOf()));
    }

    private ComPtr<ID3D11Texture2D> CreateTarget(int w, int h, Format fmt, out ComPtr<ID3D11RenderTargetView> rtv, out ComPtr<ID3D11ShaderResourceView> srv)
    {
        ComPtr<ID3D11Texture2D> tex = default;
        var desc = new Texture2DDesc
        {
            Width = (uint)w,
            Height = (uint)h,
            MipLevels = 1,
            ArraySize = 1,
            Format = fmt,
            SampleDesc = new SampleDesc(1, 0),
            Usage = Usage.Default,
            BindFlags = (uint)(BindFlag.RenderTarget | BindFlag.ShaderResource),
        };
        SilkMarshal.ThrowHResult(_device.CreateTexture2D(&desc, (SubresourceData*)null, tex.GetAddressOf()));
        ComPtr<ID3D11RenderTargetView> r = default;
        SilkMarshal.ThrowHResult(_device.CreateRenderTargetView((ID3D11Resource*)tex.Handle, (RenderTargetViewDesc*)null, r.GetAddressOf()));
        rtv = r;
        ComPtr<ID3D11ShaderResourceView> s = default;
        SilkMarshal.ThrowHResult(_device.CreateShaderResourceView((ID3D11Resource*)tex.Handle, (ShaderResourceViewDesc*)null, s.GetAddressOf()));
        srv = s;
        return tex;
    }

    public void Resize(GpuContext ctx) => CreateSizedResources(ctx);

    // Snapshot (state at frame start), a 64x64 changed-cell count target, and a staging copy.
    private void CreateActivityResources()
    {
        ComPtr<ID3D11Texture2D> snap = default;
        var sdesc = new Texture2DDesc
        {
            Width = SimSize, Height = SimSize, MipLevels = 1, ArraySize = 1,
            Format = Format.FormatR32Uint, SampleDesc = new SampleDesc(1, 0),
            Usage = Usage.Default, BindFlags = (uint)BindFlag.ShaderResource,
        };
        SilkMarshal.ThrowHResult(_device.CreateTexture2D(&sdesc, (SubresourceData*)null, snap.GetAddressOf()));
        ComPtr<ID3D11ShaderResourceView> ssrv = default;
        SilkMarshal.ThrowHResult(_device.CreateShaderResourceView((ID3D11Resource*)snap.Handle, (ShaderResourceViewDesc*)null, ssrv.GetAddressOf()));
        _snapshotTex = snap; _snapshotSrv = ssrv;

        _reduceTex = CreateTarget(ReduceSize, ReduceSize, Format.FormatR32G32B32A32Float, out _reduceRtv, out _reduceSrv);

        ComPtr<ID3D11Texture2D> staging = default;
        var stdesc = new Texture2DDesc
        {
            Width = ReduceSize, Height = ReduceSize, MipLevels = 1, ArraySize = 1,
            Format = Format.FormatR32G32B32A32Float, SampleDesc = new SampleDesc(1, 0),
            Usage = Usage.Staging, BindFlags = 0, CPUAccessFlags = (uint)CpuAccessFlag.Read,
        };
        SilkMarshal.ThrowHResult(_device.CreateTexture2D(&stdesc, (SubresourceData*)null, staging.GetAddressOf()));
        _reduceStaging = staging;
    }

    private void CreateSizedResources(GpuContext ctx)
    {
        DisposeTarget(ref _screenTex, ref _screenRtv, ref _screenSrv);
        DisposeTarget(ref _bloomTexA, ref _bloomRtvA, ref _bloomSrvA);
        DisposeTarget(ref _bloomTexB, ref _bloomRtvB, ref _bloomSrvB);

        if (_stateTexA.Handle == null)
        {
            _stateTexA = CreateTarget(SimSize, SimSize, Format.FormatR32Uint, out _stateRtvA, out _stateSrvA);
            _stateTexB = CreateTarget(SimSize, SimSize, Format.FormatR32Uint, out _stateRtvB, out _stateSrvB);
        }

        _screenTex = CreateTarget(ctx.Width, ctx.Height, Format.FormatR16G16B16A16Float, out _screenRtv, out _screenSrv);
        _texWidth = ctx.Width; _texHeight = ctx.Height;
        _bloomWidth = Math.Max(1, (ctx.Width + 1) / 2);
        _bloomHeight = Math.Max(1, (ctx.Height + 1) / 2);
        _bloomTexA = CreateTarget(_bloomWidth, _bloomHeight, Format.FormatR16G16B16A16Float, out _bloomRtvA, out _bloomSrvA);
        _bloomTexB = CreateTarget(_bloomWidth, _bloomHeight, Format.FormatR16G16B16A16Float, out _bloomRtvB, out _bloomSrvB);
        _needReseed = true;
    }

    private void DisposeTarget(ref ComPtr<ID3D11Texture2D> tex, ref ComPtr<ID3D11RenderTargetView> rtv, ref ComPtr<ID3D11ShaderResourceView> srv)
    {
        srv.Dispose(); srv = default;
        rtv.Dispose(); rtv = default;
        tex.Dispose(); tex = default;
    }

    public void Render(GpuContext ctx, FrameInfo frame)
    {
        float t = (float)frame.TotalSeconds;
        UpdateSweep(t);

        ID3D11Buffer* cb = _cb.Handle;
        _context.VSSetConstantBuffers(0, 1, &cb);
        _context.PSSetConstantBuffers(0, 1, &cb);

        _context.IASetInputLayout((ID3D11InputLayout*)null);
        _context.IASetPrimitiveTopology(D3DPrimitiveTopology.D3DPrimitiveTopologyTrianglelist);
        _context.OMSetBlendState((ID3D11BlendState*)null, (float*)null, 0xffffffff);
        _context.VSSetShader(_fullscreenVs, (ID3D11ClassInstance**)null, 0);

        if (_needReseed)
        {
            WriteConstants(ctx, t, 0);
            SeedField();
            _needReseed = false;
            _sweepStart = t;
        }

        // Snapshot the field before toppling so we can measure this frame's avalanche size.
        bool needSignals = _soundOn || _telemetryOn;
        if (needSignals)
        {
            ID3D11Texture2D* cur = _readIsA ? _stateTexA.Handle : _stateTexB.Handle;
            _context.CopyResource((ID3D11Resource*)_snapshotTex.Handle, (ID3D11Resource*)cur);
        }

        SetViewport(SimSize, SimSize);
        for (int i = 0; i < _topples; i++)
        {
            // Inject grains only on the first round of the frame (Rain, or the pour cursor).
            uint inject = 0;
            if (i == 0)
            {
                if (_mode == 1) inject += (uint)_drop;
                if (_pourActive) inject += 400;
            }
            WriteConstants(ctx, t, inject);

            ID3D11ShaderResourceView* read = _readIsA ? _stateSrvA.Handle : _stateSrvB.Handle;
            ID3D11RenderTargetView* write = _readIsA ? _stateRtvB.Handle : _stateRtvA.Handle;
            ToppleStep(write, read);
            _readIsA = !_readIsA;
        }

        WriteConstants(ctx, t, 0);
        SetViewport(_texWidth, _texHeight);
        Colorize();
        Bloom();
        SetViewport(_texWidth, _texHeight);
        Composite(ctx);

        _frameCounter++;
        if (needSignals)
            ReadActivityAndDriveAudio(frame);
    }

    // Reduce the changed-cell count (this frame's avalanche footprint = its size) and drive the
    // voice: activity -> grain-bed density; large discrete avalanches -> struck bowls.
    private void ReadActivityAndDriveAudio(FrameInfo frame)
    {
        SetViewport(ReduceSize, ReduceSize);
        ID3D11RenderTargetView* rtv = _reduceRtv.Handle;
        _context.OMSetRenderTargets(1, &rtv, (ID3D11DepthStencilView*)null);
        _context.PSSetShader(_activityPs, (ID3D11ClassInstance**)null, 0);
        ID3D11ShaderResourceView* cur = _readIsA ? _stateSrvA.Handle : _stateSrvB.Handle;
        ID3D11ShaderResourceView* snap = _snapshotSrv.Handle;
        _context.PSSetShaderResources(0, 1, &cur);
        _context.PSSetShaderResources(3, 1, &snap);
        _context.Draw(3, 0);
        ID3D11ShaderResourceView* nullSrv = null;
        _context.PSSetShaderResources(0, 1, &nullSrv);
        _context.PSSetShaderResources(3, 1, &nullSrv);

        _context.CopyResource((ID3D11Resource*)_reduceStaging.Handle, (ID3D11Resource*)_reduceTex.Handle);

        MappedSubresource mapped = default;
        if (_context.Map((ID3D11Resource*)_reduceStaging.Handle, 0, Map.Read, 0, ref mapped) >= 0)
        {
            double sum = 0, sumX = 0, sumR = 0;
            byte* basePtr = (byte*)mapped.PData;
            for (int y = 0; y < ReduceSize; y++)
            {
                float* row = (float*)(basePtr + (nuint)y * mapped.RowPitch);
                for (int x = 0; x < ReduceSize; x++)
                {
                    sum += row[x * 4];
                    sumX += row[x * 4 + 1];
                    sumR += row[x * 4 + 2];
                }
            }
            _context.Unmap((ID3D11Resource*)_reduceStaging.Handle, 0);

            float activity = (float)sum;   // cells changed this frame = avalanche size
            float centroidX = sum > 1 ? (float)(sumX / sum) : 0f;   // -1..1, left/right of the field
            float radialSpread = sum > 1 ? (float)(sumR / sum) : 0f; // 0..1, how far out the sand moved
            _framesSinceStrike++;
            _activityBaseline += (activity - _activityBaseline) * 0.06;

            float grain = Math.Clamp(MathF.Sqrt(activity / GrainRef), 0f, 1f);
            // Pan the grain toward the moving sand; widen the image as the pattern spreads out.
            // (centroidX is negated so screen-left maps to the left channel -- the odd sign bug.)
            float pan = Math.Clamp(-centroidX * 1.4f, -1f, 1f);
            float stereoWidth = Math.Clamp(0.3f + radialSpread * 2.0f, 0f, 1f);
            _audio?.SetGrain(grain, _soundOn, _level, pan, stereoWidth);

            // Bowls ring on avalanches that spike above the slow baseline, panned to the event
            // with a little scatter so overlapping strikes spread across the field.
            float spike = activity - (float)_activityBaseline;
            if (_soundOn && spike > SpikeThreshold && _framesSinceStrike >= BellMinFrames)
            {
                float size = Math.Clamp(spike / SpikeScale, 0f, 1f);
                float bellPan = Math.Clamp(-centroidX * 1.4f + (float)(_rng.NextDouble() - 0.5) * 0.6f, -1f, 1f);
                _audio?.Strike(size, bellPan);
                _framesSinceStrike = 0;
            }

            // The Tibetan sweep: a single deep bowl struck (centred) as the dissolve begins.
            if (_soundOn && _sweepFade < 0.999f && _prevFade >= 0.999f)
                _audio?.Strike(1.0f, 0f);
            _prevFade = _sweepFade;

            if (_telemetryOn && (_frameCounter % 2 == 0))
                File.AppendAllText(_telemetryPath!, $"{_frameCounter},{frame.TotalSeconds:0.000},{activity:0},{grain:0.000},{centroidX:0.000},{radialSpread:0.000}\n");
        }
    }

    private void UpdateSweep(float t)
    {
        if (_sweep == 0) { _sweepFade = 1f; return; }
        const double period = 28.0;
        const double fade = 1.6;
        double ph = t - _sweepStart;
        if (ph >= period)
        {
            _needReseed = true;   // dissolve complete -> begin again
            _sweepFade = 1f;
            return;
        }
        _sweepFade = ph > period - fade ? (float)((period - ph) / fade) : 1f;
    }

    private float PourX => _pourActive ? _pourCell.X : SimSize / 2f;
    private float PourY => _pourActive ? _pourCell.Y : SimSize / 2f;

    private void WriteConstants(GpuContext ctx, float t, uint inject)
    {
        var sp = new MandalaParams
        {
            Res = new Vector2(ctx.Width, ctx.Height),
            SimRes = new Vector2(SimSize, SimSize),
            Time = t,
            CenterX = _pourActive ? _pourCell.X : SimSize / 2f,
            CenterY = _pourActive ? _pourCell.Y : SimSize / 2f,
            Inject = inject,
            Mode = (uint)_mode,
            SeedN = _seedN,
            ColorMode = (uint)_colorMode,
            Exposure = _exposure,
            BloomStrength = 0.8f,
            BloomThreshold = 0.7f,
            SweepFade = _sweepFade,
            LatticeMode = (uint)_lattice,
        };
        MappedSubresource mapped = default;
        SilkMarshal.ThrowHResult(_context.Map((ID3D11Resource*)_cb.Handle, 0, Map.WriteDiscard, 0, ref mapped));
        *(MandalaParams*)mapped.PData = sp;
        _context.Unmap((ID3D11Resource*)_cb.Handle, 0);
    }

    private void SetViewport(int w, int h)
    {
        var vp = new Viewport(0, 0, w, h, 0, 1);
        _context.RSSetViewports(1, &vp);
    }

    private void SeedField()
    {
        SetViewport(SimSize, SimSize);
        ID3D11RenderTargetView* rtv = _stateRtvA.Handle;
        _context.OMSetRenderTargets(1, &rtv, (ID3D11DepthStencilView*)null);
        _context.PSSetShader(_seedPs, (ID3D11ClassInstance**)null, 0);
        _context.Draw(3, 0);
        _readIsA = true;
    }

    private void ToppleStep(ID3D11RenderTargetView* target, ID3D11ShaderResourceView* source)
    {
        _context.OMSetRenderTargets(1, &target, (ID3D11DepthStencilView*)null);
        _context.PSSetShader(_topplePs, (ID3D11ClassInstance**)null, 0);
        _context.PSSetShaderResources(0, 1, &source);   // StateTex at t0 (Load, no sampler)
        _context.Draw(3, 0);
        ID3D11ShaderResourceView* nullSrv = null;
        _context.PSSetShaderResources(0, 1, &nullSrv);
    }

    private void Colorize()
    {
        ID3D11RenderTargetView* rtv = _screenRtv.Handle;
        _context.OMSetRenderTargets(1, &rtv, (ID3D11DepthStencilView*)null);
        _context.PSSetShader(_colorizePs, (ID3D11ClassInstance**)null, 0);
        ID3D11ShaderResourceView* src = _readIsA ? _stateSrvA.Handle : _stateSrvB.Handle;
        _context.PSSetShaderResources(0, 1, &src);       // StateTex at t0
        _context.Draw(3, 0);
        ID3D11ShaderResourceView* nullSrv = null;
        _context.PSSetShaderResources(0, 1, &nullSrv);
    }

    private void Bloom()
    {
        SetViewport(_bloomWidth, _bloomHeight);
        ID3D11SamplerState* samp = _clampSampler.Handle;
        _context.PSSetSamplers(0, 1, &samp);
        FullscreenPass(_brightPs, _bloomRtvA.Handle, _screenSrv.Handle);
        FullscreenPass(_blurHPs, _bloomRtvB.Handle, _bloomSrvA.Handle);
        FullscreenPass(_blurVPs, _bloomRtvA.Handle, _bloomSrvB.Handle);
    }

    // Post-processing float textures are bound at slot 1 (t0 is reserved for the uint state).
    private void FullscreenPass(ComPtr<ID3D11PixelShader> ps, ID3D11RenderTargetView* target, ID3D11ShaderResourceView* source)
    {
        _context.OMSetRenderTargets(1, &target, (ID3D11DepthStencilView*)null);
        _context.PSSetShader(ps, (ID3D11ClassInstance**)null, 0);
        _context.PSSetShaderResources(1, 1, &source);
        _context.Draw(3, 0);
        ID3D11ShaderResourceView* nullSrv = null;
        _context.PSSetShaderResources(1, 1, &nullSrv);
    }

    private void Composite(GpuContext ctx)
    {
        ID3D11RenderTargetView* backbuffer = ctx.BackbufferRtv.Handle;
        _context.OMSetRenderTargets(1, &backbuffer, (ID3D11DepthStencilView*)null);
        _context.PSSetShader(_tonemapPs, (ID3D11ClassInstance**)null, 0);
        ID3D11SamplerState* samp = _clampSampler.Handle;
        _context.PSSetSamplers(0, 1, &samp);
        var srvs = stackalloc ID3D11ShaderResourceView*[2] { _screenSrv.Handle, _bloomSrvA.Handle };
        _context.PSSetShaderResources(1, 2, srvs);   // t1 = screen, t2 = bloom
        _context.Draw(3, 0);
        var nullSrvs = stackalloc ID3D11ShaderResourceView*[2] { null, null };
        _context.PSSetShaderResources(1, 2, nullSrvs);
    }

    // ---- Pointer: pour sand under the cursor ----
    public void PointerDown(float x, float y, int width, int height) => SetPour(x, y, width, height);
    public void PointerDrag(float x, float y, int width, int height) => SetPour(x, y, width, height);
    public void PointerUp() => _pourActive = false;

    private void SetPour(float x, float y, int width, int height)
    {
        // Map window pixel -> letterboxed square -> sim cell.
        float sx = x / Math.Max(1, width);
        float sy = y / Math.Max(1, height);
        float ax = width >= height ? (sx - 0.5f) * ((float)width / height) + 0.5f : sx;
        float ay = width >= height ? sy : (sy - 0.5f) * ((float)height / width) + 0.5f;
        if (ax < 0 || ax > 1 || ay < 0 || ay > 1) { _pourActive = false; return; }
        _pourCell = new Vector2(ax * SimSize, ay * SimSize);
        _pourActive = true;
    }

    public void Dispose()
    {
        _audio?.Dispose(); _audio = null;
        _reduceStaging.Dispose();
        DisposeTarget(ref _reduceTex, ref _reduceRtv, ref _reduceSrv);
        _snapshotSrv.Dispose(); _snapshotTex.Dispose();
        DisposeTarget(ref _bloomTexB, ref _bloomRtvB, ref _bloomSrvB);
        DisposeTarget(ref _bloomTexA, ref _bloomRtvA, ref _bloomSrvA);
        DisposeTarget(ref _screenTex, ref _screenRtv, ref _screenSrv);
        DisposeTarget(ref _stateTexB, ref _stateRtvB, ref _stateSrvB);
        DisposeTarget(ref _stateTexA, ref _stateRtvA, ref _stateSrvA);
        _clampSampler.Dispose();
        _cb.Dispose();
        _tonemapPs.Dispose(); _blurVPs.Dispose(); _blurHPs.Dispose(); _brightPs.Dispose();
        _activityPs.Dispose(); _colorizePs.Dispose(); _seedPs.Dispose(); _topplePs.Dispose(); _fullscreenVs.Dispose();
    }

    private const string ShaderSource = """
        cbuffer CB : register(b0)
        {
            float2 Res;
            float2 SimRes;
            float Time;
            float CenterX;
            float CenterY;
            uint Inject;
            uint Mode;
            uint SeedN;
            uint ColorMode;
            float Exposure;
            float BloomStrength;
            float BloomThreshold;
            float SweepFade;
            uint LatticeMode;
        };

        Texture2D<uint> StateTex : register(t0);   // integer heights (topple + colorize)
        Texture2D PostTex0 : register(t1);          // float post-process source
        Texture2D PostTex1 : register(t2);          // float bloom source
        Texture2D<uint> SnapTex : register(t3);     // heights at the start of the frame
        SamplerState Samp : register(s0);

        struct FSOut { float4 pos : SV_Position; float2 uv : TEXCOORD0; };
        FSOut FullscreenVS(uint vid : SV_VertexID)
        {
            FSOut o;
            o.uv = float2((vid << 1) & 2, vid & 2);
            o.pos = float4(o.uv * float2(2, -2) + float2(-1, 1), 0, 1);
            return o;
        }

        int2 simDim() { return int2((int)SimRes.x, (int)SimRes.y); }

        // Height at a cell; the boundary is an open sink (out of bounds reads as 0).
        uint loadH(int2 c)
        {
            int2 dim = simDim();
            if (c.x < 0 || c.y < 0 || c.x >= dim.x || c.y >= dim.y) return 0u;
            return StateTex.Load(int3(c, 0));
        }

        // Seed: a single heaped point for Reveal; empty for Rain.
        uint SeedPS(FSOut i) : SV_Target
        {
            int2 c = int2(i.pos.xy);
            if (Mode == 0 && c.x == (int)CenterX && c.y == (int)CenterY) return SeedN;
            return 0u;
        }

        // ---- Parallel topple. Abelian, so every unstable cell fires simultaneously. ----
        uint TopplePS(FSOut i) : SV_Target
        {
            int2 c = int2(i.pos.xy);
            uint thr = (LatticeMode == 1) ? 8u : 4u;
            uint z = loadH(c);
            uint recv = 0;

            // von Neumann neighbours (both lattices send along the axes)
            recv += loadH(c + int2(1, 0)) >= thr ? 1u : 0u;
            recv += loadH(c + int2(-1, 0)) >= thr ? 1u : 0u;
            recv += loadH(c + int2(0, 1)) >= thr ? 1u : 0u;
            recv += loadH(c + int2(0, -1)) >= thr ? 1u : 0u;
            if (LatticeMode == 1)   // Diagonal: also the four corners
            {
                recv += loadH(c + int2(1, 1)) >= thr ? 1u : 0u;
                recv += loadH(c + int2(1, -1)) >= thr ? 1u : 0u;
                recv += loadH(c + int2(-1, 1)) >= thr ? 1u : 0u;
                recv += loadH(c + int2(-1, -1)) >= thr ? 1u : 0u;
            }

            uint nz = z - (z >= thr ? thr : 0u) + recv;

            if (Inject > 0u && c.x == (int)CenterX && c.y == (int)CenterY)
                nz += Inject;

            return nz;
        }

        // World is a square field; letterbox into a centred square of the window.
        float2 aspectScale() { return Res.x >= Res.y ? float2(Res.x / Res.y, 1.0) : float2(1.0, Res.y / Res.x); }

        float3 heightColor(uint mode, uint h)
        {
            uint thr = (LatticeMode == 1) ? 8u : 4u;
            if (h >= thr) return float3(1.3, 1.15, 0.9);   // active / avalanching -> hot
            float3 c0, c1, c2, c3;
            if (mode == 0)        // Sand
            { c0 = float3(0.03, 0.025, 0.015); c1 = float3(0.30, 0.17, 0.06); c2 = float3(0.65, 0.42, 0.16); c3 = float3(0.97, 0.82, 0.45); }
            else if (mode == 1)   // Lapis
            { c0 = float3(0.02, 0.02, 0.05); c1 = float3(0.09, 0.16, 0.42); c2 = float3(0.20, 0.42, 0.78); c3 = float3(0.62, 0.82, 1.0); }
            else if (mode == 2)   // Copperplate
            { c0 = float3(0.03, 0.02, 0.02); c1 = float3(0.48, 0.24, 0.10); c2 = float3(0.80, 0.52, 0.22); c3 = float3(0.45, 0.85, 0.72); }
            else                  // Ash
            { c0 = float3(0.02, 0.02, 0.02); c1 = float3(0.26, 0.26, 0.27); c2 = float3(0.52, 0.52, 0.54); c3 = float3(0.92, 0.92, 0.95); }
            if (h == 0u) return c0;
            if (h == 1u) return c1;
            if (h == 2u) return c2;
            return c3;   // h == 3 (or thr-1 for Diagonal, treated as the top stable band)
        }

        float4 ColorizePS(FSOut i) : SV_Target
        {
            float2 w = (i.uv - 0.5) * aspectScale() + 0.5;
            if (w.x < 0.0 || w.x > 1.0 || w.y < 0.0 || w.y > 1.0)
                return float4(0.0, 0.0, 0.0, 1.0);
            int2 dim = simDim();
            int2 c = clamp(int2(floor(w * SimRes)), int2(0, 0), dim - 1);
            uint h = loadH(c);
            float3 col = heightColor(ColorMode, h) * SweepFade;
            return float4(col, 1.0);
        }

        // Avalanche activity: count cells that changed since the frame's snapshot, over an 8x8
        // block, and accumulate their x-position and radius so the CPU can recover the activity
        // centroid (stereo pan) and spread (stereo width).
        float4 ActivityPS(FSOut i) : SV_Target
        {
            int2 blk = int2(i.pos.xy) * 8;
            float cnt = 0.0, sx = 0.0, sr = 0.0;
            [unroll] for (int dy = 0; dy < 8; dy++)
            {
                [unroll] for (int dx = 0; dx < 8; dx++)
                {
                    int2 c = blk + int2(dx, dy);
                    if (StateTex.Load(int3(c, 0)) != SnapTex.Load(int3(c, 0)))
                    {
                        float2 nrm = (float2(c) / SimRes - 0.5) * 2.0;   // [-1,1]
                        cnt += 1.0;
                        sx += nrm.x;
                        sr += saturate(length(nrm));
                    }
                }
            }
            return float4(cnt, sx, sr, 0.0);
        }

        float4 BrightPS(FSOut i) : SV_Target
        {
            float3 c = max(PostTex0.SampleLevel(Samp, i.uv, 0).rgb, 0.0);
            float luma = max(c.r, max(c.g, c.b));
            float knee = smoothstep(BloomThreshold, BloomThreshold * 2.0 + 0.001, luma);
            return float4(c * knee, 1.0);
        }
        float3 blur13(float2 uv, float2 dir)
        {
            float3 sum = PostTex0.SampleLevel(Samp, uv, 0).rgb * 0.2270270270;
            float2 o1 = dir * 1.3846153846, o2 = dir * 3.2307692308;
            sum += PostTex0.SampleLevel(Samp, uv + o1, 0).rgb * 0.3162162162;
            sum += PostTex0.SampleLevel(Samp, uv - o1, 0).rgb * 0.3162162162;
            sum += PostTex0.SampleLevel(Samp, uv + o2, 0).rgb * 0.0702702703;
            sum += PostTex0.SampleLevel(Samp, uv - o2, 0).rgb * 0.0702702703;
            return sum;
        }
        float4 BlurHPS(FSOut i) : SV_Target { float2 t = 2.0 / Res; return float4(blur13(i.uv, float2(t.x, 0)), 1.0); }
        float4 BlurVPS(FSOut i) : SV_Target { float2 t = 2.0 / Res; return float4(blur13(i.uv, float2(0, t.y)), 1.0); }

        float4 TonemapPS(FSOut i) : SV_Target
        {
            float3 acc = max(PostTex0.SampleLevel(Samp, i.uv, 0).rgb, 0.0);
            float3 bloom = max(PostTex1.SampleLevel(Samp, i.uv, 0).rgb, 0.0);
            float3 hdr = (acc + bloom * BloomStrength) * Exposure;
            float3 mapped = 1.0 - exp(-hdr);
            mapped = pow(max(mapped, 0.0), 1.0 / 2.2);
            float2 q = i.uv - 0.5;
            float vig = smoothstep(0.98, 0.32, length(q));
            mapped *= lerp(0.85, 1.0, vig);
            return float4(mapped, 1.0);
        }
        """;
}
