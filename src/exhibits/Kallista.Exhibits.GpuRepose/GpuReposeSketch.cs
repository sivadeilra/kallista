using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Kallista.Canvas;
using Kallista.Gpu;
using NAudio.Wave;
using Silk.NET.Core.Native;
using Silk.NET.Direct3D11;
using Silk.NET.DXGI;

namespace Kallista.Exhibits.GpuRepose;

/// <summary>
/// Repose — a physically-collided granular Galton board. Where Quincunx prescribes the law
/// with a per-row coin-flip, here every grain is a real disc: it falls under gravity, collides
/// with its neighbours and with the pins (soft-sphere contact forces plus friction), and piles
/// up with a genuine angle of repose. The bell curve — if it appears for round pins — is not
/// imposed but emergent, the Central Limit Theorem falling out of sand. Different pin shapes
/// deflect differently, so the distribution is written by geometry. Runs a parallel Discrete
/// Element Method on the CPU; renders on the GPU.
/// </summary>
public sealed unsafe class GpuReposeSketch : IGpuSketch, IConfigurableSketch, IPointerSketch
{
    private const int MaxGrains = 6000;
    private const float R = 0.008f;            // grain radius
    private const int Substeps = 10;
    private const float MaxSpeed = 2.5f;       // terminal-velocity clamp (keeps steep-wall contacts stable)

    // Contact model.
    private const float Kn = 1600f;            // normal stiffness
    private const float Cn = 34f;              // normal damping (inelastic, e~0.25 -- real sand, not bouncy)
    private const float Mu = 0.28f;            // friction coefficient
    private const float Ct = 14f;              // tangential viscosity
    private const float Gravity = 1.9f;
    private const float Drag = 0.6f;           // global linear drag (per second)

    private const float WallX = 0.9f;
    private const float FloorY = -0.92f;
    private const float SourceY = 0.92f;

    // Pin lattice (drawn + physical). Wide gaps so grains flow between pins, not jam.
    private const int Rows = 10;
    private const float PinTopY = 0.72f;
    private const float RowDy = 0.055f;
    private const float PinStep = 0.055f;      // half horizontal spacing (gap ~4x grain diameter)
    private const float PinR = 0.018f;

    // Collection slots -- vertical dividers that trap grains in columns so the distribution
    // stays legible (real sand would otherwise spread to its angle of repose).
    private const float BinW = 0.11f;
    private const float DivOff = 0.055f;       // divider x = DivOff + k*BinW (aligned to last pin row)
    private const float DivTopY = 0.19f;
    private const float DivHalf = 0.005f;

    public string Title => "Kallista · Repose";

    private static readonly string[] BoardNames = { "Bell", "Stars", "Twin", "Narrow" };
    private static readonly string[] ColorNames = { "Sand", "Slate", "Ember" };
    private static readonly string[] SoundNames = { "Off", "On" };

    // Grain state.
    private readonly float[] _px = new float[MaxGrains];
    private readonly float[] _py = new float[MaxGrains];
    private readonly float[] _vx = new float[MaxGrains];
    private readonly float[] _vy = new float[MaxGrains];
    private readonly float[] _ax = new float[MaxGrains];
    private readonly float[] _ay = new float[MaxGrains];
    private readonly float[] _aprevX = new float[MaxGrains];
    private readonly float[] _aprevY = new float[MaxGrains];
    private readonly float[] _acoust = new float[MaxGrains];   // per-grain contact jerk this frame (audio tap)
    private readonly float[] _shade = new float[MaxGrains];
    private readonly byte[] _active = new byte[MaxGrains];
    private readonly byte[] _colorTag = new byte[MaxGrains];   // 0 sand, 1 blue, 2 red (persists across chambers)
    private readonly float[] _gpu = new float[MaxGrains * 4];

    // Spatial hash grid (a moving vertical window that follows the camera).
    private const float CellSize = 2f * R;
    private const float GridH = 5.4f;
    private const int GridCols = (int)(2f / CellSize) + 2;
    private const int GridRows = (int)(GridH / CellSize) + 2;
    private readonly int[] _cellHead = new int[GridCols * GridRows];
    private readonly int[] _cellNext = new int[MaxGrains];
    private float _gridTopY;

    // Endless-fall state. The sand is conserved; chambers are stacked in world space
    // (period 2 in y) and the camera follows the sand down. Stage 0 pour (once), 1 settle,
    // 2 drain (the floor gate opens and the bell pours into the chamber below).
    private int _released;
    private int _stage;
    private int _typeCur;        // chamber type at world 0 (current)
    private int _typeNext;       // chamber type at world -2 (next, filling)
    private int _colored;        // 1 if grains currently carry colour
    private int _sinceColor;     // chambers since colouring (forces a bleach after a few)
    private static readonly int[] PlainTypes = { 0, 1, 4, 5, 6 };  // Pins, Hourglass, Wind, Vortex, Avalanche
    private float _settleT;
    private float _camY;         // world Y shown at board-space centre
    private float _gate;         // 0..1 openness of the current chamber's floor
    private const float GateHalf = 0.16f;   // half-width of the drain aperture when fully open
    private const float FunnelSlope = 1.2f; // draining floor becomes a V that funnels to the drain
    private const float NeckHalf = 0.11f;   // hourglass shelf hole half-width
    private const float NeckY = 0.30f;      // shelf sits above centre; the lower bulb holds the packet
    private const float ShelfSlope = 0.4f;  // gentle funnel on the shelf (drains to the hole, no fling)
    private const float ColorSplitY = 0.5f;   // coloring-chamber splitter disc centre
    private const float ColorSplitR = 0.16f;
    private const float ColorPaintY = 0.15f;  // below this line, grains take their side's colour
    private const float BleachY = 0.5f;       // bleacher wash line (below it, colour resets to sand)
    private const float WindForce = 0.6f;     // steady horizontal breeze in the wind chamber
    private const float WindPostYc = -0.5f;   // obstacle posts: centre y, half extents
    private const float WindPostHW = 0.035f;
    private const float WindPostHH = 0.42f;
    private static readonly float[] WindPostX = { -0.45f, 0.0f, 0.45f };
    private const float VortexY = -0.35f;     // vortex swirl centre
    private const float VortexSwirl = 1.5f;   // tangential force
    private const float VortexInward = 1.1f;  // radial pull toward the sink
    private const float MesaHW = 0.38f;       // avalanche plateau half-width
    private const float MesaCY = -0.60f;      // plateau centre y (top at MesaCY+MesaHH)
    private const float MesaHH = 0.32f;
    private float _pinFade = 1f;

    private int _boardMode;
    private int _colorMode;
    private bool _pinsOn = true;
    private int _pinShape;       // 0 circle, 1 star, 2 square
    private bool _twin;
    private float _apA;
    private float _apB;
    private float _wall = WallX;
    private bool _needRestart = true;

    private float _aperture;
    private bool _pointerActive;
    private float _exposure = 1.2f;

    private readonly Random _rng = new();

    private ComPtr<ID3D11Device> _device;
    private ComPtr<ID3D11DeviceContext> _context;
    private ComPtr<ID3D11VertexShader> _fullscreenVs;
    private ComPtr<ID3D11VertexShader> _grainVs;
    private ComPtr<ID3D11PixelShader> _grainPs;
    private ComPtr<ID3D11PixelShader> _backgroundPs;
    private ComPtr<ID3D11PixelShader> _brightPs;
    private ComPtr<ID3D11PixelShader> _blurHPs;
    private ComPtr<ID3D11PixelShader> _blurVPs;
    private ComPtr<ID3D11PixelShader> _tonemapPs;
    private ComPtr<ID3D11Buffer> _cb;
    private ComPtr<ID3D11Buffer> _grainBuf;
    private ComPtr<ID3D11ShaderResourceView> _grainSrv;
    private ComPtr<ID3D11SamplerState> _clampSampler;
    private ComPtr<ID3D11BlendState> _alphaBlend;
    private ComPtr<ID3D11RasterizerState> _noCull;
    private ComPtr<ID3D11Texture2D> _screenTex;
    private ComPtr<ID3D11RenderTargetView> _screenRtv;
    private ComPtr<ID3D11ShaderResourceView> _screenSrv;
    private ComPtr<ID3D11Texture2D> _bloomTexA;
    private ComPtr<ID3D11RenderTargetView> _bloomRtvA;
    private ComPtr<ID3D11ShaderResourceView> _bloomSrvA;
    private ComPtr<ID3D11Texture2D> _bloomTexB;
    private ComPtr<ID3D11RenderTargetView> _bloomRtvB;
    private ComPtr<ID3D11ShaderResourceView> _bloomSrvB;
    private int _bloomWidth, _bloomHeight, _texWidth, _texHeight;

