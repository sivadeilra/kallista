using System.Numerics;
using Kallista.Canvas;
using Kallista.Gpu;
using Silk.NET.Core.Native;
using Silk.NET.Direct3D11;
using Silk.NET.DXGI;

namespace Kallista.Exhibits.GpuChorus;

/// <summary>
/// Chorus — a field of phase oscillators (the Kuramoto model). Every cell carries a
/// phase theta and its own natural frequency omega; each step it nudges its phase toward
/// the average phase of its neighbourhood, weighted by a coupling kernel. From a soup of
/// random phases, synchrony condenses: rolling phase waves, rotating spiral cores, and —
/// with a non-local ring kernel — chimera states, where a locked region coexists beside an
/// incoherent one. Hue is phase (a wrapping colour wheel); brightness is local coherence,
/// so the synchronized voices glow while the discordant sea stays dim. The cursor is a
/// tuning fork that sets a disc of cells to one phase and lets synchrony radiate outward.
/// </summary>
public sealed unsafe class GpuChorusSketch : IGpuSketch, IConfigurableSketch, IPointerSketch
{
    private const int SimSize = 512;   // square oscillator lattice (toroidal)
    private const int MaxR = 18;       // compile-time bound of the coupling radius

    public string Title => "Kallista · Chorus";

    private static readonly string[] CouplingNames = { "Local", "Ring", "Wide" };
    private static readonly string[] ColorNames = { "Phase", "Ember", "Aurora", "Ink" };
    private static readonly string[] SoundNames = { "Off", "On" };

    private int _couplingMode = 1;   // Ring by default (best for chimeras)
    private int _colorMode;
    private float _coupling = 1.6f;  // coupling strength K
    private float _spread = 0.6f;    // width of the natural-frequency distribution
    private float _r = 14f;          // coupling radius
    private float _dt = 0.12f;
    private int _speed = 1;
    private float _exposure = 1.25f;

    private bool _needReseed = true;
    private Vector2 _seedOffset;
    private float _freqSeed;

    private bool _stampActive;
    private Vector2 _stampUv = new(-1, -1);
    private float _stampPhase;

    private readonly Random _rng = new();

    private ComPtr<ID3D11Device> _device;
    private ComPtr<ID3D11DeviceContext> _context;

    private ComPtr<ID3D11VertexShader> _fullscreenVs;
    private ComPtr<ID3D11PixelShader> _stepPs;
    private ComPtr<ID3D11PixelShader> _seedPs;
    private ComPtr<ID3D11PixelShader> _colorizePs;
    private ComPtr<ID3D11PixelShader> _reducePs;
    private ComPtr<ID3D11PixelShader> _brightPs;
    private ComPtr<ID3D11PixelShader> _blurHPs;
    private ComPtr<ID3D11PixelShader> _blurVPs;
    private ComPtr<ID3D11PixelShader> _tonemapPs;

    private ComPtr<ID3D11Buffer> _cb;
    private ComPtr<ID3D11SamplerState> _wrapSampler;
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

    // ---- Order-parameter readback (drives the audio voice) ----
    private const int ReduceSize = 64;   // field is averaged to 64x64, then to a scalar on the CPU
    private ComPtr<ID3D11Texture2D> _reduceTex;
    private ComPtr<ID3D11RenderTargetView> _reduceRtv;
    private ComPtr<ID3D11ShaderResourceView> _reduceSrv;
    private ComPtr<ID3D11Texture2D> _reduceStaging;

    private ChorusAudio? _audio;
    private bool _soundOn;
    private float _level = 0.4f;
    private double _psiPrev;
    private bool _havePsi;

    // Telemetry tap: set KALLISTA_AUDIO_LOG=<path> to log the control signals every few frames.
    private string? _telemetryPath;
    private bool _telemetryOn;
    private long _frameCounter;

