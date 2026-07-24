using System.Numerics;
using System.Runtime.CompilerServices;
using Kallista.Canvas;
using Kallista.Gpu;
using Silk.NET.Core.Native;
using Silk.NET.Direct3D11;
using Silk.NET.DXGI;

namespace Kallista.Exhibits.GpuQuincunx;

/// <summary>
/// Quincunx — a Galton board. Sand pours from the top and falls through a quincunx lattice
/// of pins; at each row every grain makes one left/right coin-flip, so its final column is a
/// sum of independent ±1 steps. From that simple binary premise a bell curve accumulates at
/// the floor — the Central Limit Theorem, built one grain at a time. When the pile is complete
/// it rises and pours again (the pins fade out and back), and the choice of board reshapes the
/// law: a fair board gives a Gaussian, a biased one skews it, twin apertures split it, and
/// reflecting walls fold it back on itself. Chance becoming law.
/// </summary>
public sealed unsafe class GpuQuincunxSketch : IGpuSketch, IConfigurableSketch, IPointerSketch
{
    private const int MaxGrains = 3200;
    private const int Rows = 16;
    private const int Bins = Rows + 1;         // 17 possible final columns
    private const float StepX = 0.05f;         // half-step per row
    private const float BinSpacing = 2f * StepX;
    private const float PinTopY = 0.82f;
    private const float RowDy = 0.044f;
    private const float FloorY = -0.92f;
    private const float SourceY = 0.95f;
    private const float SettleSpacing = 0.010f;
    private const int PerRow = 8;              // settled grains across a bin's width
    private const float GrainRadius = 0.006f;

    public string Title => "Kallista · Quincunx";

    private static readonly string[] BoardNames = { "Bell", "Skew", "Twin", "Walls" };
    private static readonly string[] ColorNames = { "Sand", "Slate", "Ember" };

    // ---- Simulation state (CPU) ----
    private readonly float[] _x = new float[MaxGrains];
    private readonly float[] _y = new float[MaxGrains];
    private readonly float[] _vy = new float[MaxGrains];
    private readonly float[] _tx = new float[MaxGrains];   // horizontal target (the ideal binomial position)
    private readonly float[] _shade = new float[MaxGrains];
    private readonly byte[] _state = new byte[MaxGrains];  // 0 dormant, 1 falling, 2 settled
    private readonly int[] _rowNext = new int[MaxGrains];  // next pin row to cross
    private readonly int[] _count = new int[Bins];
    private readonly float[] _gpu = new float[MaxGrains * 4];

    private int _released;
    private int _settled;
    private int _phase;          // 0 pouring, 1 resting, 2 panning
    private float _restT;
    private float _panT;
    private float _pinFade = 1f;

    // Board parameters
    private int _boardMode;
    private int _colorMode;
    private float _p = 0.5f;      // probability of stepping right
    private float _wallX = 9f;    // reflecting wall |x| (>=1.5 = none)
    private bool _twin;
    private float _apA;
    private float _apB;
    private int _pinShape;        // 0 circle, 1 star, 2 square
    private bool _needRestart = true;

    private float _aperture;      // live pour x (steerable by the pointer)
    private bool _pointerActive;

    private string? _diagPath;
    private long _diagFrame;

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
    private int _bloomWidth;
    private int _bloomHeight;
    private int _texWidth;
    private int _texHeight;

    public IReadOnlyList<SketchOption> Options => new[]
    {
        new SketchOption { Name = "Board", Choices = BoardNames, DefaultIndex = 0, OnSelected = SetBoard },
        new SketchOption { Name = "Color", Choices = ColorNames, DefaultIndex = 0, OnSelected = i => _colorMode = i },
    };

    public IReadOnlyList<SketchSlider> Sliders => new[]
    {
        new SketchSlider { Name = "Exposure", Min = 0.4, Max = 3, Default = 1.2, Format = "0.00", OnChanged = v => _exposure = (float)v },
    };

    private float _exposure = 1.2f;