    private string? _diagPath;
    private long _diagFrame;

    // Audio — the sound of sand, driven by per-grain contact jerk.
    private const float PowerRef = 45f;       // mean jerk-power mapping to full hiss (calibrated)
    private const float ClickThresh = 22f;    // per-grain jerk counting as a strong impact
    private ReposeAudio? _audio;
    private bool _soundOn;
    private float _level = 0.7f;
    private float _hissSmooth;
    private string? _audioLogPath;
    private bool _audioLogOn;
    private long _audioFrame;
    private WaveFileWriter? _wavWriter;   // offline render of the real sim audio
    private float[] _wavBuf = new float[4096];

    public IReadOnlyList<SketchOption> Options => new[]
    {
        new SketchOption { Name = "Board", Choices = BoardNames, DefaultIndex = 0, OnSelected = SetBoard },
        new SketchOption { Name = "Color", Choices = ColorNames, DefaultIndex = 0, OnSelected = i => _colorMode = i },
        new SketchOption { Name = "Sound", Choices = SoundNames, DefaultIndex = 0, OnSelected = SetSound },
    };

    public IReadOnlyList<SketchSlider> Sliders => new[]
    {
        new SketchSlider { Name = "Exposure", Min = 0.4, Max = 3, Default = 1.2, Format = "0.00", OnChanged = v => _exposure = (float)v },
        new SketchSlider { Name = "Volume", Min = 0.0, Max = 1.0, Default = 0.7, Format = "0.00", OnChanged = v => _level = (float)v },
    };

    private void SetBoard(int i)
    {
        _boardMode = i;
        switch (i)
        {
            case 0: _pinsOn = true; _pinShape = 0; _twin = false; _apA = 0; _apB = 0; _wall = WallX; break;   // Bell (round pins)
            case 1: _pinsOn = true; _pinShape = 1; _twin = false; _apA = 0; _apB = 0; _wall = WallX; break;   // Stars
            case 2: _pinsOn = true; _pinShape = 2; _twin = true; _apA = -0.4f; _apB = 0.4f; _wall = WallX; break; // Twin
            case 3: _pinsOn = true; _pinShape = 0; _twin = false; _apA = 0; _apB = 0; _wall = 0.45f; break;   // Narrow
        }
        _needRestart = true;
    }

    private void SetSound(int i)
    {
        _soundOn = i == 1;
        if (_soundOn && _audio == null)
        {
            _audio = new ReposeAudio();
            _audio.Start();
        }
    }

    private void Restart()
    {
        Array.Clear(_active);
        Array.Clear(_colorTag);
        _released = 0;
        _stage = 0;
        _colored = 0;
        _sinceColor = 0;
        _typeCur = 0;
        _typeNext = NextChamberType();
        _settleT = 0;
        _camY = 0;
        _gate = 0;
        _gridTopY = 1.7f;
        _aperture = _apA;
    }

    private struct ReposeParams
    {
        public Vector2 Res;
        public float PinFade;
        public uint PinShape;
        public float PinTopY;
        public float RowDy;
        public float StepX;
        public uint PinRows;
        public float WallX;
        public float FloorY;
        public float GrainRadius;
        public uint ColorMode;
        public float Exposure;
        public float BloomStrength;
        public float BloomThreshold;
        public float Time;
        public float CamY;
        public float Gate;
        public float GateHalfW;
        public uint TypeCur;
        public uint TypeNext;
        public float Pad0;
        public float Pad1;
        public float Pad2;
    }

    public void Initialize(GpuContext ctx)
    {
        _device = ctx.Device;
        _context = ctx.Context;
        CompileShaders(ctx);
        CreateConstantBuffer();
        CreateGrainBuffer();
        CreateStates();
        CreateSizedResources(ctx);
        _diagPath = Environment.GetEnvironmentVariable("KALLISTA_REPOSE_LOG");
        _audioLogPath = Environment.GetEnvironmentVariable("KALLISTA_REPOSE_AUDIO_LOG");
        _audioLogOn = !string.IsNullOrEmpty(_audioLogPath);
        string? wavPath = Environment.GetEnvironmentVariable("KALLISTA_REPOSE_WAV");
        if (!string.IsNullOrEmpty(wavPath))
        {
            // Offline: drive the synth headless (no device) and write its output to a WAV.
            _audio = new ReposeAudio();
            _soundOn = true;
            _wavWriter = new WaveFileWriter(wavPath, WaveFormat.CreateIeeeFloatWaveFormat(48000, 2));
        }
        _needRestart = true;
    }