    public IReadOnlyList<SketchOption> Options => new[]
    {
        new SketchOption { Name = "Coupling", Choices = CouplingNames, DefaultIndex = 1, OnSelected = i => { _couplingMode = i; RequestReseed(); } },
        new SketchOption { Name = "Color", Choices = ColorNames, DefaultIndex = 0, OnSelected = i => _colorMode = i },
        new SketchOption { Name = "Sound", Choices = SoundNames, DefaultIndex = 0, OnSelected = SetSound },
    };

    public IReadOnlyList<SketchSlider> Sliders => new[]
    {
        new SketchSlider { Name = "Coupling", Min = 0.0, Max = 4.0, Default = 1.6, Format = "0.00", OnChanged = v => _coupling = (float)v },
        new SketchSlider { Name = "Spread", Min = 0.0, Max = 2.0, Default = 0.6, Format = "0.00", OnChanged = v => _spread = (float)v },
        new SketchSlider { Name = "Radius", Min = 6, Max = MaxR, Default = 14, Steps = MaxR - 6, Format = "0", OnChanged = v => _r = (float)v },
        new SketchSlider { Name = "Step", Min = 0.02, Max = 0.30, Default = 0.12, Format = "0.000", OnChanged = v => _dt = (float)v },
        new SketchSlider { Name = "Speed", Min = 1, Max = 5, Default = 1, Steps = 4, Format = "0", OnChanged = v => _speed = (int)v },
        new SketchSlider { Name = "Exposure", Min = 0.4, Max = 3, Default = 1.25, Format = "0.00", OnChanged = v => _exposure = (float)v },
        new SketchSlider { Name = "Volume", Min = 0.0, Max = 1.0, Default = 0.4, Format = "0.00", OnChanged = v => _level = (float)v },
    };

    private void SetSound(int i)
    {
        _soundOn = i == 1;
        if (_soundOn && _audio == null)
        {
            _audio = new ChorusAudio();
            _audio.Start();
        }
    }

    private void RequestReseed()
    {
        _seedOffset = new Vector2((float)_rng.NextDouble() * 100f, (float)_rng.NextDouble() * 100f);
        _freqSeed = (float)_rng.NextDouble() * 100f;
        _needReseed = true;
    }

    private struct ChorusParams
    {
        public Vector2 Res;
        public Vector2 SimRes;
        public float Time;
        public float Dt;
        public float R;
        public float Coupling;
        public float Spread;
        public float Exposure;
        public float BloomStrength;
        public float BloomThreshold;
        public uint CouplingMode;
        public uint ColorMode;
        public float StampRadius;
        public float StampAmount;
        public Vector2 Stamp;
        public float StampPhase;
        public float FreqSeed;
        public Vector2 SeedOffset;
#pragma warning disable CS0649 // padding to a 16-byte multiple
        public float Pad0;
        public float Pad1;
#pragma warning restore CS0649
    }

    public void Initialize(GpuContext ctx)
    {
        _device = ctx.Device;
        _context = ctx.Context;

        CompileShaders(ctx);
        CreateConstantBuffer();
        CreateStates();
        CreateSizedResources(ctx);
        CreateReduceResources();
        _telemetryPath = Environment.GetEnvironmentVariable("KALLISTA_AUDIO_LOG");
        _telemetryOn = !string.IsNullOrEmpty(_telemetryPath);
        _needReseed = true;
    }