    private void SetBoard(int i)
    {
        _boardMode = i;
        switch (i)
        {
            case 0: _p = 0.5f; _wallX = 9f; _twin = false; _apA = 0f; _apB = 0f; _pinShape = 0; break;   // Bell
            case 1: _p = 0.63f; _wallX = 9f; _twin = false; _apA = 0f; _apB = 0f; _pinShape = 0; break;  // Skew
            case 2: _p = 0.5f; _wallX = 9f; _twin = true; _apA = -0.4f; _apB = 0.4f; _pinShape = 2; break; // Twin
            case 3: _p = 0.5f; _wallX = 0.45f; _twin = false; _apA = 0f; _apB = 0f; _pinShape = 1; break; // Walls
        }
        _needRestart = true;
    }

    private void Restart()
    {
        Array.Clear(_state);
        Array.Clear(_count);
        _released = 0;
        _settled = 0;
        _phase = 0;
        _restT = 0;
        _panT = 0;
        _aperture = _apA;
    }

    private struct QuincunxParams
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
        _diagPath = Environment.GetEnvironmentVariable("KALLISTA_QX_LOG");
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
            ByteWidth = (uint)((sizeof(QuincunxParams) + 15) & ~15),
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

        // Premultiplied-alpha "over" blending for soft grains.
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

        // No back-face culling -- the grain quads and fullscreen triangles use mixed windings.
        var rd = new RasterizerDesc
        {
            FillMode = FillMode.Solid,
            CullMode = CullMode.None,
            FrontCounterClockwise = 0,
            DepthClipEnable = 1,
        };
        SilkMarshal.ThrowHResult(_device.CreateRasterizerState(&rd, _noCull.GetAddressOf()));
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
            File.AppendAllText(_diagPath, $"f={_diagFrame} dt={frame.DeltaSeconds:0.0000} phase={_phase} rel={_released} set={_settled} counts=[{string.Join(",", _count)}]\n");

        ID3D11Buffer* cb = _cb.Handle;
        _context.VSSetConstantBuffers(0, 1, &cb);
        _context.PSSetConstantBuffers(0, 1, &cb);
        _context.IASetInputLayout((ID3D11InputLayout*)null);
        _context.IASetPrimitiveTopology(D3DPrimitiveTopology.D3DPrimitiveTopologyTrianglelist);
        _context.RSSetState(_noCull);

        // Background + pins (opaque).
        SetViewport(_texWidth, _texHeight);
        _context.OMSetBlendState((ID3D11BlendState*)null, (float*)null, 0xffffffff);
        ID3D11RenderTargetView* screen = _screenRtv.Handle;
        _context.OMSetRenderTargets(1, &screen, (ID3D11DepthStencilView*)null);
        _context.VSSetShader(_fullscreenVs, (ID3D11ClassInstance**)null, 0);
        _context.PSSetShader(_backgroundPs, (ID3D11ClassInstance**)null, 0);
        _context.Draw(3, 0);

        // Grains (premultiplied alpha), one quad per grain expanded in the vertex shader.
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