    private void CompileShaders(GpuContext ctx)
    {
        byte[] fsVs = ctx.Compile(ShaderSource, "FullscreenVS", "vs_5_0");
        byte[] grainVs = ctx.Compile(ShaderSource, "GrainVS", "vs_5_0");
        byte[] grainPs = ctx.Compile(ShaderSource, "GrainPS", "ps_5_0");
        byte[] bgPs = ctx.Compile(ShaderSource, "BackgroundPS", "ps_5_0");
        byte[] brightPs = ctx.Compile(ShaderSource, "BrightPS", "ps_5_0");
        byte[] blurHPs = ctx.Compile(ShaderSource, "BlurHPS", "ps_5_0");
        byte[] blurVPs = ctx.Compile(ShaderSource, "BlurVPS", "ps_5_0");
        byte[] tmPs = ctx.Compile(ShaderSource, "TonemapPS", "ps_5_0");

        fixed (byte* p = fsVs) SilkMarshal.ThrowHResult(_device.CreateVertexShader(p, (nuint)fsVs.Length, (ID3D11ClassLinkage*)null, _fullscreenVs.GetAddressOf()));
        fixed (byte* p = grainVs) SilkMarshal.ThrowHResult(_device.CreateVertexShader(p, (nuint)grainVs.Length, (ID3D11ClassLinkage*)null, _grainVs.GetAddressOf()));
        fixed (byte* p = grainPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)grainPs.Length, (ID3D11ClassLinkage*)null, _grainPs.GetAddressOf()));
        fixed (byte* p = bgPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)bgPs.Length, (ID3D11ClassLinkage*)null, _backgroundPs.GetAddressOf()));
        fixed (byte* p = brightPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)brightPs.Length, (ID3D11ClassLinkage*)null, _brightPs.GetAddressOf()));
        fixed (byte* p = blurHPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)blurHPs.Length, (ID3D11ClassLinkage*)null, _blurHPs.GetAddressOf()));
        fixed (byte* p = blurVPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)blurVPs.Length, (ID3D11ClassLinkage*)null, _blurVPs.GetAddressOf()));
        fixed (byte* p = tmPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)tmPs.Length, (ID3D11ClassLinkage*)null, _tonemapPs.GetAddressOf()));
    }

    private void CreateConstantBuffer()
    {
        var desc = new BufferDesc
        {
            ByteWidth = (uint)((sizeof(ReposeParams) + 15) & ~15),
            Usage = Usage.Dynamic,
            BindFlags = (uint)BindFlag.ConstantBuffer,
            CPUAccessFlags = (uint)CpuAccessFlag.Write,
        };
        SilkMarshal.ThrowHResult(_device.CreateBuffer(&desc, (SubresourceData*)null, _cb.GetAddressOf()));
    }

    private void CreateGrainBuffer()
    {
        var desc = new BufferDesc
        {
            ByteWidth = (uint)(MaxGrains * 16),
            Usage = Usage.Dynamic,
            BindFlags = (uint)BindFlag.ShaderResource,
            CPUAccessFlags = (uint)CpuAccessFlag.Write,
        };
        SilkMarshal.ThrowHResult(_device.CreateBuffer(&desc, (SubresourceData*)null, _grainBuf.GetAddressOf()));
        var srv = new ShaderResourceViewDesc
        {
            Format = Format.FormatR32G32B32A32Float,
            ViewDimension = D3DSrvDimension.D3D11SrvDimensionBuffer,
        };
        srv.Anonymous.Buffer.FirstElement = 0;
        srv.Anonymous.Buffer.NumElements = MaxGrains;
        SilkMarshal.ThrowHResult(_device.CreateShaderResourceView((ID3D11Resource*)_grainBuf.Handle, &srv, _grainSrv.GetAddressOf()));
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

        var bd = new BlendDesc { AlphaToCoverageEnable = 0, IndependentBlendEnable = 0 };
        bd.RenderTarget[0] = new RenderTargetBlendDesc
        {
            BlendEnable = 1,
            SrcBlend = Blend.One,
            DestBlend = Blend.InvSrcAlpha,
            BlendOp = BlendOp.Add,
            SrcBlendAlpha = Blend.One,
            DestBlendAlpha = Blend.InvSrcAlpha,
            BlendOpAlpha = BlendOp.Add,
            RenderTargetWriteMask = (byte)ColorWriteEnable.All,
        };
        SilkMarshal.ThrowHResult(_device.CreateBlendState(&bd, _alphaBlend.GetAddressOf()));

        var rd = new RasterizerDesc { FillMode = FillMode.Solid, CullMode = CullMode.None, FrontCounterClockwise = 0, DepthClipEnable = 1 };
        SilkMarshal.ThrowHResult(_device.CreateRasterizerState(&rd, _noCull.GetAddressOf()));
    }

    private ComPtr<ID3D11Texture2D> CreateTarget(int w, int h, Format fmt, out ComPtr<ID3D11RenderTargetView> rtv, out ComPtr<ID3D11ShaderResourceView> srv)
    {
        ComPtr<ID3D11Texture2D> tex = default;
        var desc = new Texture2DDesc
        {
            Width = (uint)w, Height = (uint)h, MipLevels = 1, ArraySize = 1, Format = fmt,
            SampleDesc = new SampleDesc(1, 0), Usage = Usage.Default,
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

    private void CreateSizedResources(GpuContext ctx)
    {
        DisposeTarget(ref _screenTex, ref _screenRtv, ref _screenSrv);
        DisposeTarget(ref _bloomTexA, ref _bloomRtvA, ref _bloomSrvA);
        DisposeTarget(ref _bloomTexB, ref _bloomRtvB, ref _bloomSrvB);
        _screenTex = CreateTarget(ctx.Width, ctx.Height, Format.FormatR16G16B16A16Float, out _screenRtv, out _screenSrv);
        _texWidth = ctx.Width; _texHeight = ctx.Height;
        _bloomWidth = Math.Max(1, (ctx.Width + 1) / 2);
        _bloomHeight = Math.Max(1, (ctx.Height + 1) / 2);
        _bloomTexA = CreateTarget(_bloomWidth, _bloomHeight, Format.FormatR16G16B16A16Float, out _bloomRtvA, out _bloomSrvA);
        _bloomTexB = CreateTarget(_bloomWidth, _bloomHeight, Format.FormatR16G16B16A16Float, out _bloomRtvB, out _bloomSrvB);
    }

    private void DisposeTarget(ref ComPtr<ID3D11Texture2D> tex, ref ComPtr<ID3D11RenderTargetView> rtv, ref ComPtr<ID3D11ShaderResourceView> srv)
    {
        srv.Dispose(); srv = default;
        rtv.Dispose(); rtv = default;
        tex.Dispose(); tex = default;
    }

    public void Render(GpuContext ctx, FrameInfo frame)
    {
        if (_needRestart) { Restart(); _needRestart = false; }
        Simulate((float)Math.Min(frame.DeltaSeconds, 1.0 / 30.0));
        UploadGrains();
        UpdateConstants(ctx, (float)frame.TotalSeconds);

        if (_diagPath != null && (++_diagFrame % 30 == 0))
            File.AppendAllText(_diagPath, $"f={_diagFrame} stage={_stage} cur={_typeCur} next={_typeNext} colored={ColoredCount()} camY={_camY:0.00} ke={MeanKineticEnergy():0.00000} below={FractionBelow(-1f):0.00}\n");

        ID3D11Buffer* cb = _cb.Handle;
        _context.VSSetConstantBuffers(0, 1, &cb);
        _context.PSSetConstantBuffers(0, 1, &cb);
        _context.IASetInputLayout((ID3D11InputLayout*)null);
        _context.IASetPrimitiveTopology(D3DPrimitiveTopology.D3DPrimitiveTopologyTrianglelist);
        _context.RSSetState(_noCull);

        SetViewport(_texWidth, _texHeight);
        _context.OMSetBlendState((ID3D11BlendState*)null, (float*)null, 0xffffffff);
        ID3D11RenderTargetView* screen = _screenRtv.Handle;
        _context.OMSetRenderTargets(1, &screen, (ID3D11DepthStencilView*)null);
        _context.VSSetShader(_fullscreenVs, (ID3D11ClassInstance**)null, 0);
        _context.PSSetShader(_backgroundPs, (ID3D11ClassInstance**)null, 0);
        _context.Draw(3, 0);

        _context.OMSetBlendState(_alphaBlend, (float*)null, 0xffffffff);
        _context.VSSetShader(_grainVs, (ID3D11ClassInstance**)null, 0);
        _context.PSSetShader(_grainPs, (ID3D11ClassInstance**)null, 0);
        ID3D11ShaderResourceView* gsrv = _grainSrv.Handle;
        _context.VSSetShaderResources(3, 1, &gsrv);
        _context.Draw((uint)(MaxGrains * 6), 0);
        ID3D11ShaderResourceView* nullSrv = null;
        _context.VSSetShaderResources(3, 1, &nullSrv);

        _context.OMSetBlendState((ID3D11BlendState*)null, (float*)null, 0xffffffff);
        Bloom();
        SetViewport(_texWidth, _texHeight);
        Composite(ctx);
    }

    // ---- Granular DEM ----
    private void Simulate(float dt)
    {
        _gridTopY = _camY + 1.7f;

        // Initial pour — fills the first chamber. Thereafter the sand is conserved and
        // simply hands off from one chamber to the next under gravity.
        if (_stage == 0 && _released < MaxGrains)
        {
            int batch = Math.Min(2, MaxGrains - _released);
            for (int n = 0; n < batch; n++)
            {
                int idx = _released++;
                float ap = _twin ? (idx % 2 == 0 ? _apA : _apB) : _aperture;
                _px[idx] = ap + ((float)_rng.NextDouble() - 0.5f) * 0.06f;
                _py[idx] = SourceY + (float)_rng.NextDouble() * 0.04f;
                _vx[idx] = ((float)_rng.NextDouble() - 0.5f) * 0.05f;
                _vy[idx] = -0.2f;
                _shade[idx] = 0.35f + (float)_rng.NextDouble() * 0.65f;
                _active[idx] = 1;
                _colorTag[idx] = 0;
            }
        }

        int count = _released;
        if (count > 0)
        {
            bool acoustOn = _soundOn || _audioLogOn;
            if (acoustOn) Array.Clear(_acoust, 0, count);
            float sub = dt / Substeps;
            float dragF = Math.Max(0f, 1f - Drag * sub);
            for (int s = 0; s < Substeps; s++)
            {
                BuildGrid(count);
                ComputeForces(count);
                Parallel.For(0, count, i =>
                {
                    if (_active[i] == 0) return;
                    float vx = (_vx[i] + _ax[i] * sub) * dragF;
                    float vy = (_vy[i] + _ay[i] * sub) * dragF;
                    float sp2 = vx * vx + vy * vy;
                    if (sp2 > MaxSpeed * MaxSpeed) { float sc = MaxSpeed / MathF.Sqrt(sp2); vx *= sc; vy *= sc; }
                    if (acoustOn)
                    {
                        float jx = _ax[i] - _aprevX[i], jy = _ay[i] - _aprevY[i];
                        _acoust[i] += MathF.Sqrt(jx * jx + jy * jy);
                        _aprevX[i] = _ax[i]; _aprevY[i] = _ay[i];
                    }
                    _vx[i] = vx; _vy[i] = vy;
                    _px[i] += vx * sub;
                    _py[i] += vy * sub;
                });
            }
            ApplyChamberState(count);
        }

        // Stage machine: pour -> settle (bell forms) -> drain (gate opens, sand falls) -> rebase.
        if (_stage == 0)
        {
            if (_released >= MaxGrains && MeanKineticEnergy() < 0.006f)
            { _stage = 1; _settleT = 0; }
        }
        else if (_stage == 1)
        {
            _settleT += dt;
            if ((_settleT > 2.4f && MeanKineticEnergy() < 0.02f) || _settleT > 5.5f)
                _stage = 2;
        }
        else if (_stage == 2)
        {
            _gate = Math.Min(1f, _gate + dt * 0.7f);
            if (FractionBelow(-1f) > 0.95f)
            {
                // The sand has handed off. Rebase world so the new chamber is centred at 0
                // (this shift is invisible: chambers tile with period 2 and the camera shifts too).
                for (int i = 0; i < count; i++) if (_active[i] != 0) _py[i] += 2f;
                _camY += 2f;
                _gate = 0f;
                _stage = 1;
                _settleT = 0;
                _typeCur = _typeNext;
                _typeNext = NextChamberType();
            }
        }

        // Camera eases toward the current chamber (0) while settling, or toward the next
        // chamber (-2) while draining — a hold-then-descend rhythm.
        float target = _stage == 2 ? -2f : 0f;
        _camY += (target - _camY) * MathF.Min(1f, dt * 1.2f);

        DriveAudio(count);

        if (_wavWriter != null)
        {
            int n = (int)MathF.Round(48000f * dt);
            if (n > 0)
            {
                if (_wavBuf.Length < n * 2) _wavBuf = new float[n * 2];
                _audio!.Synth.Read(_wavBuf, 0, n * 2);
                _wavWriter.WriteSamples(_wavBuf, 0, n * 2);
            }
        }
    }

    // Reduce the per-grain contact jerk into audio features and voice them.
    private void DriveAudio(int count)
    {
        if (!_soundOn && !_audioLogOn) return;

        double pw = 0, wsum = 0, cx = 0, cx2 = 0;
        int strong = 0;
        for (int i = 0; i < count; i++)
        {
            if (_active[i] == 0) continue;
            float a = _acoust[i];
            if (a <= 0f) continue;
            pw += a; wsum += a;
            float x = _px[i];
            cx += a * x; cx2 += a * x * x;
            if (a > ClickThresh) strong++;
        }

        float powerRaw = (float)(pw / Math.Max(1, count));
        float level = Math.Clamp(MathF.Sqrt(powerRaw / PowerRef), 0f, 1f);
        _hissSmooth += (level - _hissSmooth) * 0.30f;
        float centroid = wsum > 1e-6 ? (float)(cx / wsum) : 0f;
        float varx = wsum > 1e-6 ? (float)(cx2 / wsum - centroid * centroid) : 0f;
        float width = Math.Clamp(0.25f + MathF.Sqrt(MathF.Max(0f, varx)) * 1.5f, 0f, 1f);
        float pan = Math.Clamp(centroid, -1f, 1f);

        _audio?.SetHiss(_hissSmooth, _soundOn, _level, pan, width);

        // Clicks: a handful of transients for the strongest impacts (rate tracks strong-impact count).
        if (_soundOn && strong > 0)
        {
            int n = Math.Min(5, 1 + strong / 30);
            for (int k = 0; k < n; k++)
            {
                float amp = Math.Clamp(0.25f + _hissSmooth * 0.7f, 0f, 1f) * (0.7f + 0.3f * (float)_rng.NextDouble());
                float p = Math.Clamp(centroid + (float)(_rng.NextDouble() - 0.5) * 0.7f, -1f, 1f);
                float bright = 0.35f + 0.5f * (float)_rng.NextDouble();
                _audio.Click(amp, p, bright);
            }
        }

        if (_audioLogOn && (++_audioFrame % 3 == 0))
            File.AppendAllText(_audioLogPath!, $"f={_audioFrame} stage={_stage} cur={_typeCur} raw={powerRaw:0.00} level={_hissSmooth:0.000} pan={pan:0.00} width={width:0.00} strong={strong}\n");
    }

    private void BuildGrid(int count)
    {
        Array.Fill(_cellHead, -1);
        for (int i = 0; i < count; i++)
        {
            if (_active[i] == 0) continue;
            int cell = CellOf(_px[i], _py[i]);
            _cellNext[i] = _cellHead[cell];
            _cellHead[cell] = i;
        }
    }

    private int CellX(float x)
    {
        int c = (int)((x + 1f) / CellSize);
        return c < 0 ? 0 : (c >= GridCols ? GridCols - 1 : c);
    }

    private int CellY(float y)
    {
        int c = (int)((_gridTopY - y) / CellSize);
        return c < 0 ? 0 : (c >= GridRows ? GridRows - 1 : c);
    }

    private int CellOf(float x, float y) => CellY(y) * GridCols + CellX(x);

    private void ComputeForces(int count)
    {
        Parallel.For(0, count, i =>
        {
            if (_active[i] == 0) return;
            float xi = _px[i], yi = _py[i], vxi = _vx[i], vyi = _vy[i];
            float fx = 0f, fy = -Gravity;

            int cx = CellX(xi);
            int cy = CellY(yi);
            for (int oy = -1; oy <= 1; oy++)
            {
                int ny = cy + oy; if (ny < 0 || ny >= GridRows) continue;
                for (int ox = -1; ox <= 1; ox++)
                {
                    int nx = cx + ox; if (nx < 0 || nx >= GridCols) continue;
                    for (int j = _cellHead[ny * GridCols + nx]; j >= 0; j = _cellNext[j])
                    {
                        if (j == i) continue;
                        float dx = xi - _px[j], dy = yi - _py[j];
                        float d2 = dx * dx + dy * dy;
                        float sum = 2f * R;
                        if (d2 >= sum * sum || d2 < 1e-12f) continue;
                        float dist = MathF.Sqrt(d2);
                        float inv = 1f / dist;
                        float nxn = dx * inv, nyn = dy * inv;
                        float overlap = sum - dist;
                        float rvx = vxi - _vx[j], rvy = vyi - _vy[j];
                        float vn = rvx * nxn + rvy * nyn;
                        float fn = Kn * overlap - Cn * vn;
                        if (fn < 0f) fn = 0f;
                        fx += fn * nxn; fy += fn * nyn;
                        float vtx = rvx - vn * nxn, vty = rvy - vn * nyn;
                        float vtm = MathF.Sqrt(vtx * vtx + vty * vty);
                        if (vtm > 1e-6f)
                        {
                            float ft = MathF.Min(Mu * fn, Ct * vtm) / vtm;
                            fx -= ft * vtx; fy -= ft * vty;
                        }
                    }
                }
            }

            // Chamber-local vertical coordinate (chambers stack with period 2 in world y).
            float chOff = MathF.Round(yi * 0.5f) * 2f;
            float ly = yi - chOff;
            bool current = MathF.Abs(chOff) < 0.001f;
            bool above = chOff > 0.001f;
            int ctype = current ? _typeCur : (above ? -1 : _typeNext);

            // Chamber furniture by type.
            if (ctype == 0)
                CollidePins(xi, ly, vxi, vyi, ref fx, ref fy);
            else if (ctype == 1)
                CollideHourglass(xi, ly, vxi, vyi, ref fx, ref fy);
            else if (ctype == 2)
                CollideColoring(xi, ly, vxi, vyi, ref fx, ref fy);
            else if (ctype == 4)
            {
                float wf = current ? (1f - _gate) : 1f;   // wind + posts fade as the chamber drains
                CollideWind(xi, ly, vxi, vyi, wf, ref fx, ref fy);
            }
            else if (ctype == 5)
            {
                float wf = current ? (1f - _gate) : 1f;   // swirl fades as the chamber drains
                float rx = xi, ry = ly - VortexY;
                float rr = MathF.Sqrt(rx * rx + ry * ry) + 1e-3f;
                fx += (VortexSwirl * (-ry / rr) + VortexInward * (-rx / rr)) * wf;
                fy += (VortexSwirl * (rx / rr) + VortexInward * (-ry / rr)) * wf;
            }
            else if (ctype == 6)
            {
                float wf = current ? (1f - _gate) : 1f;   // plateau fades as the chamber drains
                CollideAvalanche(xi, ly, vxi, vyi, wf, ref fx, ref fy);
            }

            // Outer walls (world-invariant in x).
            if (xi > _wall - R) { float ov = xi - (_wall - R); fx += -Kn * ov - Cn * vxi; fy -= Mu * Kn * ov * MathF.Sign(vyi); }
            if (xi < -_wall + R) { float ov = (-_wall + R) - xi; fx += Kn * ov - Cn * vxi; fy -= Mu * Kn * ov * MathF.Sign(vyi); }

            // Floor drain: current & below chambers have a floor; chambers above are open so
            // any stragglers simply fall back down into the current chamber.
            if (!above)
            {
                float ap = current ? _gate * GateHalf : 0f;
                float slope = current ? _gate * FunnelSlope : 0f;
                float axf = MathF.Abs(xi);
                if (axf >= ap)
                {
                    float surf = FloorY + slope * (axf - ap);
                    if (ly < surf + R)
                    {
                        float nlen = MathF.Sqrt(slope * slope + 1f);
                        float nX = -MathF.Sign(xi) * slope / nlen;
                        float nY = 1f / nlen;
                        float ov = (surf + R) - ly;
                        float vn = vxi * nX + vyi * nY;
                        float fn = Kn * ov - Cn * vn;
                        if (fn < 0f) fn = 0f;
                        fx += fn * nX; fy += fn * nY;
                        float vtx = vxi - vn * nX, vty = vyi - vn * nY;
                        float vtm = MathF.Sqrt(vtx * vtx + vty * vty);
                        if (vtm > 1e-6f)
                        {
                            float ft = MathF.Min(Mu * fn, Ct * vtm) / vtm;
                            fx -= ft * vtx; fy -= ft * vty;
                        }
                    }
                }
            }

            // Collection-slot dividers (Pins chambers only; retract as the gate opens).
            if (ctype == 0)
            {
                float divScale = current ? (1f - _gate) : 1f;
                if (divScale > 0.001f && ly < DivTopY)
                {
                    float dvx = DivOff + MathF.Round((xi - DivOff) / BinW) * BinW;
                    float dd = xi - dvx;
                    float adx = MathF.Abs(dd);
                    if (adx < R + DivHalf)
                    {
                        float s = dd >= 0f ? 1f : -1f;
                        float ov = (R + DivHalf) - adx;
                        fx += (s * Kn * ov - Cn * vxi) * divScale;
                        fy -= MathF.Min(Mu * Kn * ov, Ct * MathF.Abs(vyi)) * MathF.Sign(vyi) * divScale;
                    }
                }
            }

            _ax[i] = fx; _ay[i] = fy;
        });
    }

    private void CollidePins(float xi, float yi, float vxi, float vyi, ref float fx, ref float fy)
    {
        int r0 = (int)MathF.Round((PinTopY - yi) / RowDy);
        for (int rr = r0 - 1; rr <= r0 + 1; rr++)
        {
            if (rr < 0 || rr >= Rows) continue;
            float pinY = PinTopY - rr * RowDy;
            float off = (rr & 1) != 0 ? PinStep : 0f;
            float step2 = 2f * PinStep;
            int c0 = (int)MathF.Round((xi - off) / step2);
            for (int cc = c0 - 1; cc <= c0 + 1; cc++)
            {
                float pinX = cc * step2 + off;
                float dx = xi - pinX, dy = yi - pinY;
                float sd = ShapeSdf(dx, dy, _pinShape, PinR);
                if (sd >= R) continue;
                // Outward normal via SDF gradient (finite difference).
                const float e = 0.0015f;
                float gx = ShapeSdf(dx + e, dy, _pinShape, PinR) - ShapeSdf(dx - e, dy, _pinShape, PinR);
                float gy = ShapeSdf(dx, dy + e, _pinShape, PinR) - ShapeSdf(dx, dy - e, _pinShape, PinR);
                float gl = MathF.Sqrt(gx * gx + gy * gy);
                if (gl < 1e-6f) continue;
                float nxn = gx / gl, nyn = gy / gl;
                float overlap = R - sd;
                float vn = vxi * nxn + vyi * nyn;
                float fn = Kn * overlap - Cn * vn;
                if (fn < 0f) fn = 0f;
                fx += fn * nxn; fy += fn * nyn;
                float vtx = vxi - vn * nxn, vty = vyi - vn * nyn;
                float vtm = MathF.Sqrt(vtx * vtx + vty * vty);
                if (vtm > 1e-6f)
                {
                    float ft = MathF.Min(Mu * fn, Ct * vtm) / vtm;
                    fx -= ft * vtx; fy -= ft * vty;
                }
            }
        }
    }

    private void CollideHourglass(float xi, float ly, float vxi, float vyi, ref float fx, ref float fy)
    {
        // A shelf with a central hole at ly = NeckY: sand piles on the shelf and meters through
        // the hole into the lower bulb (Beverloo flow). The shelf is a gentle funnel (well below
        // the fling threshold) so it drains fully; the lower bulb is the normal full-width chamber.
        float axf = MathF.Abs(xi);
        if (axf <= NeckHalf) return;                 // over the hole: fall straight through
        float shelfY = NeckY + ShelfSlope * (axf - NeckHalf);
        if (ly >= shelfY + R) return;                // above the shelf surface: no contact yet
        if (ly < shelfY - 0.12f) return;             // well below the shelf: that's lower-bulb sand
        float ov = (shelfY + R) - ly;
        float nlen = MathF.Sqrt(ShelfSlope * ShelfSlope + 1f);
        float nX = -MathF.Sign(xi) * ShelfSlope / nlen;
        float nY = 1f / nlen;
        float vn = vxi * nX + vyi * nY;
        float fn = Kn * ov - Cn * vn;
        if (fn < 0f) fn = 0f;
        fx += fn * nX; fy += fn * nY;
        float vtx = vxi - vn * nX, vty = vyi - vn * nY;
        float vtm = MathF.Sqrt(vtx * vtx + vty * vty);
        if (vtm > 1e-6f) { float ft = MathF.Min(Mu * fn, Ct * vtm) / vtm; fx -= ft * vtx; fy -= ft * vty; }
    }

    private void CollideColoring(float xi, float ly, float vxi, float vyi, ref float fx, ref float fy)
    {
        // A single large disc that splits the incoming stream left/right (one Bernoulli trial),
        // so grains fall to a side and get painted there. Reuses the soft-sphere circle contact.
        float dx = xi, dy = ly - ColorSplitY;
        float d2 = dx * dx + dy * dy;
        float rr = R + ColorSplitR;
        if (d2 >= rr * rr || d2 < 1e-12f) return;
        float dist = MathF.Sqrt(d2);
        float inv = 1f / dist;
        float nxn = dx * inv, nyn = dy * inv;
        float overlap = rr - dist;
        float vn = vxi * nxn + vyi * nyn;
        float fn = Kn * overlap - Cn * vn;
        if (fn < 0f) fn = 0f;
        fx += fn * nxn; fy += fn * nyn;
        float vtx = vxi - vn * nxn, vty = vyi - vn * nyn;
        float vtm = MathF.Sqrt(vtx * vtx + vty * vty);
        if (vtm > 1e-6f) { float ft = MathF.Min(Mu * fn, Ct * vtm) / vtm; fx -= ft * vtx; fy -= ft * vty; }
    }

    // Per-grain chamber state: colouring writes a persistent tag; bleaching clears it.
    private void ApplyChamberState(int count)
    {
        Parallel.For(0, count, i =>
        {
            if (_active[i] == 0) return;
            float chOff = MathF.Round(_py[i] * 0.5f) * 2f;
            float ly = _py[i] - chOff;
            bool current = MathF.Abs(chOff) < 0.001f;
            bool above = chOff > 0.001f;
            int ctype = current ? _typeCur : (above ? -1 : _typeNext);
            if (ctype == 2)
            {
                // Paint once, by the side the grain fell to, when it drops past the paint line.
                if (ly < ColorPaintY && _colorTag[i] == 0)
                    _colorTag[i] = (byte)(_px[i] < 0f ? 1 : 2);
            }
            else if (ctype == 3)
            {
                // Wash: colour returns to sand.
                if (ly < BleachY) _colorTag[i] = 0;
            }
        });
    }

    // Wind chamber: a steady breeze plus obstacle posts. Sand blows against the posts into drifts;
    // both wind and posts fade (wf -> 0) as the chamber drains, so the drifts collapse and fall.
    private void CollideWind(float xi, float ly, float vxi, float vyi, float wf, ref float fx, ref float fy)
    {
        fx += WindForce * wf;
        for (int p = 0; p < WindPostX.Length; p++)
        {
            float dxp = xi - WindPostX[p], dyp = ly - WindPostYc;
            float sd = BoxSdf(dxp, dyp, WindPostHW, WindPostHH);
            if (sd >= R) continue;
            const float e = 0.0015f;
            float gx = BoxSdf(dxp + e, dyp, WindPostHW, WindPostHH) - BoxSdf(dxp - e, dyp, WindPostHW, WindPostHH);
            float gy = BoxSdf(dxp, dyp + e, WindPostHW, WindPostHH) - BoxSdf(dxp, dyp - e, WindPostHW, WindPostHH);
            float gl = MathF.Sqrt(gx * gx + gy * gy);
            if (gl < 1e-6f) continue;
            float nxn = gx / gl, nyn = gy / gl;
            float overlap = R - sd;
            float vn = vxi * nxn + vyi * nyn;
            float fn = (Kn * overlap - Cn * vn) * wf;
            if (fn < 0f) fn = 0f;
            fx += fn * nxn; fy += fn * nyn;
            float vtx = vxi - vn * nxn, vty = vyi - vn * nyn;
            float vtm = MathF.Sqrt(vtx * vtx + vty * vty);
            if (vtm > 1e-6f) { float ft = MathF.Min(Mu * fn, Ct * vtm) / vtm; fx -= ft * vtx; fy -= ft * vty; }
        }
    }

    private void CollideAvalanche(float xi, float ly, float vxi, float vyi, float wf, ref float fx, ref float fy)
    {
        // A central plateau: sand piles on its flat top and cascades off the edges at the angle
        // of repose. The plateau fades (wf -> 0) as the chamber drains so the pile collapses.
        float sd = BoxSdf(xi, ly - MesaCY, MesaHW, MesaHH);
        if (sd >= R) return;
        const float e = 0.0015f;
        float gx = BoxSdf(xi + e, ly - MesaCY, MesaHW, MesaHH) - BoxSdf(xi - e, ly - MesaCY, MesaHW, MesaHH);
        float gy = BoxSdf(xi, ly - MesaCY + e, MesaHW, MesaHH) - BoxSdf(xi, ly - MesaCY - e, MesaHW, MesaHH);
        float gl = MathF.Sqrt(gx * gx + gy * gy);
        if (gl < 1e-6f) return;
        float nxn = gx / gl, nyn = gy / gl;
        float overlap = R - sd;
        float vn = vxi * nxn + vyi * nyn;
        float fn = (Kn * overlap - Cn * vn) * wf;
        if (fn < 0f) fn = 0f;
        fx += fn * nxn; fy += fn * nyn;
        float vtx = vxi - vn * nxn, vty = vyi - vn * nyn;
        float vtm = MathF.Sqrt(vtx * vtx + vty * vty);
        if (vtm > 1e-6f) { float ft = MathF.Min(Mu * fn, Ct * vtm) / vtm; fx -= ft * vtx; fy -= ft * vty; }
    }

    private static float BoxSdf(float px, float py, float hx, float hy)
    {
        float dx = MathF.Abs(px) - hx, dy = MathF.Abs(py) - hy;
        float ox = MathF.Max(dx, 0f), oy = MathF.Max(dy, 0f);
        return MathF.Sqrt(ox * ox + oy * oy) + MathF.Min(MathF.Max(dx, dy), 0f);
    }

    private static float ShapeSdf(float dx, float dy, int shape, float r)
    {
        if (shape == 1) { float a = MathF.Atan2(dy, dx); float rr = r * (0.55f + 0.45f * MathF.Abs(MathF.Cos(2.5f * a))); return MathF.Sqrt(dx * dx + dy * dy) - rr; }
        if (shape == 2) { float qx = MathF.Abs(dx), qy = MathF.Abs(dy); return MathF.Max(qx, qy) - r; }
        return MathF.Sqrt(dx * dx + dy * dy) - r;
    }

    private float MeanKineticEnergy()
    {
        double sum = 0; int n = 0;
        for (int i = 0; i < _released; i++)
        {
            if (_active[i] == 0) continue;
            sum += _vx[i] * _vx[i] + _vy[i] * _vy[i];
            n++;
        }
        return n > 0 ? (float)(sum / n) : 0f;
    }

    private float FractionBelow(float y)
    {
        int below = 0, tot = 0;
        for (int i = 0; i < _released; i++)
        {
            if (_active[i] == 0) continue;
            tot++;
            if (_py[i] < y) below++;
        }
        return tot > 0 ? (float)below / tot : 0f;
    }

    private string ColoredCount()
    {
        int blue = 0, red = 0;
        for (int i = 0; i < _released; i++)
        {
            if (_active[i] == 0) continue;
            if (_colorTag[i] == 1) blue++;
            else if (_colorTag[i] == 2) red++;
        }
        return $"{blue}b/{red}r";
    }

    private int NextChamberType()
    {
        // Weighted grammar: mostly plain chambers; occasionally set up colour, and always
        // pay it off with a bleach within a few chambers. Avoid immediate repeats.
        double r = _rng.NextDouble();
        int pick;
        if (_colored == 0)
        {
            pick = r < 0.25 ? 2 : RandomPlain();                        // 25% start colour
        }
        else
        {
            _sinceColor++;
            // Always show the colour for at least one chamber; force a bleach after a few.
            pick = (_sinceColor >= 3 || (_sinceColor >= 2 && r < 0.4)) ? 3 : RandomPlain();
        }
        int guard = 0;
        while (pick != 2 && pick != 3 && pick == _typeCur && guard++ < 5)
            pick = RandomPlain();
        if (pick == 2) { _colored = 1; _sinceColor = 0; }
        else if (pick == 3) { _colored = 0; _sinceColor = 0; }
        return pick;
    }

    private int RandomPlain() => PlainTypes[_rng.Next(PlainTypes.Length)];

    private string SlotHistogram()
    {
        int[] h = new int[17];
        for (int i = 0; i < _released; i++)
        {
            if (_active[i] == 0) continue;
            if (_vx[i] * _vx[i] + _vy[i] * _vy[i] > 0.02f) continue;   // settled only
            if (_py[i] > 0.2f) continue;                                // in the slots
            int k = (int)MathF.Round(_px[i] / BinW) + 8;
            if (k >= 0 && k < 17) h[k]++;
        }
        return string.Join(",", h);
    }

    private float PileTop()
    {
        float top = FloorY;
        for (int i = 0; i < _released; i++)
            if (_active[i] != 0 && _py[i] > top && _py[i] < 0.6f) top = _py[i];
        return top;
    }

    private void UploadGrains()
    {
        for (int i = 0; i < MaxGrains; i++)
        {
            int o = i * 4;
            _gpu[o] = _px[i];
            _gpu[o + 1] = _py[i] - _camY;
            _gpu[o + 2] = _shade[i];
            _gpu[o + 3] = _active[i] == 0 ? 0f : (1f + _colorTag[i]);
        }
        MappedSubresource mapped = default;
        SilkMarshal.ThrowHResult(_context.Map((ID3D11Resource*)_grainBuf.Handle, 0, Map.WriteDiscard, 0, ref mapped));
        fixed (float* src = _gpu) Unsafe.CopyBlock(mapped.PData, src, (uint)(MaxGrains * 16));
        _context.Unmap((ID3D11Resource*)_grainBuf.Handle, 0);
    }

    private void UpdateConstants(GpuContext ctx, float t)
    {
        var sp = new ReposeParams
        {
            Res = new Vector2(ctx.Width, ctx.Height),
            PinFade = _pinsOn ? _pinFade : 0f,
            PinShape = (uint)_pinShape,
            PinTopY = PinTopY,
            RowDy = RowDy,
            StepX = PinStep,
            PinRows = Rows,
            WallX = _wall,
            FloorY = FloorY,
            GrainRadius = R,
            ColorMode = (uint)_colorMode,
            Exposure = _exposure,
            BloomStrength = 0.7f,
            BloomThreshold = 0.6f,
            Time = t,
            CamY = _camY,
            Gate = _gate,
            GateHalfW = GateHalf,
            TypeCur = (uint)_typeCur,
            TypeNext = (uint)_typeNext,
            Pad0 = 0f,
            Pad1 = 0f,
            Pad2 = 0f,
        };
        MappedSubresource mapped = default;
        SilkMarshal.ThrowHResult(_context.Map((ID3D11Resource*)_cb.Handle, 0, Map.WriteDiscard, 0, ref mapped));
        *(ReposeParams*)mapped.PData = sp;
        _context.Unmap((ID3D11Resource*)_cb.Handle, 0);
    }

    private void SetViewport(int w, int h)
    {
        var vp = new Viewport(0, 0, w, h, 0, 1);
        _context.RSSetViewports(1, &vp);
    }

    private void Bloom()
    {
        SetViewport(_bloomWidth, _bloomHeight);
        ID3D11SamplerState* samp = _clampSampler.Handle;
        _context.PSSetSamplers(0, 1, &samp);
        _context.VSSetShader(_fullscreenVs, (ID3D11ClassInstance**)null, 0);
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
        _context.VSSetShader(_fullscreenVs, (ID3D11ClassInstance**)null, 0);
        _context.PSSetShader(_tonemapPs, (ID3D11ClassInstance**)null, 0);
        ID3D11SamplerState* samp = _clampSampler.Handle;
        _context.PSSetSamplers(0, 1, &samp);
        var srvs = stackalloc ID3D11ShaderResourceView*[2] { _screenSrv.Handle, _bloomSrvA.Handle };
        _context.PSSetShaderResources(0, 2, srvs);
        _context.Draw(3, 0);
        var nullSrvs = stackalloc ID3D11ShaderResourceView*[2] { null, null };
        _context.PSSetShaderResources(0, 2, nullSrvs);
    }

    public void PointerDown(float x, float y, int width, int height) => SetAperture(x, width, height);
    public void PointerDrag(float x, float y, int width, int height) => SetAperture(x, width, height);
    public void PointerUp() => _pointerActive = false;

    private void SetAperture(float x, int width, int height)
    {
        if (_twin) return;
        float sx = x / Math.Max(1, width);
        float aspect = (float)width / Math.Max(1, height);
        float bx = (sx * 2f - 1f) * (aspect >= 1f ? aspect : 1f);
        _aperture = Math.Clamp(bx, -0.7f, 0.7f);
        _pointerActive = true;
    }

    public void Dispose()
    {
        _audio?.Dispose();
        try { _wavWriter?.Dispose(); } catch { }
        _wavWriter = null;
        DisposeTarget(ref _bloomTexB, ref _bloomRtvB, ref _bloomSrvB);
        DisposeTarget(ref _bloomTexA, ref _bloomRtvA, ref _bloomSrvA);
        DisposeTarget(ref _screenTex, ref _screenRtv, ref _screenSrv);
        _alphaBlend.Dispose(); _noCull.Dispose(); _clampSampler.Dispose();
        _grainSrv.Dispose(); _grainBuf.Dispose(); _cb.Dispose();
        _tonemapPs.Dispose(); _blurVPs.Dispose(); _blurHPs.Dispose(); _brightPs.Dispose();
        _backgroundPs.Dispose(); _grainPs.Dispose(); _grainVs.Dispose(); _fullscreenVs.Dispose();
    }

    private const string ShaderSource = """
        cbuffer CB : register(b0)
        {
            float2 Res;
            float PinFade;
            uint PinShape;
            float PinTopY;
            float RowDy;
            float StepX;
            uint PinRows;
            float WallX;
            float FloorY;
            float GrainRadius;
            uint ColorMode;
            float Exposure;
            float BloomStrength;
            float BloomThreshold;
            float Time;
            float CamY;
            float Gate;
            float GateHalfW;
            uint TypeCur;
            uint TypeNext;
            float Pad0;
            float Pad1;
            float Pad2;
        };

        Buffer<float4> Grains : register(t3);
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

        float2 boardToClip(float2 b)
        {
            float aspect = Res.x / max(Res.y, 1.0);
            if (aspect >= 1.0) return float2(b.x / aspect, b.y);
            return float2(b.x, b.y * aspect);
        }
        float2 clipToBoard(float2 uv)
        {
            float aspect = Res.x / max(Res.y, 1.0);
            float2 ndc = float2(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0);
            if (aspect >= 1.0) return float2(ndc.x * aspect, ndc.y);
            return float2(ndc.x, ndc.y / aspect);
        }

        static const float2 QUAD[6] =
        {
            float2(-1,-1), float2(1,-1), float2(1,1),
            float2(-1,-1), float2(1,1), float2(-1,1)
        };
        struct GOut { float4 pos : SV_Position; float2 local : TEXCOORD0; float shade : TEXCOORD1; float tag : TEXCOORD2; };
        GOut GrainVS(uint vid : SV_VertexID)
        {
            uint gi = vid / 6;
            uint k = vid % 6;
            float4 g = Grains[gi];
            float2 corner = QUAD[k];
            float size = g.w > 0.5 ? GrainRadius : 0.0;
            GOut o;
            o.pos = float4(boardToClip(g.xy + corner * size), 0, 1);
            o.local = corner;
            o.shade = g.z;
            o.tag = g.w - 1.0;
            return o;
        }

        float3 sandColor(uint mode, float shade)
        {
            if (mode == 1) return lerp(float3(0.30, 0.34, 0.42), float3(0.72, 0.80, 0.92), shade);
            if (mode == 2) return lerp(float3(0.50, 0.16, 0.05), float3(1.05, 0.72, 0.32), shade);
            return lerp(float3(0.50, 0.38, 0.20), float3(1.0, 0.86, 0.58), shade);
        }
        float3 grainColor(float tag, uint mode, float shade)
        {
            if (tag > 1.5) return lerp(float3(0.55, 0.09, 0.06), float3(1.15, 0.34, 0.24), shade);  // red
            if (tag > 0.5) return lerp(float3(0.06, 0.13, 0.55), float3(0.30, 0.52, 1.15), shade);  // blue
            return sandColor(mode, shade);
        }
        float4 GrainPS(GOut i) : SV_Target
        {
            float d = length(i.local);
            float a = smoothstep(1.0, 0.5, d);
            if (a <= 0.002) discard;
            float3 col = grainColor(i.tag, ColorMode, i.shade) * (0.5 + 0.9 * i.shade);
            return float4(col * a, a);
        }

        float shapeSDF(float2 d, uint shape, float r)
        {
            if (shape == 1) { float ang = atan2(d.y, d.x); float rr = r * (0.55 + 0.45 * abs(cos(2.5 * ang))); return length(d) - rr; }
            if (shape == 2) { float2 q = abs(d); return max(q.x, q.y) - r; }
            return length(d) - r;
        }
        float boxSDF(float2 p, float2 h) { float2 d = abs(p) - h; return length(max(d, 0.0)) + min(max(d.x, d.y), 0.0); }

        float4 BackgroundPS(FSOut i) : SV_Target
        {
            float2 b = clipToBoard(i.uv);
            if (abs(b.x) > 1.0 || abs(b.y) > 1.0) return float4(0.008, 0.008, 0.012, 1.0);

            // Chambers tile with period 2 in world y; the camera scrolls through them.
            float worldY = b.y + CamY;
            float chCenter = 2.0 * round(worldY * 0.5);
            float ly = worldY - chCenter;
            bool draining = abs(chCenter) < 0.001;   // the current chamber (world-centred at 0)
            uint type = (abs(chCenter) < 0.001) ? TypeCur : (chCenter < 0.0 ? TypeNext : TypeCur);

            float3 col = lerp(float3(0.055, 0.055, 0.075), float3(0.015, 0.015, 0.025), saturate((ly + 1.0) * 0.5));

            float wd = abs(abs(b.x) - WallX);
            if (ly > FloorY) col = lerp(col, float3(0.16, 0.15, 0.13), smoothstep(0.008, 0.0, wd) * 0.6);

            // Pins chamber furniture.
            if (type == 0)
            {
                float pinR = 0.018;
                float ry = (PinTopY - ly) / RowDy;
                int r = (int)round(ry);
                if (PinFade > 0.001 && r >= 0 && r < (int)PinRows)
                {
                    float pinY = PinTopY - r * RowDy;
                    float off = (r & 1) ? StepX : 0.0;
                    float step2 = 2.0 * StepX;
                    float cf = round((b.x - off) / step2);
                    float pinX = cf * step2 + off;
                    float2 d = float2(b.x - pinX, ly - pinY);
                    float sd = shapeSDF(d, PinShape, pinR);
                    float m = smoothstep(0.004, -0.002, sd) * PinFade;
                    col = lerp(col, float3(0.34, 0.32, 0.30), m);
                    col += float3(0.25, 0.25, 0.28) * smoothstep(0.005, 0.0, abs(sd)) * PinFade * 0.35;
                }
            }
            // Hourglass chamber furniture (a shelf with a central hole above centre).
            else if (type == 1)
            {
                float axf2 = abs(b.x);
                if (axf2 > 0.11)
                {
                    float shelfY = 0.30 + 0.40 * (axf2 - 0.11);
                    float edge = abs(ly - shelfY);
                    col = lerp(col, float3(0.30, 0.30, 0.34), smoothstep(0.009, 0.0, edge) * 0.55);
                    col += float3(0.22, 0.22, 0.26) * smoothstep(0.005, 0.0, edge) * 0.25;
                }
            }
            // Coloring chamber: a splitter disc + faint paint zones (blue left, red right).
            else if (type == 2)
            {
                float2 sd2 = float2(b.x, ly - 0.5);
                float sd = length(sd2) - 0.16;
                col = lerp(col, float3(0.30, 0.30, 0.34), smoothstep(0.006, -0.004, sd) * 0.7);
                col += float3(0.22, 0.22, 0.26) * smoothstep(0.005, 0.0, abs(sd)) * 0.25;
                if (ly < 0.15 && ly > FloorY)
                {
                    float3 zone = b.x < 0.0 ? float3(0.10, 0.16, 0.45) : float3(0.45, 0.12, 0.12);
                    col = lerp(col, zone, 0.10);
                }
            }
            // Bleacher chamber: a bright wash line that returns colour to sand.
            else if (type == 3)
            {
                col = lerp(col, float3(0.55, 0.55, 0.60), smoothstep(0.02, 0.0, abs(ly - 0.5)) * 0.4);
            }
            // Wind chamber: obstacle posts that fade as the chamber drains.
            else if (type == 4)
            {
                float wfade = draining ? (1.0 - Gate) : 1.0;
                float px3[3] = { -0.45, 0.0, 0.45 };
                [unroll] for (int wp = 0; wp < 3; wp++)
                {
                    float sd = boxSDF(float2(b.x - px3[wp], ly + 0.5), float2(0.035, 0.42));
                    col = lerp(col, float3(0.27, 0.26, 0.30), smoothstep(0.006, -0.004, sd) * 0.75 * wfade);
                    col += float3(0.20, 0.20, 0.24) * smoothstep(0.004, 0.0, abs(sd)) * wfade * 0.3;
                }
            }
            // Vortex chamber: faint concentric rings + a dark central sink.
            else if (type == 5)
            {
                float rr = length(float2(b.x, ly + 0.35));
                float rings = sin(rr * 42.0) * 0.5 + 0.5;
                col += float3(0.06, 0.06, 0.10) * rings * saturate(1.0 - rr) * 0.35;
                col = lerp(col, float3(0.03, 0.03, 0.06), smoothstep(0.13, 0.0, rr) * 0.6);
            }
            // Avalanche chamber: a central plateau that fades as the chamber drains.
            else if (type == 6)
            {
                float wfade = draining ? (1.0 - Gate) : 1.0;
                float sd = boxSDF(float2(b.x, ly + 0.60), float2(0.38, 0.32));
                col = lerp(col, float3(0.24, 0.23, 0.27), smoothstep(0.006, -0.004, sd) * 0.75 * wfade);
                col += float3(0.18, 0.18, 0.22) * smoothstep(0.004, 0.0, abs(sd)) * wfade * 0.3;
            }

            // Floor: a hopper funnel that guides sand to the central drain while emptying.
            float ap = draining ? Gate * GateHalfW : 0.0;
            float slope = draining ? Gate * 1.2 : 0.0;
            float axf = abs(b.x);
            if (axf >= ap)
            {
                float surf = FloorY + slope * (axf - ap);
                col = lerp(col, float3(0.12, 0.11, 0.10), smoothstep(0.006, 0.0, abs(ly - surf)) * 0.6);
            }

            // Collection-slot dividers (Pins chambers only; retract as the gate opens).
            float divS = draining ? (1.0 - Gate) : 1.0;
            if (type == 0 && divS > 0.001 && ly < 0.19 && ly > FloorY)
            {
                float dvx = 0.055 + round((b.x - 0.055) / 0.11) * 0.11;
                float dl = smoothstep(0.007, 0.003, abs(b.x - dvx));
                col = lerp(col, float3(0.13, 0.12, 0.11), dl * 0.7 * divS);
            }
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
