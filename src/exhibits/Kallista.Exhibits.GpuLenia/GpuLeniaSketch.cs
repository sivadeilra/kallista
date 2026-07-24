using System.Numerics;
using Kallista.Canvas;
using Kallista.Gpu;
using Silk.NET.Core.Native;
using Silk.NET.Direct3D11;
using Silk.NET.DXGI;

namespace Kallista.Exhibits.GpuLenia;

/// <summary>
/// Lenia — continuous cellular automata (Bert Chan, 2018). The world is a scalar
/// field that is continuous in space, state and time. Each step convolves the field
/// with a smooth radial kernel to read the local "potential", maps that through a
/// bell-shaped growth curve, and integrates a small time step. From a soup of soft
/// noise, self-organizing lifeforms condense: gliding orbia, pulsing coral, rings.
/// The whole field is toroidal, so creatures that swim off one edge return on the
/// other. The cursor is a finger that stamps new life into the void.
/// </summary>
public sealed unsafe class GpuLeniaSketch : IGpuSketch, IConfigurableSketch, IPointerSketch
{
    private const int SimSize = 512;   // square simulation grid (toroidal)
    private const int MaxR = 18;       // compile-time bound of the convolution radius

    public string Title => "Kallista · Lenia";

    private static readonly string[] SpeciesNames = { "Flux", "Waves", "Rings", "Storm" };
    private static readonly string[] ColorNames = { "Inferno", "Ice", "Spectrum", "Circuit", "Emerald" };
    private static readonly string[] PopulationNames = { "Solo", "Duo" };
    private static readonly string[] RelationNames = { "Rivals", "Hunter", "Symbiotes", "Nested" };

    private int _colorMode;
    private float _r = 13f;
    private float _mu = 0.25f;
    private float _sigma = 0.028f;
    private float _dt = 0.10f;
    private Vector4 _beta = new(1, 0, 0, 0);
    private uint _shells = 1;
    private int _speed = 1;
    private float _exposure = 1.2f;

    // Second species (Duo mode). R channel = species A, G channel = species B.
    private bool _twoSpecies;
    private int _relation;
    private float _rB = 13f;
    private float _muB = 0.25f;
    private float _sigmaB = 0.028f;
    private Vector4 _w = new(1, 0, 0, 1); // interaction matrix: wAA, wAB, wBA, wBB
    private float _crossAB;               // radius at which A senses B (0 => use A's own radius)
    private float _crossBA;               // radius at which B senses A (0 => use B's own radius)
    private Vector2 _seedOffsetB;

    private bool _needReseed = true;
    private Vector2 _seedOffset;

    private bool _stampActive;
    private Vector2 _stampUv = new(-1, -1);

    private readonly Random _rng = new();

    private ComPtr<ID3D11Device> _device;
    private ComPtr<ID3D11DeviceContext> _context;

    private ComPtr<ID3D11VertexShader> _fullscreenVs;
    private ComPtr<ID3D11PixelShader> _leniaPs;
    private ComPtr<ID3D11PixelShader> _seedPs;
    private ComPtr<ID3D11PixelShader> _colorizePs;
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

    public IReadOnlyList<SketchOption> Options => new[]
    {
        new SketchOption { Name = "Species", Choices = SpeciesNames, DefaultIndex = 0, OnSelected = SetSpecies },
        new SketchOption { Name = "Population", Choices = PopulationNames, DefaultIndex = 0, OnSelected = SetPopulation },
        new SketchOption { Name = "Relation", Choices = RelationNames, DefaultIndex = 0, OnSelected = SetRelation },
        new SketchOption { Name = "Color", Choices = ColorNames, DefaultIndex = 0, OnSelected = i => _colorMode = i },
    };

    public IReadOnlyList<SketchSlider> Sliders => new[]
    {
        new SketchSlider { Name = "Radius", Min = 6, Max = MaxR, Default = 13, Steps = MaxR - 6, Format = "0", OnChanged = v => _r = (float)v },
        new SketchSlider { Name = "Center", Min = 0.05, Max = 0.45, Default = 0.25, Format = "0.000", OnChanged = v => _mu = (float)v },
        new SketchSlider { Name = "Width", Min = 0.005, Max = 0.10, Default = 0.028, Format = "0.000", OnChanged = v => _sigma = (float)v },
        new SketchSlider { Name = "Step", Min = 0.02, Max = 0.25, Default = 0.10, Format = "0.000", OnChanged = v => _dt = (float)v },
        new SketchSlider { Name = "Speed", Min = 1, Max = 5, Default = 1, Steps = 4, Format = "0", OnChanged = v => _speed = (int)v },
        new SketchSlider { Name = "Exposure", Min = 0.4, Max = 3, Default = 1.2, Format = "0.00", OnChanged = v => _exposure = (float)v },
    };