    // ---- Simulation ----
    private void Simulate(float dt)
    {
        // Pour phase: activate a stream of grains from the aperture(s).
        if (_phase == 0 && _released < MaxGrains)
        {
            int batch = Math.Min(14, MaxGrains - _released);
            for (int n = 0; n < batch; n++)
            {
                int idx = _released++;
                float ap = _twin ? (idx % 2 == 0 ? _apA : _apB) : _aperture;
                _x[idx] = ap + ((float)_rng.NextDouble() - 0.5f) * 0.02f;
                _y[idx] = SourceY;
                _vy[idx] = 0.25f;
                _tx[idx] = ap;
                _rowNext[idx] = 0;
                _shade[idx] = 0.35f + (float)_rng.NextDouble() * 0.65f;
                _state[idx] = 1;
            }
        }

        if (_phase == 0)
        {
            for (int i = 0; i < _released; i++)
            {
                if (_state[i] != 1) continue;
                _vy[i] = Math.Min(_vy[i] + 0.9f * dt, 1.3f);
                _y[i] -= _vy[i] * dt;

                // Cross any pin rows we passed this frame -> a left/right coin-flip each.
                while (_rowNext[i] < Rows && _y[i] <= PinTopY - _rowNext[i] * RowDy)
                {
                    float dir = _rng.NextDouble() < _p ? 1f : -1f;
                    _tx[i] += dir * StepX;
                    if (_wallX < 1.5f)
                    {
                        if (_tx[i] > _wallX) _tx[i] = 2f * _wallX - _tx[i];
                        else if (_tx[i] < -_wallX) _tx[i] = -2f * _wallX - _tx[i];
                    }
                    _rowNext[i]++;
                }

                // Glide horizontally toward the target (flowing around the pins).
                _x[i] += (_tx[i] - _x[i]) * Math.Min(1f, 14f * dt);

                // Below the last row: settle onto the pile in this grain's bin.
                if (_rowNext[i] >= Rows)
                {
                    int k = (int)MathF.Round(_tx[i] / BinSpacing);
                    int bi = Math.Clamp(k + (Bins - 1) / 2, 0, Bins - 1);
                    int j = _count[bi];
                    int row = j / PerRow;
                    int col = j % PerRow;
                    float slotY = FloorY + (row + 0.5f) * SettleSpacing;
                    if (_y[i] <= slotY)
                    {
                        float binLeft = (bi - (Bins - 1) / 2) * BinSpacing - BinSpacing * 0.5f;
                        _x[i] = binLeft + (col + 0.5f) * (BinSpacing / PerRow);
                        _y[i] = slotY;
                        _state[i] = 2;
                        _count[bi]++;
                        _settled++;
                    }
                }
            }

            if (_settled >= MaxGrains) { _phase = 1; _restT = 0; }
            _pinFade = Math.Min(1f, _pinFade + dt * 1.5f);
        }
        else if (_phase == 1)   // rest: admire the finished curve
        {
            _restT += dt;
            if (_restT > 1.8f) { _phase = 2; _panT = 0; }
        }
        else                    // pan: the pile rises, pins fade, then it pours again
        {
            _panT += dt;
            float rise = 0.9f * dt;
            for (int i = 0; i < MaxGrains; i++)
                if (_state[i] != 0) _y[i] += rise;
            _pinFade = Math.Max(0f, _pinFade - dt * 1.2f);
            if (_panT > 2.6f) _needRestart = true;
        }
    }

    private void UploadGrains()
    {
        for (int i = 0; i < MaxGrains; i++)
        {
            int o = i * 4;
            _gpu[o] = _x[i];
            _gpu[o + 1] = _y[i];
            _gpu[o + 2] = _shade[i];
            _gpu[o + 3] = _state[i] != 0 ? 1f : 0f;
        }
        MappedSubresource mapped = default;
        SilkMarshal.ThrowHResult(_context.Map((ID3D11Resource*)_grainBuf.Handle, 0, Map.WriteDiscard, 0, ref mapped));
        fixed (float* src = _gpu)
            Unsafe.CopyBlock(mapped.PData, src, (uint)(MaxGrains * 16));
        _context.Unmap((ID3D11Resource*)_grainBuf.Handle, 0);
    }

    private void UpdateConstants(GpuContext ctx, float t)
    {
        var sp = new QuincunxParams
        {
            Res = new Vector2(ctx.Width, ctx.Height),
            PinFade = _pinFade,
            PinShape = (uint)_pinShape,
            PinTopY = PinTopY,
            RowDy = RowDy,
            StepX = StepX,
            PinRows = Rows,
            WallX = _wallX,
            FloorY = FloorY,
            GrainRadius = GrainRadius,
            ColorMode = (uint)_colorMode,
            Exposure = _exposure,
            BloomStrength = 0.7f,
            BloomThreshold = 0.6f,
            Time = t,
        };
        MappedSubresource mapped = default;
        SilkMarshal.ThrowHResult(_context.Map((ID3D11Resource*)_cb.Handle, 0, Map.WriteDiscard, 0, ref mapped));
        *(QuincunxParams*)mapped.PData = sp;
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

    // ---- Pointer: steer the pour (single-aperture boards) ----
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
        DisposeTarget(ref _bloomTexB, ref _bloomRtvB, ref _bloomSrvB);
        DisposeTarget(ref _bloomTexA, ref _bloomRtvA, ref _bloomSrvA);
        DisposeTarget(ref _screenTex, ref _screenRtv, ref _screenSrv);
        _alphaBlend.Dispose();
        _noCull.Dispose();
        _clampSampler.Dispose();
        _grainSrv.Dispose();
        _grainBuf.Dispose();
        _cb.Dispose();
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
        };