    private void CompileShaders(GpuContext ctx)
    {
        byte[] fsVs = ctx.Compile(ShaderSource, "FullscreenVS", "vs_5_0");
        byte[] stepPs = ctx.Compile(ShaderSource, "KuramotoPS", "ps_5_0");
        byte[] seedPs = ctx.Compile(ShaderSource, "SeedPS", "ps_5_0");
        byte[] colorizePs = ctx.Compile(ShaderSource, "ColorizePS", "ps_5_0");
        byte[] reducePs = ctx.Compile(ShaderSource, "ReducePS", "ps_5_0");
        byte[] brightPs = ctx.Compile(ShaderSource, "BrightPS", "ps_5_0");
        byte[] blurHPs = ctx.Compile(ShaderSource, "BlurHPS", "ps_5_0");
        byte[] blurVPs = ctx.Compile(ShaderSource, "BlurVPS", "ps_5_0");
        byte[] tmPs = ctx.Compile(ShaderSource, "TonemapPS", "ps_5_0");

        fixed (byte* p = fsVs) SilkMarshal.ThrowHResult(_device.CreateVertexShader(p, (nuint)fsVs.Length, (ID3D11ClassLinkage*)null, _fullscreenVs.GetAddressOf()));
        fixed (byte* p = stepPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)stepPs.Length, (ID3D11ClassLinkage*)null, _stepPs.GetAddressOf()));
        fixed (byte* p = seedPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)seedPs.Length, (ID3D11ClassLinkage*)null, _seedPs.GetAddressOf()));
        fixed (byte* p = colorizePs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)colorizePs.Length, (ID3D11ClassLinkage*)null, _colorizePs.GetAddressOf()));
        fixed (byte* p = reducePs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)reducePs.Length, (ID3D11ClassLinkage*)null, _reducePs.GetAddressOf()));
        fixed (byte* p = brightPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)brightPs.Length, (ID3D11ClassLinkage*)null, _brightPs.GetAddressOf()));
        fixed (byte* p = blurHPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)blurHPs.Length, (ID3D11ClassLinkage*)null, _blurHPs.GetAddressOf()));
        fixed (byte* p = blurVPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)blurVPs.Length, (ID3D11ClassLinkage*)null, _blurVPs.GetAddressOf()));
        fixed (byte* p = tmPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)tmPs.Length, (ID3D11ClassLinkage*)null, _tonemapPs.GetAddressOf()));
    }

    private void CreateConstantBuffer()
    {
        var desc = new BufferDesc
        {
            ByteWidth = (uint)sizeof(ChorusParams),
            Usage = Usage.Dynamic,
            BindFlags = (uint)BindFlag.ConstantBuffer,
            CPUAccessFlags = (uint)CpuAccessFlag.Write,
        };
        SilkMarshal.ThrowHResult(_device.CreateBuffer(&desc, (SubresourceData*)null, _cb.GetAddressOf()));
    }

    private void CreateStates()
    {
        var wrap = new SamplerDesc
        {
            Filter = Filter.MinMagMipLinear,
            AddressU = TextureAddressMode.Wrap,
            AddressV = TextureAddressMode.Wrap,
            AddressW = TextureAddressMode.Wrap,
            ComparisonFunc = ComparisonFunc.Never,
            MaxLOD = float.MaxValue,
        };
        SilkMarshal.ThrowHResult(_device.CreateSamplerState(&wrap, _wrapSampler.GetAddressOf()));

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

    // The reduction target (64x64) and a CPU-readable staging copy. Fixed size, made once.
    private void CreateReduceResources()
    {
        _reduceTex = CreateTarget(ReduceSize, ReduceSize, Format.FormatR32G32Float, out _reduceRtv, out _reduceSrv);
        ComPtr<ID3D11Texture2D> staging = default;
        var desc = new Texture2DDesc
        {
            Width = ReduceSize,
            Height = ReduceSize,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.FormatR32G32Float,
            SampleDesc = new SampleDesc(1, 0),
            Usage = Usage.Staging,
            BindFlags = 0,
            CPUAccessFlags = (uint)CpuAccessFlag.Read,
        };
        SilkMarshal.ThrowHResult(_device.CreateTexture2D(&desc, (SubresourceData*)null, staging.GetAddressOf()));
        _reduceStaging = staging;
    }

    private void CreateSizedResources(GpuContext ctx)
    {
        DisposeTarget(ref _screenTex, ref _screenRtv, ref _screenSrv);
        DisposeTarget(ref _bloomTexA, ref _bloomRtvA, ref _bloomSrvA);
        DisposeTarget(ref _bloomTexB, ref _bloomRtvB, ref _bloomSrvB);

        if (_stateTexA.Handle == null)
        {
            _stateTexA = CreateTarget(SimSize, SimSize, Format.FormatR32G32Float, out _stateRtvA, out _stateSrvA);
            _stateTexB = CreateTarget(SimSize, SimSize, Format.FormatR32G32Float, out _stateRtvB, out _stateSrvB);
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
        UpdateConstants(ctx, t);

        ID3D11Buffer* cb = _cb.Handle;
        _context.VSSetConstantBuffers(0, 1, &cb);
        _context.PSSetConstantBuffers(0, 1, &cb);

        _context.IASetInputLayout((ID3D11InputLayout*)null);
        _context.IASetPrimitiveTopology(D3DPrimitiveTopology.D3DPrimitiveTopologyTrianglelist);
        _context.OMSetBlendState((ID3D11BlendState*)null, (float*)null, 0xffffffff);
        _context.VSSetShader(_fullscreenVs, (ID3D11ClassInstance**)null, 0);

        if (_needReseed)
        {
            SeedField();
            _needReseed = false;
        }

        SetViewport(SimSize, SimSize);
        for (int i = 0; i < _speed; i++)
        {
            ID3D11ShaderResourceView* read = _readIsA ? _stateSrvA.Handle : _stateSrvB.Handle;
            ID3D11RenderTargetView* write = _readIsA ? _stateRtvB.Handle : _stateRtvA.Handle;
            Step(write, read);
            _readIsA = !_readIsA;
        }

        SetViewport(_texWidth, _texHeight);
        Colorize();
        Bloom();
        SetViewport(_texWidth, _texHeight);
        Composite(ctx);

        // Read the global order parameter and drive the voice (only when it is needed).
        _frameCounter++;
        if (_soundOn || _telemetryOn)
            ReadOrderParameterAndDriveAudio(frame);
    }

    // Reduce the phase field to the global Kuramoto order parameter (r, psi) and push it to
    // the audio voice. The reduction runs on the GPU (64x64), then a tiny staging readback
    // averages to a scalar on the CPU -- the same order parameter the visual expresses.
    private void ReadOrderParameterAndDriveAudio(FrameInfo frame)
    {
        SetViewport(ReduceSize, ReduceSize);
        ID3D11RenderTargetView* rtv = _reduceRtv.Handle;
        _context.OMSetRenderTargets(1, &rtv, (ID3D11DepthStencilView*)null);
        _context.PSSetShader(_reducePs, (ID3D11ClassInstance**)null, 0);
        ID3D11ShaderResourceView* src = _readIsA ? _stateSrvA.Handle : _stateSrvB.Handle;
        _context.PSSetShaderResources(0, 1, &src);
        _context.Draw(3, 0);
        ID3D11ShaderResourceView* nullSrv = null;
        _context.PSSetShaderResources(0, 1, &nullSrv);

        _context.CopyResource((ID3D11Resource*)_reduceStaging.Handle, (ID3D11Resource*)_reduceTex.Handle);

        MappedSubresource mapped = default;
        if (HResultOk(_context.Map((ID3D11Resource*)_reduceStaging.Handle, 0, Map.Read, 0, ref mapped)))
        {
            double sc = 0, ss = 0;
            byte* basePtr = (byte*)mapped.PData;
            for (int y = 0; y < ReduceSize; y++)
            {
                float* row = (float*)(basePtr + (nuint)y * mapped.RowPitch);
                for (int x = 0; x < ReduceSize; x++)
                {
                    sc += row[x * 2];
                    ss += row[x * 2 + 1];
                }
            }
            _context.Unmap((ID3D11Resource*)_reduceStaging.Handle, 0);

            int n = ReduceSize * ReduceSize;
            double meanC = sc / n, meanS = ss / n;
            double r = Math.Sqrt(meanC * meanC + meanS * meanS);
            double psi = Math.Atan2(meanS, meanC);

            double dt = Math.Max(1e-4, frame.DeltaSeconds);
            double omega = 0;
            if (_havePsi)
            {
                double d = psi - _psiPrev;
                while (d > Math.PI) d -= 2 * Math.PI;
                while (d < -Math.PI) d += 2 * Math.PI;
                omega = d / dt;
            }
            _psiPrev = psi;
            _havePsi = true;

            _audio?.SetControl((float)r, (float)omega, _soundOn, _level);

            if (_telemetryOn && (_frameCounter % 6 == 0))
                File.AppendAllText(_telemetryPath!, $"{_frameCounter},{frame.TotalSeconds:0.000},{r:0.0000},{psi:0.000},{omega:0.000}\n");
        }
    }

    private static bool HResultOk(int hr) => hr >= 0;

    private void UpdateConstants(GpuContext ctx, float t)
    {
        var sp = new ChorusParams
        {
            Res = new Vector2(ctx.Width, ctx.Height),
            SimRes = new Vector2(SimSize, SimSize),
            Time = t,
            Dt = _dt,
            R = _r,
            Coupling = _coupling,
            Spread = _spread,
            Exposure = _exposure,
            BloomStrength = 0.85f,
            BloomThreshold = 0.55f,
            CouplingMode = (uint)_couplingMode,
            ColorMode = (uint)_colorMode,
            StampRadius = 0.05f,
            StampAmount = 1.0f,
            Stamp = _stampActive ? _stampUv : new Vector2(-1, -1),
            StampPhase = _stampPhase,
            FreqSeed = _freqSeed,
            SeedOffset = _seedOffset,
        };
        MappedSubresource mapped = default;
        SilkMarshal.ThrowHResult(_context.Map((ID3D11Resource*)_cb.Handle, 0, Map.WriteDiscard, 0, ref mapped));
        *(ChorusParams*)mapped.PData = sp;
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
        float* black = stackalloc float[4] { 0, 0, 0, 0 };
        _context.ClearRenderTargetView(_stateRtvB, black);
        ID3D11RenderTargetView* rtv = _stateRtvA.Handle;
        _context.OMSetRenderTargets(1, &rtv, (ID3D11DepthStencilView*)null);
        _context.PSSetShader(_seedPs, (ID3D11ClassInstance**)null, 0);
        _context.Draw(3, 0);
        _readIsA = true;
    }

    private void Step(ID3D11RenderTargetView* target, ID3D11ShaderResourceView* source)
    {
        _context.OMSetRenderTargets(1, &target, (ID3D11DepthStencilView*)null);
        _context.PSSetShader(_stepPs, (ID3D11ClassInstance**)null, 0);
        ID3D11SamplerState* samp = _wrapSampler.Handle;
        _context.PSSetSamplers(0, 1, &samp);
        _context.PSSetShaderResources(0, 1, &source);
        _context.Draw(3, 0);
        ID3D11ShaderResourceView* nullSrv = null;
        _context.PSSetShaderResources(0, 1, &nullSrv);
    }

    private void Colorize()
    {
        ID3D11RenderTargetView* rtv = _screenRtv.Handle;
        _context.OMSetRenderTargets(1, &rtv, (ID3D11DepthStencilView*)null);
        _context.PSSetShader(_colorizePs, (ID3D11ClassInstance**)null, 0);
        ID3D11SamplerState* samp = _clampSampler.Handle;
        _context.PSSetSamplers(0, 1, &samp);
        ID3D11ShaderResourceView* src = _readIsA ? _stateSrvA.Handle : _stateSrvB.Handle;
        _context.PSSetShaderResources(0, 1, &src);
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

    private void FullscreenPass(ComPtr<ID3D11PixelShader> ps, ID3D11RenderTargetView* target, ID3D11ShaderResourceView* source)
    {
        _context.OMSetRenderTargets(1, &target, (ID3D11DepthStencilView*)null);
        _context.PSSetShader(ps, (ID3D11ClassInstance**)null, 0);
        _context.PSSetShaderResources(0, 1, &source);
        _context.Draw(3, 0);
        ID3D11ShaderResourceView* nullSrv = null;
        _context.PSSetShaderResources(0, 1, &nullSrv);
    }

    private void Composite(GpuContext ctx)
    {
        ID3D11RenderTargetView* backbuffer = ctx.BackbufferRtv.Handle;
        _context.OMSetRenderTargets(1, &backbuffer, (ID3D11DepthStencilView*)null);
        _context.PSSetShader(_tonemapPs, (ID3D11ClassInstance**)null, 0);
        ID3D11SamplerState* samp = _clampSampler.Handle;
        _context.PSSetSamplers(0, 1, &samp);
        var srvs = stackalloc ID3D11ShaderResourceView*[2] { _screenSrv.Handle, _bloomSrvA.Handle };
        _context.PSSetShaderResources(0, 2, srvs);
        _context.Draw(3, 0);
        var nullSrvs = stackalloc ID3D11ShaderResourceView*[2] { null, null };
        _context.PSSetShaderResources(0, 2, nullSrvs);
    }

    // ---- Pointer: a tuning fork that sets a disc of oscillators to one phase ----
    public void PointerDown(float x, float y, int width, int height) => SetStamp(x, y, width, height);
    public void PointerDrag(float x, float y, int width, int height) => SetStamp(x, y, width, height);
    public void PointerUp() => _stampActive = false;

    private void SetStamp(float x, float y, int width, int height)
    {
        float sx = x / Math.Max(1, width);
        float sy = y / Math.Max(1, height);
        Vector2 aspect = width >= height ? new Vector2((float)width / height, 1f) : new Vector2(1f, (float)height / width);
        _stampUv = (new Vector2(sx, sy) - new Vector2(0.5f)) * aspect + new Vector2(0.5f);
        _stampActive = true;
    }

    public void Dispose()
    {
        _audio?.Dispose(); _audio = null;
        _reduceStaging.Dispose();
        DisposeTarget(ref _reduceTex, ref _reduceRtv, ref _reduceSrv);
        DisposeTarget(ref _bloomTexB, ref _bloomRtvB, ref _bloomSrvB);
        DisposeTarget(ref _bloomTexA, ref _bloomRtvA, ref _bloomSrvA);
        DisposeTarget(ref _screenTex, ref _screenRtv, ref _screenSrv);
        DisposeTarget(ref _stateTexB, ref _stateRtvB, ref _stateSrvB);
        DisposeTarget(ref _stateTexA, ref _stateRtvA, ref _stateSrvA);
        _clampSampler.Dispose(); _wrapSampler.Dispose();
        _cb.Dispose();
        _tonemapPs.Dispose(); _blurVPs.Dispose(); _blurHPs.Dispose(); _brightPs.Dispose();
        _reducePs.Dispose(); _colorizePs.Dispose(); _seedPs.Dispose(); _stepPs.Dispose(); _fullscreenVs.Dispose();
    }

    private const string ShaderSource = """
        cbuffer CB : register(b0)
        {
            float2 Res;
            float2 SimRes;
            float Time;
            float Dt;
            float R;
            float Coupling;
            float Spread;
            float Exposure;
            float BloomStrength;
            float BloomThreshold;
            uint CouplingMode;
            uint ColorMode;
            float StampRadius;
            float StampAmount;
            float2 Stamp;
            float StampPhase;
            float FreqSeed;
            float2 SeedOffset;
            float Pad0;
            float Pad1;
        };

        static const float TAU = 6.28318530718;

        Texture2D Tex0 : register(t0);
        Texture2D Tex1 : register(t1);
        SamplerState Samp : register(s0);

        struct FSOut { float4 pos : SV_Position; float2 uv : TEXCOORD0; };
        FSOut FullscreenVS(uint vid : SV_VertexID)
        {
            FSOut o;
            o.uv = float2((vid << 1) & 2, vid & 2);
            o.pos = float4(o.uv * float2(2, -2) + float2(-1, 1), 0, 1);
            return o;
        }

        float hash21(float2 p) { p = frac(p * float2(123.34, 345.45)); p += dot(p, p + 34.345); return frac(p.x * p.y); }

        // Each cell's natural frequency: a smooth-ish distribution centred on 0, from four
        // decorrelated hashes (approximately Gaussian). Deterministic per cell + FreqSeed.
        float omegaOf(float2 cell)
        {
            float h1 = hash21(cell + float2(FreqSeed, 11.7));
            float h2 = hash21(cell * 1.37 + float2(3.2, FreqSeed));
            float h3 = hash21(cell * 0.71 + float2(FreqSeed * 0.5, 5.9));
            float h4 = hash21(cell * 2.19 + float2(9.1, FreqSeed * 1.3));
            return (h1 + h2 + h3 + h4 - 2.0);   // ~ mean 0, range [-2,2]
        }

        // Seed: random phases, coherence 0.
        float4 SeedPS(FSOut i) : SV_Target
        {
            float2 cell = i.uv * SimRes;
            float th = hash21(cell + SeedOffset) * TAU;
            return float4(th, 0.0, 0, 1);
        }

        // Coupling kernel weight at normalized radius rr in [0,1].
        float couplingWeight(float rr)
        {
            if (CouplingMode == 0)        // Local: short-range Gaussian
                return exp(-(rr * 2.5) * (rr * 2.5));
            else if (CouplingMode == 1)   // Ring: annulus (Chan bump), peaks at rr=0.5 -> chimeras
            {
                float x = 4.0 * rr * (1.0 - rr);
                return exp(4.0 - 4.0 / max(x, 1e-6));
            }
            return 1.0;                   // Wide: flat disc (near-global coupling)
        }

        // ---- Kuramoto step: nudge each phase toward its neighbourhood's mean phase ----
        float4 KuramotoPS(FSOut i) : SV_Target
        {
            float2 texel = 1.0 / SimRes;
            float th = Tex0.SampleLevel(Samp, i.uv, 0).r;

            float C = 0.0, S = 0.0, W = 0.0;
            [loop] for (int dy = -18; dy <= 18; dy++)
            {
                [loop] for (int dx = -18; dx <= 18; dx++)
                {
                    if (dx == 0 && dy == 0) continue;
                    float2 d = float2(dx, dy);
                    float rr = length(d) / R;
                    if (rr > 1.0) continue;
                    float k = couplingWeight(rr);
                    float nth = Tex0.SampleLevel(Samp, i.uv + d * texel, 0).r;
                    C += k * cos(nth);
                    S += k * sin(nth);
                    W += k;
                }
            }

            float meanC = W > 1e-6 ? C / W : 0.0;
            float meanS = W > 1e-6 ? S / W : 0.0;
            float r = sqrt(meanC * meanC + meanS * meanS);   // local coherence in [0,1]
            float psi = atan2(meanS, meanC);                 // local mean phase

            float omega = Spread * omegaOf(i.uv * SimRes);
            float thNew = th + Dt * (omega + Coupling * r * sin(psi - th));

            // Tuning fork: force a disc of cells to one phase.
            if (Stamp.x >= 0.0)
            {
                float2 q = i.uv - Stamp;
                if (dot(q, q) < StampRadius * StampRadius)
                    thNew = StampPhase;
            }

            thNew = frac(thNew / TAU) * TAU;   // wrap into [0, TAU)
            return float4(thNew, r, 0, 1);
        }

        // Reduction: average (cos theta, sin theta) over an 8x8 block of the field. Rendered
        // into a 64x64 target; the CPU averages that to the global order parameter r*e^{i psi}.
        float4 ReducePS(FSOut i) : SV_Target
        {
            int2 blk = int2(i.pos.xy) * 8;
            float sc = 0.0, ss = 0.0;
            [unroll] for (int dy = 0; dy < 8; dy++)
            {
                [unroll] for (int dx = 0; dx < 8; dx++)
                {
                    float th = Tex0.Load(int3(blk + int2(dx, dy), 0)).r;
                    sc += cos(th);
                    ss += sin(th);
                }
            }
            return float4(sc / 64.0, ss / 64.0, 0.0, 1.0);
        }

        // World is a square field; letterbox it into a centred square of the window.
        float2 aspectScale() { return Res.x >= Res.y ? float2(Res.x / Res.y, 1.0) : float2(1.0, Res.y / Res.x); }

        float3 hsv2rgb(float3 c)
        {
            float3 rgb = clamp(abs(fmod(c.x * 6.0 + float3(0, 4, 2), 6.0) - 3.0) - 1.0, 0.0, 1.0);
            rgb = rgb * rgb * (3.0 - 2.0 * rgb);
            return c.z * lerp(float3(1, 1, 1), rgb, c.y);
        }

        // Phase -> colour. Brightness rises with local coherence r so synchronized voices
        // glow and the incoherent sea stays dim (and below the bloom threshold).
        float3 phaseColor(uint mode, float th, float r)
        {
            float h = frac(th / TAU);
            float val = 0.10 + 0.95 * r;
            if (mode == 0)   // Phase wheel
                return hsv2rgb(float3(h, lerp(0.30, 1.0, r), val));
            if (mode == 1)   // Ember: warm band, phase shifts hue slightly
                return hsv2rgb(float3(0.02 + 0.10 * h, 0.85, val));
            if (mode == 2)   // Aurora: green-cyan-violet
                return hsv2rgb(float3(0.36 + 0.30 * h, 0.75, val));
            // Ink: monochrome, phase read as a subtle standing wave
            float g = (0.5 + 0.5 * cos(th)) * val;
            return float3(g, g, g);
        }

        float4 ColorizePS(FSOut i) : SV_Target
        {
            float2 w = (i.uv - 0.5) * aspectScale() + 0.5;
            bool inb = !(w.x < 0.0 || w.x > 1.0 || w.y < 0.0 || w.y > 1.0);
            float2 s = inb ? Tex0.SampleLevel(Samp, w, 0).rg : float2(0.0, 0.0);
            float3 col = phaseColor(ColorMode, s.r, s.g);
            return float4(col, 1.0);
        }

        float4 BrightPS(FSOut i) : SV_Target
        {
            float3 c = max(Tex0.SampleLevel(Samp, i.uv, 0).rgb, 0.0);
            float luma = max(c.r, max(c.g, c.b));
            float knee = smoothstep(BloomThreshold, BloomThreshold * 2.0 + 0.001, luma);
            return float4(c * knee, 1.0);
        }
        float3 blur13(float2 uv, float2 dir)
        {
            float3 sum = Tex0.SampleLevel(Samp, uv, 0).rgb * 0.2270270270;
            float2 o1 = dir * 1.3846153846, o2 = dir * 3.2307692308;
            sum += Tex0.SampleLevel(Samp, uv + o1, 0).rgb * 0.3162162162;
            sum += Tex0.SampleLevel(Samp, uv - o1, 0).rgb * 0.3162162162;
            sum += Tex0.SampleLevel(Samp, uv + o2, 0).rgb * 0.0702702703;
            sum += Tex0.SampleLevel(Samp, uv - o2, 0).rgb * 0.0702702703;
            return sum;
        }
        float4 BlurHPS(FSOut i) : SV_Target { float2 t = 2.0 / Res; return float4(blur13(i.uv, float2(t.x, 0)), 1.0); }
        float4 BlurVPS(FSOut i) : SV_Target { float2 t = 2.0 / Res; return float4(blur13(i.uv, float2(0, t.y)), 1.0); }

        float4 TonemapPS(FSOut i) : SV_Target
        {
            float3 acc = max(Tex0.SampleLevel(Samp, i.uv, 0).rgb, 0.0);
            float3 bloom = max(Tex1.SampleLevel(Samp, i.uv, 0).rgb, 0.0);
            float3 hdr = (acc + bloom * BloomStrength) * Exposure;
            float3 mapped = 1.0 - exp(-hdr);
            mapped = pow(max(mapped, 0.0), 1.0 / 2.2);
            float2 q = i.uv - 0.5;
            float vig = smoothstep(0.95, 0.35, length(q));
            mapped *= lerp(0.85, 1.0, vig);
            return float4(mapped, 1.0);
        }
        """;
}