    private void SetSpecies(int i)
    {
        switch (i)
        {
            case 0: _r = 13f; _mu = 0.25f; _sigma = 0.028f; _dt = 0.10f; _beta = new(1, 0, 0, 0); _shells = 1; break; // steady perpetual churn
            case 1: _r = 13f; _mu = 0.23f; _sigma = 0.024f; _dt = 0.10f; _beta = new(1, 0, 0, 0); _shells = 1; break; // pulsing blooms of life
            case 2: _r = 15f; _mu = 0.26f; _sigma = 0.030f; _dt = 0.10f; _beta = new(1, 0, 0, 0); _shells = 1; break; // larger, slower ring forms
            case 3: _r = 12f; _mu = 0.24f; _sigma = 0.026f; _dt = 0.11f; _beta = new(1, 0, 0, 0); _shells = 1; break; // small, busy, turbulent
        }
        RequestReseed();
    }

    // Solo vs. Duo. In Duo, species B and the interaction matrix come from the Relation preset.
    private void SetPopulation(int i)
    {
        _twoSpecies = i == 1;
        if (_twoSpecies) ApplyRelation(_relation);
        else { _w = new(1, 0, 0, 1); _crossAB = 0; _crossBA = 0; }
        RequestReseed();
    }

    private void SetRelation(int i)
    {
        _relation = i;
        if (_twoSpecies) { ApplyRelation(i); RequestReseed(); }
    }

    // The off-diagonal of W is the whole relationship between the two species.
    private void ApplyRelation(int i)
    {
        switch (i)
        {
            // Rivals: soft mutual inhibition -> interpenetrating two-phase labyrinth that
            // coarsens slowly; the frontier stays alive for a long time before any winner.
            case 0: _rB = 13f; _muB = 0.25f; _sigmaB = 0.028f; _w = new(1.0f, -0.50f, -0.50f, 1.0f); _crossAB = 0f; _crossBA = 0f; break;
            // Hunter: predator A barely self-sustains and is fed by prey it senses at range;
            // prey B self-sustains but is consumed by CLOSE predators, so it survives in refuges.
            // A living, perpetually-churning two-species labyrinth (no global extinction).
            case 1: _rB = 11f; _muB = 0.26f; _sigmaB = 0.030f; _w = new(0.92f, 0.45f, -0.55f, 1.0f); _crossAB = 17f; _crossBA = 7f; break;
            // Symbiotes: each species prefers the OTHER at a distance (wide cross ring), so
            // instead of piling onto the same stripes they interleave -> distinct red & blue
            // tissue sitting side by side, each with its own scale and ideal density.
            case 2: _rB = 9f; _muB = 0.30f; _sigmaB = 0.030f; _w = new(0.95f, 0.55f, 0.55f, 0.95f); _crossAB = 18f; _crossBA = 15f; break;
            // Nested: gentle coupling + scale separation -> fine filigree threading coarse lobes.
            case 3: _rB = 8f; _muB = 0.26f; _sigmaB = 0.028f; _w = new(1.0f, 0.32f, 0.32f, 1.0f); _crossAB = 0f; _crossBA = 0f; break;
        }
    }

    private void RequestReseed()
    {
        _seedOffset = new Vector2((float)_rng.NextDouble() * 100f, (float)_rng.NextDouble() * 100f);
        _seedOffsetB = new Vector2((float)_rng.NextDouble() * 100f, (float)_rng.NextDouble() * 100f);
        _needReseed = true;
    }