        Buffer<float4> Grains : register(t3);   // per-grain: xy = pos, z = shade, w = alive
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

        // Board space: x,y in [-1,1], y up. Letterbox into a centred square of the window.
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

        struct GOut { float4 pos : SV_Position; float2 local : TEXCOORD0; float shade : TEXCOORD1; };
        GOut GrainVS(uint vid : SV_VertexID)
        {
            uint gi = vid / 6;
            uint k = vid % 6;
            float4 g = Grains[gi];
            float2 corner = QUAD[k];
            float size = g.w > 0.5 ? GrainRadius : 0.0;
            float2 bpos = g.xy + corner * size;
            GOut o;
            o.pos = float4(boardToClip(bpos), 0, 1);
            o.local = corner;
            o.shade = g.z;
            return o;
        }

        float3 sandColor(uint mode, float shade)
        {
            if (mode == 1) return lerp(float3(0.30, 0.34, 0.42), float3(0.72, 0.80, 0.92), shade); // Slate
            if (mode == 2) return lerp(float3(0.50, 0.16, 0.05), float3(1.05, 0.72, 0.32), shade); // Ember
            return lerp(float3(0.50, 0.38, 0.20), float3(1.0, 0.86, 0.58), shade);                 // Sand
        }

        float4 GrainPS(GOut i) : SV_Target
        {
            float d = length(i.local);
            float a = smoothstep(1.0, 0.5, d);
            if (a <= 0.002) discard;
            float3 col = sandColor(ColorMode, i.shade) * (0.5 + 0.9 * i.shade);
            return float4(col * a, a);   // premultiplied
        }

        float shapeSDF(float2 d, uint shape, float r)
        {
            if (shape == 1) { float ang = atan2(d.y, d.x); float rr = r * (0.5 + 0.5 * abs(cos(2.5 * ang))); return length(d) - rr; }
            if (shape == 2) { float2 q = abs(d); return max(q.x, q.y) - r; }
            return length(d) - r;
        }

        float4 BackgroundPS(FSOut i) : SV_Target
        {
            float2 b = clipToBoard(i.uv);
            if (abs(b.x) > 1.0 || abs(b.y) > 1.0) return float4(0.008, 0.008, 0.012, 1.0);

            float3 col = lerp(float3(0.055, 0.055, 0.075), float3(0.015, 0.015, 0.025), saturate((b.y + 1.0) * 0.5));

            if (WallX < 1.5)
            {
                float wd = abs(abs(b.x) - WallX);
                float wl = smoothstep(0.008, 0.0, wd);
                if (b.y > FloorY) col = lerp(col, float3(0.16, 0.15, 0.13), wl * 0.6);
            }

            float pinR = StepX * 0.42;
            float ry = (PinTopY - b.y) / RowDy;
            int r = (int)round(ry);
            if (r >= 0 && r < (int)PinRows)
            {
                float pinY = PinTopY - r * RowDy;
                float off = (r & 1) ? StepX : 0.0;
                float step2 = 2.0 * StepX;
                float cf = round((b.x - off) / step2);
                float pinX = cf * step2 + off;
                float2 d = b - float2(pinX, pinY);
                float sd = shapeSDF(d, PinShape, pinR);
                float m = smoothstep(0.004, -0.002, sd) * PinFade;
                col = lerp(col, float3(0.34, 0.32, 0.30), m);
                col += float3(0.25, 0.25, 0.28) * smoothstep(0.005, 0.0, abs(sd)) * PinFade * 0.35;
            }

            // Floor line.
            col = lerp(col, float3(0.12, 0.11, 0.10), smoothstep(0.006, 0.0, abs(b.y - FloorY)) * 0.6);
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