    private struct LeniaParams
    {
        public Vector2 Res;
        public Vector2 SimRes;
        public float Time;
        public float Dt;
        public float R;
        public float Mu;
        public float Sigma;
        public float KernelAlpha;
        public float Exposure;
        public float BloomStrength;
        public float BloomThreshold;
        public uint ColorMode;
        public uint ShellCount;
        public float StampRadius;
        public float StampAmount;
        public Vector2 Stamp;
#pragma warning disable CS0649 // padding to align Beta (float4) to a 16-byte boundary
        public float StampPad;
#pragma warning restore CS0649
        public Vector4 Beta;
        public Vector2 SeedOffset;
        public float RB;
        public float MuB;
        public Vector4 W;
        public float SigmaB;
        public uint TwoSpecies;
        public Vector2 SeedOffsetB;
        public float CrossRAB;
        public float CrossRBA;
#pragma warning disable CS0649
        public float Pad2;
        public float Pad3;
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
        _needReseed = true;
    }

    private void CompileShaders(GpuContext ctx)
    {
        byte[] fsVs = ctx.Compile(ShaderSource, "FullscreenVS", "vs_5_0");
        byte[] leniaPs = ctx.Compile(ShaderSource, "LeniaPS", "ps_5_0");
        byte[] seedPs = ctx.Compile(ShaderSource, "SeedPS", "ps_5_0");
        byte[] colorizePs = ctx.Compile(ShaderSource, "ColorizePS", "ps_5_0");
        byte[] brightPs = ctx.Compile(ShaderSource, "BrightPS", "ps_5_0");
        byte[] blurHPs = ctx.Compile(ShaderSource, "BlurHPS", "ps_5_0");
        byte[] blurVPs = ctx.Compile(ShaderSource, "BlurVPS", "ps_5_0");
        byte[] tmPs = ctx.Compile(ShaderSource, "TonemapPS", "ps_5_0");

        fixed (byte* p = fsVs) SilkMarshal.ThrowHResult(_device.CreateVertexShader(p, (nuint)fsVs.Length, (ID3D11ClassLinkage*)null, _fullscreenVs.GetAddressOf()));
        fixed (byte* p = leniaPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)leniaPs.Length, (ID3D11ClassLinkage*)null, _leniaPs.GetAddressOf()));
        fixed (byte* p = seedPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)seedPs.Length, (ID3D11ClassLinkage*)null, _seedPs.GetAddressOf()));
        fixed (byte* p = colorizePs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)colorizePs.Length, (ID3D11ClassLinkage*)null, _colorizePs.GetAddressOf()));
        fixed (byte* p = brightPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)brightPs.Length, (ID3D11ClassLinkage*)null, _brightPs.GetAddressOf()));
        fixed (byte* p = blurHPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)blurHPs.Length, (ID3D11ClassLinkage*)null, _blurHPs.GetAddressOf()));
        fixed (byte* p = blurVPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)blurVPs.Length, (ID3D11ClassLinkage*)null, _blurVPs.GetAddressOf()));
        fixed (byte* p = tmPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)tmPs.Length, (ID3D11ClassLinkage*)null, _tonemapPs.GetAddressOf()));
    }

    private void CreateConstantBuffer()
    {
        var desc = new BufferDesc
        {
            ByteWidth = (uint)sizeof(LeniaParams),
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

    private void CreateSizedResources(GpuContext ctx)
    {
        DisposeTarget(ref _screenTex, ref _screenRtv, ref _screenSrv);
        DisposeTarget(ref _bloomTexA, ref _bloomRtvA, ref _bloomSrvA);
        DisposeTarget(ref _bloomTexB, ref _bloomRtvB, ref _bloomSrvB);

        if (_stateTexA.Handle == null)
        {
            _stateTexA = CreateTarget(SimSize, SimSize, Format.FormatR16G16Float, out _stateRtvA, out _stateSrvA);
            _stateTexB = CreateTarget(SimSize, SimSize, Format.FormatR16G16Float, out _stateRtvB, out _stateSrvB);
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
            LeniaStep(write, read);
            _readIsA = !_readIsA;
        }

        SetViewport(_texWidth, _texHeight);
        Colorize();
        Bloom();
        SetViewport(_texWidth, _texHeight);
        Composite(ctx);
    }

    private void UpdateConstants(GpuContext ctx, float t)
    {
        var sp = new LeniaParams
        {
            Res = new Vector2(ctx.Width, ctx.Height),
            SimRes = new Vector2(SimSize, SimSize),
            Time = t,
            Dt = _dt,
            R = _r,
            Mu = _mu,
            Sigma = _sigma,
            KernelAlpha = 4.0f,
            Exposure = _exposure,
            BloomStrength = 0.9f,
            BloomThreshold = 0.55f,
            ColorMode = (uint)_colorMode,
            ShellCount = _shells,
            StampRadius = 0.035f,
            StampAmount = 0.85f,
            Stamp = _stampActive ? _stampUv : new Vector2(-1, -1),
            Beta = _beta,
            SeedOffset = _seedOffset,
            RB = _rB,
            MuB = _muB,
            SigmaB = _sigmaB,
            W = _w,
            TwoSpecies = _twoSpecies ? 1u : 0u,
            SeedOffsetB = _seedOffsetB,
            CrossRAB = _crossAB,
            CrossRBA = _crossBA,
        };
        MappedSubresource mapped = default;
        SilkMarshal.ThrowHResult(_context.Map((ID3D11Resource*)_cb.Handle, 0, Map.WriteDiscard, 0, ref mapped));
        *(LeniaParams*)mapped.PData = sp;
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

    private void LeniaStep(ID3D11RenderTargetView* target, ID3D11ShaderResourceView* source)
    {
        _context.OMSetRenderTargets(1, &target, (ID3D11DepthStencilView*)null);
        _context.PSSetShader(_leniaPs, (ID3D11ClassInstance**)null, 0);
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

    // ---- Pointer: stamp soft blobs of life into the field ----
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
        DisposeTarget(ref _bloomTexB, ref _bloomRtvB, ref _bloomSrvB);
        DisposeTarget(ref _bloomTexA, ref _bloomRtvA, ref _bloomSrvA);
        DisposeTarget(ref _screenTex, ref _screenRtv, ref _screenSrv);
        DisposeTarget(ref _stateTexB, ref _stateRtvB, ref _stateSrvB);
        DisposeTarget(ref _stateTexA, ref _stateRtvA, ref _stateSrvA);
        _clampSampler.Dispose(); _wrapSampler.Dispose();
        _cb.Dispose();
        _tonemapPs.Dispose(); _blurVPs.Dispose(); _blurHPs.Dispose(); _brightPs.Dispose();
        _colorizePs.Dispose(); _seedPs.Dispose(); _leniaPs.Dispose(); _fullscreenVs.Dispose();
    }

    private const string ShaderSource = """
        cbuffer CB : register(b0)
        {
            float2 Res;
            float2 SimRes;
            float Time;
            float Dt;
            float R;
            float Mu;
            float Sigma;
            float KernelAlpha;
            float Exposure;
            float BloomStrength;
            float BloomThreshold;
            uint ColorMode;
            uint ShellCount;
            float StampRadius;
            float StampAmount;
            float2 Stamp;
            float StampPad;
            float4 Beta;
            float2 SeedOffset;
            float RB;
            float MuB;
            float4 W;
            float SigmaB;
            uint TwoSpecies;
            float2 SeedOffsetB;
            float CrossRAB;
            float CrossRBA;
            float Pad2;
            float Pad3;
        };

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

        // ---- value noise / fbm for seeding ----
        float hash21(float2 p) { p = frac(p * float2(123.34, 345.45)); p += dot(p, p + 34.345); return frac(p.x * p.y); }
        float vnoise(float2 p)
        {
            float2 i = floor(p), f = frac(p);
            float2 u = f * f * (3.0 - 2.0 * f);
            float a = hash21(i), b = hash21(i + float2(1, 0)), c = hash21(i + float2(0, 1)), d = hash21(i + float2(1, 1));
            return lerp(lerp(a, b, u.x), lerp(c, d, u.x), u.y);
        }
        float fbm(float2 p) { float s = 0, a = 0.5; [unroll] for (int k = 0; k < 4; k++) { s += a * vnoise(p); p *= 2.0; a *= 0.5; } return s; }

        // Seed a soup of rings (Lenia's natural attractor: hollow shells, not solid
        // blobs -- so the local potential stays inside the growth band and survives).
        // R channel = species A; G channel = species B (Duo mode only).
        float4 SeedPS(FSOut i) : SV_Target
        {
            float2 p = i.uv * SimRes;
            float a = 0.0;
            {
                float ringR = R * 1.35, ringW = R * 0.45;
                [loop] for (int k = 0; k < 14; k++)
                {
                    float2 c = float2(hash21(float2(k * 1.7 + SeedOffset.x, 3.1)),
                                      hash21(float2(k * 2.3 + SeedOffset.y, 7.7))) * SimRes;
                    float dr = (length(p - c) - ringR) / ringW;
                    a += exp(-dr * dr);
                }
            }
            float b = 0.0;
            if (TwoSpecies != 0)
            {
                float ringR = RB * 1.35, ringW = RB * 0.45;
                [loop] for (int k = 0; k < 14; k++)
                {
                    float2 c = float2(hash21(float2(k * 1.9 + SeedOffsetB.x, 5.3)),
                                      hash21(float2(k * 2.7 + SeedOffsetB.y, 9.1))) * SimRes;
                    float dr = (length(p - c) - ringR) / ringW;
                    b += exp(-dr * dr);
                }
            }
            return float4(saturate(a), saturate(b), 0, 1);
        }

        // ---- Lenia step: convolve with a smooth radial kernel, apply the growth curve ----
        float kernelCore(float br)
        {
            // Bell that peaks at br=0.5 and vanishes at the shell edges (Chan's exp kernel).
            float x = 4.0 * br * (1.0 - br);
            return exp(KernelAlpha - KernelAlpha / max(x, 1e-6));
        }

        // A soft blob of life injected under the cursor.
        float applyStamp(float v, float2 uv)
        {
            if (Stamp.x < 0.0) return v;
            float2 q = uv - Stamp;
            float sr2 = StampRadius * StampRadius;
            return saturate(v + StampAmount * exp(-dot(q, q) / (2.0 * sr2 * 0.35)));
        }

        // growth curve: a bell in density space, centred on mu, width sigma, range [-1,1].
        float growth(float u, float mu, float sigma)
        {
            return 2.0 * exp(-(u - mu) * (u - mu) / (2.0 * sigma * sigma)) - 1.0;
        }

        float4 LeniaPS(FSOut i) : SV_Target
        {
            float2 texel = 1.0 / SimRes;
            float2 cur = Tex0.SampleLevel(Samp, i.uv, 0).rg;

            if (TwoSpecies == 0)
            {
                float betaArr[4] = { Beta.x, Beta.y, Beta.z, Beta.w };
                int sc = (int)ShellCount;
                float sum = 0.0, wsum = 0.0;
                [loop] for (int dy = -18; dy <= 18; dy++)
                {
                    [loop] for (int dx = -18; dx <= 18; dx++)
                    {
                        float2 d = float2(dx, dy);
                        float rr = length(d) / R;
                        if (rr > 1.0 || (dx == 0 && dy == 0)) continue;
                        float shell = rr * sc;
                        int si = min((int)shell, sc - 1);
                        float br = frac(shell);
                        float k = betaArr[si] * kernelCore(br);
                        sum += k * Tex0.SampleLevel(Samp, i.uv + d * texel, 0).r;
                        wsum += k;
                    }
                }
                float U = wsum > 1e-6 ? sum / wsum : 0.0;
                float ns = saturate(cur.r + Dt * growth(U, Mu, Sigma));
                ns = applyStamp(ns, i.uv);
                return float4(ns, 0, 0, 1);
            }

            // ---- Two species. Self-interaction uses each species' own ring kernel; the CROSS
            // interaction is sensed through a separate ring at an "ideal distance", so a species
            // can prefer the other nearby, at arm's length, or anywhere between. ----
            float crAB = CrossRAB > 0.5 ? CrossRAB : R;   // radius at which A senses B
            float crBA = CrossRBA > 0.5 ? CrossRBA : RB;  // radius at which B senses A
            float sumAA = 0, wAself = 0;   // A sensing A (self, radius R)
            float sumBB = 0, wBself = 0;   // B sensing B (self, radius RB)
            float sumAB = 0, wABc = 0;     // A sensing B (cross, radius crAB)
            float sumBA = 0, wBAc = 0;     // B sensing A (cross, radius crBA)
            [loop] for (int dy = -18; dy <= 18; dy++)
            {
                [loop] for (int dx = -18; dx <= 18; dx++)
                {
                    if (dx == 0 && dy == 0) continue;
                    float2 d = float2(dx, dy);
                    float len = length(d);
                    float2 fld = Tex0.SampleLevel(Samp, i.uv + d * texel, 0).rg;
                    if (len <= R)    { float k = kernelCore(len / R);    sumAA += k * fld.r; wAself += k; }
                    if (len <= RB)   { float k = kernelCore(len / RB);   sumBB += k * fld.g; wBself += k; }
                    if (len <= crAB) { float k = kernelCore(len / crAB); sumAB += k * fld.g; wABc += k; }
                    if (len <= crBA) { float k = kernelCore(len / crBA); sumBA += k * fld.r; wBAc += k; }
                }
            }
            float meanAA = wAself > 1e-6 ? sumAA / wAself : 0.0;
            float meanBB = wBself > 1e-6 ? sumBB / wBself : 0.0;
            float meanAB = wABc > 1e-6 ? sumAB / wABc : 0.0;
            float meanBA = wBAc > 1e-6 ? sumBA / wBAc : 0.0;
            float UA = W.x * meanAA + W.y * meanAB;
            float UB = W.z * meanBA + W.w * meanBB;
            float nA = saturate(cur.r + Dt * growth(UA, Mu, Sigma));
            float nB = saturate(cur.g + Dt * growth(UB, MuB, SigmaB));
            nA = applyStamp(nA, i.uv);
            return float4(nA, nB, 0, 1);
        }

        // World is a square field; letterbox it into a centred square of the window.
        float2 aspectScale() { return Res.x >= Res.y ? float2(Res.x / Res.y, 1.0) : float2(1.0, Res.y / Res.x); }

        float3 hsv2rgb(float3 c)
        {
            float3 rgb = clamp(abs(fmod(c.x * 6.0 + float3(0, 4, 2), 6.0) - 3.0) - 1.0, 0.0, 1.0);
            rgb = rgb * rgb * (3.0 - 2.0 * rgb);
            return c.z * lerp(float3(1, 1, 1), rgb, c.y);
        }
        float3 palette(uint mode, float s)
        {
            if (mode == 0) // Inferno-ish
            {
                float3 a = lerp(float3(0.0, 0.0, 0.0), float3(0.35, 0.05, 0.35), smoothstep(0.0, 0.35, s));
                float3 b = lerp(a, float3(0.95, 0.25, 0.10), smoothstep(0.30, 0.65, s));
                return lerp(b, float3(1.0, 0.95, 0.70), smoothstep(0.65, 1.0, s));
            }
            if (mode == 1) // Ice
            {
                float3 a = lerp(float3(0.0, 0.01, 0.03), float3(0.05, 0.30, 0.75), smoothstep(0.0, 0.5, s));
                return lerp(a, float3(0.85, 0.97, 1.0), smoothstep(0.5, 1.0, s));
            }
            if (mode == 2) // Spectrum
            {
                return hsv2rgb(float3(frac(0.60 + s * 0.7), 0.85, saturate(s * 1.3)));
            }
            if (mode == 3) // Circuit -- phosphor traces etched on a dark board
            {
                float3 board = float3(0.0, 0.035, 0.022);
                float3 trace = lerp(board, float3(0.10, 0.85, 0.35), smoothstep(0.12, 0.55, s));
                return lerp(trace, float3(0.75, 1.0, 0.62), smoothstep(0.55, 1.0, s));
            }
            float3 e = lerp(float3(0.0, 0.02, 0.02), float3(0.05, 0.55, 0.35), smoothstep(0.0, 0.55, s));
            return lerp(e, float3(0.80, 1.0, 0.72), smoothstep(0.55, 1.0, s));
        }

        float4 ColorizePS(FSOut i) : SV_Target
        {
            float2 w = (i.uv - 0.5) * aspectScale() + 0.5;
            bool inb = !(w.x < 0.0 || w.x > 1.0 || w.y < 0.0 || w.y > 1.0);
            float2 s = inb ? Tex0.SampleLevel(Samp, w, 0).rg : float2(0, 0);
            float3 col;
            if (TwoSpecies == 0)
            {
                col = palette(ColorMode, s.r) * (0.12 + 2.1 * s.r * s.r);
            }
            else
            {
                // Species A glows red, species B glows blue; overlap runs to white-hot.
                float a = s.r, b = s.g;
                float3 red = float3(1.0, 0.22, 0.30);
                float3 blue = float3(0.24, 0.48, 1.0);
                col = red * (2.3 * a * a) + blue * (2.3 * b * b);
                float ov = a * b;
                col += (3.0 * ov * ov).xxx;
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
