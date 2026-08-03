using System.Numerics;
using Kallista.Canvas;
using Kallista.Gpu;
using Silk.NET.Core.Native;
using Silk.NET.Direct3D11;
using Silk.NET.DXGI;

namespace Kallista.Exhibits.GpuErosion;

/// <summary>
/// Erosion — the river remembers.
///
/// Rain falls on a rising land. Water gathers, finds a slope, and takes a little
/// rock with it; where it slows, it puts the rock down again. Nothing here is
/// drawn. Every channel, terrace and canyon is the residue of water that has
/// already gone.
///
/// The piece is about two kinds of memory meeting. The rock remembers its own
/// deposition as strata — bands of differing hardness laid down long before any
/// river existed — and those bands decide where the water is allowed to cut, so
/// hard layers stand as cliffs and soft ones retreat into benches. The river
/// remembers by subtraction: its abandoned courses stay in the land after the
/// water has left them. The canyon wall is where the two records intersect.
///
/// The water itself is the only thing with no memory at all. It is always in the
/// present tense, a thin bright film, and it forgets each channel the instant it
/// leaves it. Because the land keeps rising, the cutting never finishes.
///
/// Shallow water is simulated with the virtual-pipe model (Mei et al.): flux
/// between neighbouring columns driven by the difference in water surface,
/// sediment picked up against a capacity that depends on slope and speed, and
/// talus slumping so that cliffs stand at an angle their rock can hold.
/// </summary>
public sealed unsafe class GpuErosionSketch : IGpuSketch, IConfigurableSketch
{
    private const int N = 1024;            // simulation grid (fixed; the land is not the window)
    private const int Group = 16;
    private const int Groups = N / Group;
    private const float StepDt = 0.04f;    // fixed timestep — erosion must not depend on frame rate
    private const int Substeps = 4;

    private static readonly string[] ReadingNames = { "Relief", "Strata", "Memory", "Cut" };
    private static readonly string[] PaletteNames = { "Canyon", "Ash", "Bone", "Ink" };
    private static readonly string[] LandNames = { "Plateau", "Ridge", "Basin" };

    public string Title => "Kallista · Erosion";

    private float _rain = 0.0045f;
    private float _erode = 0.45f;
    private float _deposit = 0.30f;
    private float _evap = 0.055f;
    private float _uplift = 0.55f;
    private float _strata = 1.0f;
    private float _relief = 1.0f;
    private float _exposure = 1.0f;
    private float _seaSwing = 1.0f;
    private int _reading;
    private int _palette;
    private int _land;
    private float _seed = 3.17f;

    private bool _needInit = true;
    private double _simTime;

    private ComPtr<ID3D11Device> _device;
    private ComPtr<ID3D11DeviceContext> _context;

    private ComPtr<ID3D11ComputeShader> _initCs;
    private ComPtr<ID3D11ComputeShader> _rainCs;
    private ComPtr<ID3D11ComputeShader> _fluxCs;
    private ComPtr<ID3D11ComputeShader> _waterCs;
    private ComPtr<ID3D11ComputeShader> _erodeCs;
    private ComPtr<ID3D11ComputeShader> _advectCs;

    private ComPtr<ID3D11VertexShader> _fullscreenVs;
    private ComPtr<ID3D11PixelShader> _renderPs;
    private ComPtr<ID3D11PixelShader> _brightPs;
    private ComPtr<ID3D11PixelShader> _blurHPs;
    private ComPtr<ID3D11PixelShader> _blurVPs;
    private ComPtr<ID3D11PixelShader> _tonemapPs;

    private ComPtr<ID3D11Buffer> _cb;
    private ComPtr<ID3D11SamplerState> _sampler;

    // Simulation fields. State = (terrain, water, sediment, memory-of-flow).
    private Field _stateA, _stateB;
    private Field _fluxA, _fluxB;
    private Field _vel;
    private Field _reference;          // the surface as it would be with no erosion at all
    private bool _fluxIsA = true;

    private ComPtr<ID3D11Texture2D> _screenTex;
    private ComPtr<ID3D11RenderTargetView> _screenRtv;
    private ComPtr<ID3D11ShaderResourceView> _screenSrv;
    private ComPtr<ID3D11Texture2D> _bloomTexA;
    private ComPtr<ID3D11RenderTargetView> _bloomRtvA;
    private ComPtr<ID3D11ShaderResourceView> _bloomSrvA;
    private ComPtr<ID3D11Texture2D> _bloomTexB;
    private ComPtr<ID3D11RenderTargetView> _bloomRtvB;
    private ComPtr<ID3D11ShaderResourceView> _bloomSrvB;
    private int _bloomWidth, _bloomHeight;

    private struct Field
    {
        public ComPtr<ID3D11Texture2D> Tex;
        public ComPtr<ID3D11ShaderResourceView> Srv;
        public ComPtr<ID3D11UnorderedAccessView> Uav;

        public void Dispose()
        {
            Uav.Dispose(); Srv.Dispose(); Tex.Dispose();
            Uav = default; Srv = default; Tex = default;
        }
    }

    public IReadOnlyList<SketchOption> Options => new[]
    {
        new SketchOption { Name = "Reading", Choices = ReadingNames, DefaultIndex = 0, OnSelected = i => _reading = i },
        new SketchOption { Name = "Palette", Choices = PaletteNames, DefaultIndex = 0, OnSelected = i => _palette = i },
        new SketchOption
        {
            Name = "Land",
            Choices = LandNames,
            DefaultIndex = 0,
            OnSelected = i => { _land = i; _seed += 1.618f; _needInit = true; },
        },
    };

    public IReadOnlyList<SketchSlider> Sliders => new[]
    {
        new SketchSlider { Name = "Rain", Min = 0, Max = 0.020, Default = 0.0045, Format = "0.0000", OnChanged = v => _rain = (float)v },
        new SketchSlider { Name = "Erode", Min = 0, Max = 1.2, Default = 0.45, Format = "0.00", OnChanged = v => _erode = (float)v },
        new SketchSlider { Name = "Deposit", Min = 0, Max = 1.0, Default = 0.30, Format = "0.00", OnChanged = v => _deposit = (float)v },
        new SketchSlider { Name = "Evaporate", Min = 0.01, Max = 0.20, Default = 0.055, Format = "0.000", OnChanged = v => _evap = (float)v },
        new SketchSlider { Name = "Uplift", Min = 0, Max = 2.0, Default = 0.55, Format = "0.00", OnChanged = v => _uplift = (float)v },
        new SketchSlider { Name = "Sea", Min = 0, Max = 2.0, Default = 1.0, Format = "0.00", OnChanged = v => _seaSwing = (float)v },
        new SketchSlider { Name = "Strata", Min = 0.2, Max = 4.0, Default = 1.0, Format = "0.00", OnChanged = v => _strata = (float)v },
        new SketchSlider { Name = "Relief", Min = 0.3, Max = 3.0, Default = 1.0, Format = "0.00", OnChanged = v => _relief = (float)v },
        new SketchSlider { Name = "Exposure", Min = 0.2, Max = 3.0, Default = 1.0, Format = "0.00", OnChanged = v => _exposure = (float)v },
    };

    private struct SimParams
    {
        public Vector2 Res;
        public float GridN;
        public float Dt;

        public float Time;
        public float Rain;
        public float Evap;
        public float Capacity;

        public float Erode;
        public float Deposit;
        public float Uplift;
        public float Exposure;

        public float StrataScale;
        public float Seed;
        public uint Reading;
        public uint Palette;

        public float SunAz;
        public float MemDecay;
        public float StormX;
        public float StormY;

        public float Relief;
        public float BloomStrength;
        public float BloomThreshold;
        public float Talus;

        public uint Land;
        public float Creep;
        public float SeaLevel;
        public float Pad2;
    }

    public void Initialize(GpuContext ctx)
    {
        _device = ctx.Device;
        _context = ctx.Context;

        CompileShaders(ctx);
        CreateConstantBuffer();
        CreateSampler();

        _stateA = CreateField(N, N, Format.FormatR32G32B32A32Float);
        _stateB = CreateField(N, N, Format.FormatR32G32B32A32Float);
        _fluxA = CreateField(N, N, Format.FormatR32G32B32A32Float);
        _fluxB = CreateField(N, N, Format.FormatR32G32B32A32Float);
        _vel = CreateField(N, N, Format.FormatR32G32Float);
        _reference = CreateField(N, N, Format.FormatR32Float);

        CreateSizedResources(ctx);
    }

    private void CompileShaders(GpuContext ctx)
    {
        _initCs = MakeCs(ctx, "InitCS");
        _rainCs = MakeCs(ctx, "RainCS");
        _fluxCs = MakeCs(ctx, "FluxCS");
        _waterCs = MakeCs(ctx, "WaterCS");
        _erodeCs = MakeCs(ctx, "ErodeCS");
        _advectCs = MakeCs(ctx, "AdvectCS");

        byte[] vs = ctx.Compile(ShaderSource, "FullscreenVS", "vs_5_0", "erosion");
        fixed (byte* p = vs)
            SilkMarshal.ThrowHResult(_device.CreateVertexShader(p, (nuint)vs.Length, (ID3D11ClassLinkage*)null, _fullscreenVs.GetAddressOf()));

        _renderPs = MakePs(ctx, "RenderPS");
        _brightPs = MakePs(ctx, "BrightPS");
        _blurHPs = MakePs(ctx, "BlurHPS");
        _blurVPs = MakePs(ctx, "BlurVPS");
        _tonemapPs = MakePs(ctx, "TonemapPS");
    }

    private ComPtr<ID3D11ComputeShader> MakeCs(GpuContext ctx, string entry)
    {
        byte[] code = ctx.Compile(ShaderSource, entry, "cs_5_0", "erosion");
        ComPtr<ID3D11ComputeShader> shader = default;
        fixed (byte* p = code)
            SilkMarshal.ThrowHResult(_device.CreateComputeShader(p, (nuint)code.Length, (ID3D11ClassLinkage*)null, shader.GetAddressOf()));
        return shader;
    }

    private ComPtr<ID3D11PixelShader> MakePs(GpuContext ctx, string entry)
    {
        byte[] code = ctx.Compile(ShaderSource, entry, "ps_5_0", "erosion");
        ComPtr<ID3D11PixelShader> shader = default;
        fixed (byte* p = code)
            SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)code.Length, (ID3D11ClassLinkage*)null, shader.GetAddressOf()));
        return shader;
    }

    private Field CreateField(int w, int h, Format fmt)
    {
        var f = new Field();
        var desc = new Texture2DDesc
        {
            Width = (uint)w,
            Height = (uint)h,
            MipLevels = 1,
            ArraySize = 1,
            Format = fmt,
            SampleDesc = new SampleDesc(1, 0),
            Usage = Usage.Default,
            BindFlags = (uint)(BindFlag.ShaderResource | BindFlag.UnorderedAccess),
        };
        SilkMarshal.ThrowHResult(_device.CreateTexture2D(&desc, (SubresourceData*)null, f.Tex.GetAddressOf()));
        SilkMarshal.ThrowHResult(_device.CreateShaderResourceView((ID3D11Resource*)f.Tex.Handle, (ShaderResourceViewDesc*)null, f.Srv.GetAddressOf()));
        SilkMarshal.ThrowHResult(_device.CreateUnorderedAccessView((ID3D11Resource*)f.Tex.Handle, (UnorderedAccessViewDesc*)null, f.Uav.GetAddressOf()));
        return f;
    }

    private void CreateConstantBuffer()
    {
        var desc = new BufferDesc
        {
            ByteWidth = (uint)sizeof(SimParams),
            Usage = Usage.Dynamic,
            BindFlags = (uint)BindFlag.ConstantBuffer,
            CPUAccessFlags = (uint)CpuAccessFlag.Write,
        };
        SilkMarshal.ThrowHResult(_device.CreateBuffer(&desc, (SubresourceData*)null, _cb.GetAddressOf()));
    }

    private void CreateSampler()
    {
        var samp = new SamplerDesc
        {
            Filter = Filter.MinMagMipLinear,
            AddressU = TextureAddressMode.Clamp,
            AddressV = TextureAddressMode.Clamp,
            AddressW = TextureAddressMode.Clamp,
            ComparisonFunc = ComparisonFunc.Never,
            MaxLOD = float.MaxValue,
        };
        SilkMarshal.ThrowHResult(_device.CreateSamplerState(&samp, _sampler.GetAddressOf()));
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
        _screenSrv.Dispose(); _screenRtv.Dispose(); _screenTex.Dispose();
        _screenSrv = default; _screenRtv = default; _screenTex = default;
        _bloomSrvA.Dispose(); _bloomRtvA.Dispose(); _bloomTexA.Dispose();
        _bloomSrvA = default; _bloomRtvA = default; _bloomTexA = default;
        _bloomSrvB.Dispose(); _bloomRtvB.Dispose(); _bloomTexB.Dispose();
        _bloomSrvB = default; _bloomRtvB = default; _bloomTexB = default;

        _screenTex = CreateTarget(ctx.Width, ctx.Height, Format.FormatR16G16B16A16Float, out _screenRtv, out _screenSrv);
        _bloomWidth = Math.Max(1, (ctx.Width + 1) / 2);
        _bloomHeight = Math.Max(1, (ctx.Height + 1) / 2);
        _bloomTexA = CreateTarget(_bloomWidth, _bloomHeight, Format.FormatR16G16B16A16Float, out _bloomRtvA, out _bloomSrvA);
        _bloomTexB = CreateTarget(_bloomWidth, _bloomHeight, Format.FormatR16G16B16A16Float, out _bloomRtvB, out _bloomSrvB);
    }

    public void Render(GpuContext ctx, FrameInfo frame)
    {
        ID3D11Buffer* cb = _cb.Handle;
        _context.CSSetConstantBuffers(0, 1, &cb);
        _context.PSSetConstantBuffers(0, 1, &cb);
        _context.VSSetConstantBuffers(0, 1, &cb);
        ID3D11SamplerState* samp = _sampler.Handle;
        _context.CSSetSamplers(0, 1, &samp);
        _context.PSSetSamplers(0, 1, &samp);

        if (_needInit)
        {
            UpdateConstants(ctx);
            Dispatch(_initCs, srv0: default, srv1: default, srv2: default, uav0: _stateA.Uav, uav1: default, uav3: _reference.Uav);
            ClearField(_stateB);
            ClearField(_fluxA);
            ClearField(_fluxB);
            ClearField(_vel);
            _needInit = false;
            _simTime = 0;
        }

        for (int s = 0; s < Substeps; s++)
        {
            _simTime += StepDt;
            UpdateConstants(ctx);

            Field fluxCur = _fluxIsA ? _fluxA : _fluxB;
            Field fluxPrev = _fluxIsA ? _fluxB : _fluxA;

            // Rain and uplift: A -> B, and the reference surface rises with the land.
            Dispatch(_rainCs, _stateA.Srv, default, default, _stateB.Uav, default, _reference.Uav);
            // Outflow flux from each column to its four neighbours.
            Dispatch(_fluxCs, _stateB.Srv, fluxPrev.Srv, default, default, fluxCur.Uav, default);
            // Apply the flux: new water depth and velocity. B -> A.
            Dispatch(_waterCs, _stateB.Srv, fluxCur.Srv, default, _stateA.Uav, default, default, uav2: _vel.Uav);
            // Pick up or put down rock, and record where the water has been. A -> B.
            Dispatch(_erodeCs, _stateA.Srv, default, _vel.Srv, _stateB.Uav, default, default);
            // Carry the suspended load downstream, evaporate, and let cliffs slump. B -> A.
            Dispatch(_advectCs, _stateB.Srv, default, _vel.Srv, _stateA.Uav, default, default);

            _fluxIsA = !_fluxIsA;
        }

        UpdateConstants(ctx);
        SetViewport(ctx.Width, ctx.Height);
        DrawLand();
        Bloom();
        SetViewport(ctx.Width, ctx.Height);
        Composite(ctx);
    }

    private void ClearField(in Field f)
    {
        float* zero = stackalloc float[4] { 0, 0, 0, 0 };
        _context.ClearUnorderedAccessViewFloat(f.Uav, zero);
    }

    private void Dispatch(
        ComPtr<ID3D11ComputeShader> shader,
        ComPtr<ID3D11ShaderResourceView> srv0,
        ComPtr<ID3D11ShaderResourceView> srv1,
        ComPtr<ID3D11ShaderResourceView> srv2,
        ComPtr<ID3D11UnorderedAccessView> uav0,
        ComPtr<ID3D11UnorderedAccessView> uav1,
        ComPtr<ID3D11UnorderedAccessView> uav3,
        ComPtr<ID3D11UnorderedAccessView> uav2 = default)
    {
        ID3D11ShaderResourceView** srvs = stackalloc ID3D11ShaderResourceView*[3] { srv0.Handle, srv1.Handle, srv2.Handle };
        ID3D11UnorderedAccessView** uavs = stackalloc ID3D11UnorderedAccessView*[4] { uav0.Handle, uav1.Handle, uav2.Handle, uav3.Handle };

        _context.CSSetShader(shader, (ID3D11ClassInstance**)null, 0);
        _context.CSSetShaderResources(0, 3, srvs);
        _context.CSSetUnorderedAccessViews(0, 4, uavs, (uint*)null);
        _context.Dispatch(Groups, Groups, 1);

        ID3D11ShaderResourceView** nullSrvs = stackalloc ID3D11ShaderResourceView*[3] { null, null, null };
        ID3D11UnorderedAccessView** nullUavs = stackalloc ID3D11UnorderedAccessView*[4] { null, null, null, null };
        _context.CSSetShaderResources(0, 3, nullSrvs);
        _context.CSSetUnorderedAccessViews(0, 4, nullUavs, (uint*)null);
        _context.CSSetShader((ID3D11ComputeShader*)null, (ID3D11ClassInstance**)null, 0);
    }

    private void UpdateConstants(GpuContext ctx)
    {
        float t = (float)_simTime;
        var sp = new SimParams
        {
            Res = new Vector2(ctx.Width, ctx.Height),
            GridN = N,
            Dt = StepDt,
            Time = t,
            Rain = _rain,
            Evap = _evap,
            Capacity = 0.62f,
            Erode = _erode,
            Deposit = _deposit,
            Uplift = _uplift,
            Exposure = _exposure,
            StrataScale = _strata,
            Seed = _seed,
            Reading = (uint)_reading,
            Palette = (uint)_palette,
            SunAz = 2.45f,
            MemDecay = 0.016f,
            StormX = 0.5f + 0.30f * MathF.Cos(t * 0.081f),
            StormY = 0.5f + 0.30f * MathF.Sin(t * 0.063f),
            Relief = _relief,
            BloomStrength = 0.55f,
            BloomThreshold = 0.75f,
            Talus = 0.32f,
            Land = (uint)_land,
            Creep = 0.022f,
            SeaLevel = SeaLevelAt((float)_simTime),
            Pad2 = 0,
        };

        MappedSubresource mapped = default;
        SilkMarshal.ThrowHResult(_context.Map((ID3D11Resource*)_cb.Handle, 0, Map.WriteDiscard, 0, ref mapped));
        *(SimParams*)mapped.PData = sp;
        _context.Unmap((ID3D11Resource*)_cb.Handle, 0);
    }

    /// <summary>
    /// Where the sea stands. Long still stands separated by comparatively quick
    /// moves, because a shoreline that drifts continuously leaves no mark: it is
    /// the standing still that cuts a terrace, and the moving that abandons it.
    /// </summary>
    private float SeaLevelAt(float t)
    {
        float saw = (t / 430f) % 1f;
        float high = 1f - Smoothstep(0.30f, 0.56f, saw);
        high = MathF.Max(high, Smoothstep(0.79f, 0.97f, saw));
        return 1.5f + 21f * high * _seaSwing;
    }

    private static float Smoothstep(float a, float b, float x)
    {
        float t = Math.Clamp((x - a) / (b - a), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    private void SetViewport(int w, int h)
    {
        var vp = new Viewport(0, 0, w, h, 0, 1);
        _context.RSSetViewports(1, &vp);
    }

    private void DrawLand()
    {
        _context.OMSetBlendState((ID3D11BlendState*)null, (float*)null, 0xffffffff);
        _context.IASetInputLayout((ID3D11InputLayout*)null);
        _context.IASetPrimitiveTopology(D3DPrimitiveTopology.D3DPrimitiveTopologyTrianglelist);
        _context.VSSetShader(_fullscreenVs, (ID3D11ClassInstance**)null, 0);
        _context.PSSetShader(_renderPs, (ID3D11ClassInstance**)null, 0);

        ID3D11RenderTargetView* target = _screenRtv.Handle;
        _context.OMSetRenderTargets(1, &target, (ID3D11DepthStencilView*)null);

        ID3D11ShaderResourceView** srvs = stackalloc ID3D11ShaderResourceView*[4]
        {
            _stateA.Srv.Handle, null, _vel.Srv.Handle, _reference.Srv.Handle,
        };
        _context.PSSetShaderResources(0, 4, srvs);
        _context.Draw(3, 0);

        ID3D11ShaderResourceView** nulls = stackalloc ID3D11ShaderResourceView*[4] { null, null, null, null };
        _context.PSSetShaderResources(0, 4, nulls);
    }

    private void Bloom()
    {
        SetViewport(_bloomWidth, _bloomHeight);
        _context.IASetPrimitiveTopology(D3DPrimitiveTopology.D3DPrimitiveTopologyTrianglelist);
        _context.OMSetBlendState((ID3D11BlendState*)null, (float*)null, 0xffffffff);
        _context.VSSetShader(_fullscreenVs, (ID3D11ClassInstance**)null, 0);

        PostPass(_brightPs, _bloomRtvA.Handle, _screenSrv.Handle);
        PostPass(_blurHPs, _bloomRtvB.Handle, _bloomSrvA.Handle);
        PostPass(_blurVPs, _bloomRtvA.Handle, _bloomSrvB.Handle);
    }

    private void PostPass(ComPtr<ID3D11PixelShader> ps, ID3D11RenderTargetView* target, ID3D11ShaderResourceView* source)
    {
        _context.OMSetRenderTargets(1, &target, (ID3D11DepthStencilView*)null);
        _context.PSSetShader(ps, (ID3D11ClassInstance**)null, 0);
        _context.PSSetShaderResources(4, 1, &source);
        _context.Draw(3, 0);

        ID3D11ShaderResourceView* nullSrv = null;
        _context.PSSetShaderResources(4, 1, &nullSrv);
    }

    private void Composite(GpuContext ctx)
    {
        ID3D11RenderTargetView* backbuffer = ctx.BackbufferRtv.Handle;
        _context.OMSetRenderTargets(1, &backbuffer, (ID3D11DepthStencilView*)null);
        _context.OMSetBlendState((ID3D11BlendState*)null, (float*)null, 0xffffffff);
        _context.IASetPrimitiveTopology(D3DPrimitiveTopology.D3DPrimitiveTopologyTrianglelist);
        _context.VSSetShader(_fullscreenVs, (ID3D11ClassInstance**)null, 0);
        _context.PSSetShader(_tonemapPs, (ID3D11ClassInstance**)null, 0);

        ID3D11ShaderResourceView* screen = _screenSrv.Handle;
        ID3D11ShaderResourceView* bloom = _bloomSrvA.Handle;
        _context.PSSetShaderResources(4, 1, &screen);
        _context.PSSetShaderResources(5, 1, &bloom);
        _context.Draw(3, 0);

        ID3D11ShaderResourceView* nullSrv = null;
        _context.PSSetShaderResources(4, 1, &nullSrv);
        _context.PSSetShaderResources(5, 1, &nullSrv);
    }

    public void Dispose()
    {
        _bloomSrvB.Dispose(); _bloomRtvB.Dispose(); _bloomTexB.Dispose();
        _bloomSrvA.Dispose(); _bloomRtvA.Dispose(); _bloomTexA.Dispose();
        _screenSrv.Dispose(); _screenRtv.Dispose(); _screenTex.Dispose();

        _reference.Dispose();
        _vel.Dispose();
        _fluxB.Dispose(); _fluxA.Dispose();
        _stateB.Dispose(); _stateA.Dispose();

        _sampler.Dispose();
        _cb.Dispose();
        _tonemapPs.Dispose();
        _blurVPs.Dispose();
        _blurHPs.Dispose();
        _brightPs.Dispose();
        _renderPs.Dispose();
        _fullscreenVs.Dispose();
        _advectCs.Dispose();
        _erodeCs.Dispose();
        _waterCs.Dispose();
        _fluxCs.Dispose();
        _rainCs.Dispose();
        _initCs.Dispose();
    }

    private const string ShaderSource = """
        cbuffer CB : register(b0)
        {
            float2 Res;
            float GridN;
            float Dt;

            float Time;
            float Rain;
            float Evap;
            float Capacity;

            float Erode;
            float Deposit;
            float Uplift;
            float Exposure;

            float StrataScale;
            float Seed;
            uint Reading;
            uint Palette;

            float SunAz;
            float MemDecay;
            float StormX;
            float StormY;

            float Relief;
            float BloomStrength;
            float BloomThreshold;
            float Talus;

            uint Land;
            float Creep;
            float SeaLevel;
            float Pad2;
        };

        // Simulation reads.  State = (terrain, water, sediment, memory of flow).
        Texture2D<float4> SrcState : register(t0);
        Texture2D<float4> SrcFlux  : register(t1);
        Texture2D<float2> SrcVel   : register(t2);
        Texture2D<float>  SrcRef   : register(t3);

        // Post-process reads (separate registers so no shader ever declares a conflict).
        Texture2D Post0 : register(t4);
        Texture2D Post1 : register(t5);

        RWTexture2D<float4> DstState : register(u0);
        RWTexture2D<float4> DstFlux  : register(u1);
        RWTexture2D<float2> DstVel   : register(u2);
        RWTexture2D<float>  RefH     : register(u3);

        SamplerState Samp : register(s0);

        static const float GRAV = 9.81;

        // ---------------------------------------------------------------- noise

        float hash11(float n)
        {
            return frac(sin(n * 127.1 + 311.7) * 43758.5453);
        }

        float hash21(float2 p)
        {
            float3 p3 = frac(float3(p.x, p.y, p.x) * 0.1031);
            p3 += dot(p3, float3(p3.y, p3.z, p3.x) + 33.33);
            return frac((p3.x + p3.y) * p3.z);
        }

        float vnoise(float2 p)
        {
            float2 i = floor(p), f = frac(p);
            f = f * f * (3.0 - 2.0 * f);
            float a = hash21(i);
            float b = hash21(i + float2(1, 0));
            float c = hash21(i + float2(0, 1));
            float d = hash21(i + float2(1, 1));
            return lerp(lerp(a, b, f.x), lerp(c, d, f.x), f.y);
        }

        float fbm(float2 p, int octaves)
        {
            float s = 0.0, a = 0.5, norm = 0.0;
            for (int k = 0; k < octaves; k++)
            {
                s += a * vnoise(p);
                norm += a;
                p = p * 2.03 + 17.3;
                a *= 0.5;
            }
            return s / norm;
        }

        // ------------------------------------------------------------- bedrock
        //
        // Bedding planes: laid down long before any water, near-horizontal but
        // gently warped and tilted, so that a horizontal cut exposes an edge.
        // Both the hardness and the colour of the rock come from this one
        // coordinate, which is why the strata you can see are the same strata
        // that decide where the river is allowed to cut.

        float layerZ(float2 p, float h)
        {
            float warp = fbm(p * 1.6 + Seed, 4) * 3.2 + p.x * 2.6 - p.y * 1.3;
            return (h * 0.075 + warp) * StrataScale;
        }

        // 0 = weak mudstone that slumps into benches, 1 = caprock that stands as cliff.
        float rockGrade(float2 p, float h)
        {
            float z = layerZ(p, h);
            float k = hash11(floor(z) * 1.37 + Seed * 3.1);
            return k * k;
        }

        float hardness(float2 p, float h)
        {
            return lerp(0.42, 2.30, rockGrade(p, h));
        }

        // ------------------------------------------------------------- helpers

        int2 clampCell(int2 c)
        {
            int n = (int)GridN - 1;
            return int2(clamp(c.x, 0, n), clamp(c.y, 0, n));
        }

        bool inGrid(int2 c)
        {
            int n = (int)GridN;
            return c.x >= 0 && c.y >= 0 && c.x < n && c.y < n;
        }

        float4 stateAt(int2 c)
        {
            return SrcState.Load(int3(clampCell(c), 0));
        }

        // Outside the domain is the open sea. This is the whole reason the rivers
        // cut at all: they are not falling to nothing, they are falling to a level,
        // and it is the sea that sets it.
        float surfaceOutside(int2 c)
        {
            if (!inGrid(c)) return SeaLevel;
            float4 s = SrcState.Load(int3(c, 0));
            return s.x + s.y;
        }

        float fluxAt(int2 c, int channel)
        {
            if (!inGrid(c)) return 0.0;
            return SrcFlux.Load(int3(c, 0))[channel];
        }

        float baseShape(float2 p)
        {
            float2 q = p - 0.5;

            if (Land == 1)          // Ridge: a long spine, drained on both flanks
            {
                float d = abs(q.y - q.x * 0.34 + 0.19 * fbm(float2(p.x * 2.2, Seed), 4) - 0.09);
                float spine = smoothstep(0.40, 0.02, d) * 96.0;
                return max(spine * lerp(0.50, 1.0, fbm(p * 2.6 + Seed * 3.0, 6))
                           + (0.62 - (p.x * 0.55 + p.y * 0.30)) * 40.0, 0.0);
            }
            if (Land == 2)          // Basin: a high rim with nowhere for water to go but inward
            {
                float r = length(q) * 2.0;
                float bowl = smoothstep(1.12, 0.76, r) * smoothstep(0.10, 0.56, r);
                return bowl * 104.0 * lerp(0.55, 1.0, fbm(p * 3.1 + Seed * 5.0, 6)) + 10.0;
            }

            // Plateau: highlands whose shape comes from the rock, plus one broad
            // regional fall that says where the sea is. No radial term anywhere —
            // a symmetric land can only ever make a sunburst, and a fall along a
            // grid axis only makes parallel scratches down the pixels.
            float mass = pow(fbm(p * 1.9 + Seed * 7.0, 7), 1.35) * 118.0;
            float fall = (0.80 - (p.x * 0.66 + p.y * 0.75)) * 78.0;
            return max(mass + fall, 0.0);
        }

        // ---------------------------------------------------------------- init

        [numthreads(16, 16, 1)]
        void InitCS(uint3 id : SV_DispatchThreadID)
        {
            float2 p = (id.xy + 0.5) / GridN;
            float shape = baseShape(p);
            float rough = (fbm(p * 5.1 + Seed * 11.0, 7) - 0.5) * 30.0;
            float fine = (fbm(p * 21.0 + Seed, 4) - 0.5) * 3.5;
            float h = max(shape + rough * saturate(shape / 30.0) + fine, 0.0);

            DstState[id.xy] = float4(h, 0.0, 0.0, 0.0);
            RefH[id.xy] = h;
        }

        // ------------------------------------------------------- rain + uplift

        [numthreads(16, 16, 1)]
        void RainCS(uint3 id : SV_DispatchThreadID)
        {
            float4 s = SrcState.Load(int3(id.xy, 0));
            float2 p = (id.xy + 0.5) / GridN;

            float2 d = p - float2(StormX, StormY);
            float storm = exp(-dot(d, d) * 22.0);
            s.y += Rain * (0.10 + 2.4 * storm) * Dt;

            // The land keeps rising, so the cutting never finishes.
            float lift = Uplift * Dt * saturate(baseShape(p) / 60.0);
            s.x += lift;
            RefH[id.xy] = RefH[id.xy] + lift;

            // Anything lower than the sea is under it.
            s.y = max(s.y, max(SeaLevel - s.x, 0.0));

            DstState[id.xy] = s;
        }

        // -------------------------------------------------------------- flux
        //
        // Virtual pipes between neighbouring columns.  Flux accumulates, so water
        // that is already moving keeps moving; that momentum is what lets a
        // channel hold its course instead of re-deciding every step.

        [numthreads(16, 16, 1)]
        void FluxCS(uint3 id : SV_DispatchThreadID)
        {
            int2 c = int2(id.xy);
            float4 s = SrcState.Load(int3(c, 0));
            float here = s.x + s.y;

            float4 f = SrcFlux.Load(int3(c, 0));
            float4 dh = float4(
                here - surfaceOutside(c + int2(-1, 0)),
                here - surfaceOutside(c + int2( 1, 0)),
                here - surfaceOutside(c + int2( 0,-1)),
                here - surfaceOutside(c + int2( 0, 1)));

            f = max(0.0, f * 0.94 + Dt * GRAV * dh);

            // Never let a column give away more water than it has.
            float total = f.x + f.y + f.z + f.w;
            if (total > 1e-7)
            {
                float k = min(1.0, s.y / (total * Dt));
                f *= k;
            }

            DstFlux[id.xy] = f;
        }

        // ------------------------------------------------------ water + speed

        [numthreads(16, 16, 1)]
        void WaterCS(uint3 id : SV_DispatchThreadID)
        {
            int2 c = int2(id.xy);
            float4 s = SrcState.Load(int3(c, 0));
            float4 f = SrcFlux.Load(int3(c, 0));

            float inL = fluxAt(c + int2(-1, 0), 1);
            float inR = fluxAt(c + int2( 1, 0), 0);
            float inU = fluxAt(c + int2( 0,-1), 3);
            float inD = fluxAt(c + int2( 0, 1), 2);

            float w0 = s.y;
            float dV = Dt * ((inL + inR + inU + inD) - (f.x + f.y + f.z + f.w));
            float w1 = max(0.0, w0 + dV);

            // Speed is flux divided by depth, so a film of water thin enough to be
            // meaningless divides by almost nothing and comes out moving at the
            // clamp.  That is how a trickle ends up cutting like a river, and
            // always along a grid axis, because a pipe model has only two.  The
            // floor here is the depth below which we decline to believe in speed.
            float dbar = max(0.5 * (w0 + w1), 0.055);
            float2 v = float2((inL - f.x + f.y - inR), (inU - f.z + f.w - inD)) * 0.5 / dbar;
            v = clamp(v, -18.0, 18.0);

            s.y = w1;
            DstState[id.xy] = s;
            DstVel[id.xy] = v;
        }

        // --------------------------------------------------- erode / deposit

        [numthreads(16, 16, 1)]
        void ErodeCS(uint3 id : SV_DispatchThreadID)
        {
            int2 c = int2(id.xy);
            float4 s = SrcState.Load(int3(c, 0));
            float2 v = SrcVel.Load(int3(c, 0));
            float2 p = (id.xy + 0.5) / GridN;

            float hl = stateAt(c + int2(-1, 0)).x;
            float hr = stateAt(c + int2( 1, 0)).x;
            float hu = stateAt(c + int2( 0,-1)).x;
            float hd = stateAt(c + int2( 0, 1)).x;
            float3 nrm = normalize(float3(hl - hr, hu - hd, 2.0));
            float tilt = max(sqrt(saturate(1.0 - nrm.z * nrm.z)), 0.055);

            float speed = min(length(v), 9.0);
            // Deep still water carries nothing, and neither does a wet film. The
            // work is done by fast shallow flow that has actually gathered.
            float shallow = smoothstep(0.020, 0.090, s.y) * saturate(1.4 - s.y * 1.6);
            float cap = Capacity * tilt * speed * shallow;

            if (cap > s.z)
            {
                // Nothing cuts below base level; there is only so much rock to take.
                float amt = min(min(Erode * (cap - s.z) / hardness(p, s.x), 0.045), max(s.x, 0.0));
                s.x -= amt;
                s.z += amt;
            }
            else
            {
                float amt = min(Deposit * (s.z - cap), s.z);
                s.x += amt;
                s.z -= amt;
            }

            // Water can only hold so much. Left unbounded, a cell accumulates load
            // without limit and then meets deep water, where its capacity falls to
            // nothing, and puts the whole of it down in one place as a tower.
            s.z = min(s.z, 2.5);

            // The land's record of the water: raised wherever it actually runs — not
            // merely where it is damp, or everything would be remembered and nothing
            // recalled — and let go of slowly enough that courses the river has
            // abandoned are still legible long after it has left them.
            float flow = saturate(speed * s.y * 5.0);
            s.w = max(s.w * (1.0 - MemDecay * Dt), flow);

            DstState[id.xy] = s;
        }

        // ------------------------------- transport, evaporation, slope failure

        [numthreads(16, 16, 1)]
        void AdvectCS(uint3 id : SV_DispatchThreadID)
        {
            int2 c = int2(id.xy);
            float4 s = SrcState.Load(int3(c, 0));
            float2 v = SrcVel.Load(int3(c, 0));
            float2 p = (id.xy + 0.5) / GridN;

            // Carry the suspended load downstream.  Filtered by hand, because
            // D3D11 does not promise linear filtering of 128-bit float textures.
            float2 back = float2(id.xy) - v * Dt;
            float2 bi = floor(back);
            float2 bf = back - bi;
            int2 b0 = int2(bi);
            float s00 = stateAt(b0).z;
            float s10 = stateAt(b0 + int2(1, 0)).z;
            float s01 = stateAt(b0 + int2(0, 1)).z;
            float s11 = stateAt(b0 + int2(1, 1)).z;
            s.z = lerp(lerp(s00, s10, bf.x), lerp(s01, s11, bf.x), bf.y);

            s.y = max(0.0, s.y * (1.0 - Evap * Dt));

            // Talus: no slope stands steeper than its rock will hold, so oversteep
            // faces shed material downhill.  This is what turns a cut into a cliff
            // with a skirt of debris rather than a knife edge.
            //
            // Creep is the quieter half, and the half that matters more here: rock
            // and soil move downhill everywhere, all the time, however gentle the
            // slope.  Without it, water scratches rills one cell wide and then
            // sharpens them forever, because nothing in the model ever blunts
            // anything.  Creep is why land has valleys and not scratches.
            //
            // It has a second job.  A pipe model can only move water along the two
            // grid axes, so on a smooth slope the flow locks onto whichever axis is
            // steeper and cuts a rill straight down the pixels.  Creep is the one
            // term here that can be made isotropic, so it is given the diagonals
            // too and asked to argue with the grid on the land's behalf.
            float hc = s.x;
            float rest = lerp(0.22, 0.95, rockGrade(p, hc));
            float give = 0.0;
            float take = 0.0;
            float around = 0.0;
            float aroundZ = 0.0;
            float aroundW = 0.0;
            int2 offs[4] = { int2(-1, 0), int2(1, 0), int2(0, -1), int2(0, 1) };
            [unroll] for (int k = 0; k < 4; k++)
            {
                float4 n = stateAt(c + offs[k]);
                around += n.x * 0.20;
                aroundZ += n.z * 0.20;
                aroundW += n.y * 0.20;
                give += max(0.0, (hc - n.x) - rest);
                take += max(0.0, (n.x - hc) - rest);
            }
            int2 diag[4] = { int2(-1, -1), int2(1, -1), int2(-1, 1), int2(1, 1) };
            [unroll] for (int k2 = 0; k2 < 4; k2++)
            {
                float4 n = stateAt(c + diag[k2]);
                around += n.x * 0.05;
                aroundZ += n.z * 0.05;
                aroundW += n.y * 0.05;
            }

            // Load spreads sideways as well as travelling. Without this the
            // suspended rock runs in single-cell threads along whichever grid axis
            // the flow has locked onto, and every one of them builds a ridge.
            s.z = lerp(s.z, aroundZ, 0.34);

            // And so does the water. A pipe model exchanges volume between columns
            // but never momentum between neighbouring streams, so nothing in it
            // objects to a river one cell wide running straight down the pixels.
            // Real water leans on the water beside it. This is that lean, and it is
            // isotropic on purpose, because the grid is not.
            s.y = lerp(s.y, aroundW, 0.18);

            s.x = max(hc + (take - give) * Talus * 0.25 + (around - hc) * Creep, 0.0);

            DstState[id.xy] = s;
        }

        // -------------------------------------------------------------- palette

        void rockColours(uint mode, out float3 soft, out float3 mid, out float3 hard, out float3 water)
        {
            if (mode == 1)        // Ash
            {
                soft  = float3(0.15, 0.15, 0.18);
                mid   = float3(0.30, 0.31, 0.35);
                hard  = float3(0.55, 0.57, 0.62);
                water = float3(0.30, 0.55, 0.72);
            }
            else if (mode == 2)   // Bone
            {
                soft  = float3(0.44, 0.40, 0.33);
                mid   = float3(0.65, 0.60, 0.50);
                hard  = float3(0.86, 0.83, 0.74);
                water = float3(0.34, 0.52, 0.58);
            }
            else if (mode == 3)   // Ink
            {
                soft  = float3(0.07, 0.08, 0.12);
                mid   = float3(0.19, 0.21, 0.29);
                hard  = float3(0.44, 0.48, 0.58);
                water = float3(0.55, 0.66, 0.85);
            }
            else                  // Canyon
            {
                soft  = float3(0.31, 0.16, 0.12);
                mid   = float3(0.53, 0.29, 0.18);
                hard  = float3(0.74, 0.56, 0.37);
                water = float3(0.24, 0.46, 0.55);
            }
        }

        float3 strataColour(float2 p, float h)
        {
            float3 soft, mid, hard, water;
            rockColours(Palette, soft, mid, hard, water);

            float g = rockGrade(p, h);
            float3 c = g < 0.5 ? lerp(soft, mid, g * 2.0) : lerp(mid, hard, (g - 0.5) * 2.0);

            // A thin shadow line along every bedding plane, the way a weathered
            // face shows its own edges.
            float z = layerZ(p, h);
            float e = frac(z);
            float seam = smoothstep(0.0, 0.10, e) * smoothstep(1.0, 0.90, e);
            return c * lerp(0.80, 1.0, seam);
        }

        // --------------------------------------------------------------- render

        struct FSOut { float4 pos : SV_Position; float2 uv : TEXCOORD0; };

        FSOut FullscreenVS(uint vid : SV_VertexID)
        {
            FSOut o;
            o.uv = float2((vid << 1) & 2, vid & 2);
            o.pos = float4(o.uv * float2(2, -2) + float2(-1, 1), 0, 1);
            return o;
        }

        float heightAt(float2 uv)
        {
            return SrcState.SampleLevel(Samp, uv, 0).x;
        }

        // How open the sky is above each point. Taking a horizon MAX along a few
        // rays is the textbook method and it is wrong here: with a handful of
        // directions every tall feature fires visible rays across the land, and
        // any ray that lands on a grid axis fires a hard one. Averaging the local
        // relief instead costs the same and casts nothing.
        float openness(float2 uv, float h, float texel)
        {
            float sum = 0.0, wsum = 0.0;
            [unroll] for (int i = 0; i < 8; i++)
            {
                float a = (i + 0.5) * 0.7853981634;     // 45 degrees apart, and none of them axial
                float2 dir = float2(cos(a), sin(a));
                [unroll] for (int j = 1; j <= 3; j++)
                {
                    float d = j * 3.5 * texel;
                    float w = 1.0 / j;
                    sum += (h - heightAt(uv + dir * d)) / (d * GridN) * w;
                    wsum += w;
                }
            }
            return saturate(0.52 + sum / wsum * 1.15);
        }

        // The water surface, read a little wider than one cell. A column model
        // holds its depth per cell and neighbouring cells can disagree; the sheet
        // of water they add up to does not have that seam in it.
        float waterAt(float2 uv, float texel)
        {
            float t = texel * 1.4;
            float w = SrcState.SampleLevel(Samp, uv, 0).y * 0.36;
            w += SrcState.SampleLevel(Samp, uv + float2( t,  t), 0).y * 0.16;
            w += SrcState.SampleLevel(Samp, uv + float2(-t,  t), 0).y * 0.16;
            w += SrcState.SampleLevel(Samp, uv + float2( t, -t), 0).y * 0.16;
            w += SrcState.SampleLevel(Samp, uv + float2(-t, -t), 0).y * 0.16;
            return w;
        }

        float4 RenderPS(FSOut i) : SV_Target
        {
            // The land is a square plate hung in the room, not a fill.
            float2 fit = float2(max(1.0, Res.x / Res.y), max(1.0, Res.y / Res.x));
            float2 uv = (i.uv - 0.5) * fit * 1.02 + 0.5;

            float3 surround = float3(0.020, 0.019, 0.024);
            if (uv.x < 0.0 || uv.y < 0.0 || uv.x > 1.0 || uv.y > 1.0)
                return float4(surround, 1.0);

            float texel = 1.0 / GridN;
            float4 s = SrcState.SampleLevel(Samp, uv, 0);
            float2 vel = SrcVel.SampleLevel(Samp, uv, 0);
            float ref0 = SrcRef.SampleLevel(Samp, uv, 0);
            float h = s.x;

            float vs = Relief * 1.7;
            float hl = heightAt(uv - float2(texel, 0));
            float hr = heightAt(uv + float2(texel, 0));
            float hu = heightAt(uv - float2(0, texel));
            float hd = heightAt(uv + float2(0, texel));
            float3 nrm = normalize(float3((hl - hr) * vs, (hu - hd) * vs, 2.0));

            float3 sun = normalize(float3(cos(SunAz), sin(SunAz), 0.62));
            float lam = saturate(dot(nrm, sun));
            float sky = 0.5 + 0.5 * nrm.z;
            float ao = openness(uv, h, texel);

            float3 rock = strataColour(uv, h);
            float3 col;

            if (Reading == 1)
            {
                // Strata: the rock's own memory, read flat like a geological map.
                col = rock * (0.72 + 0.42 * lam);
            }
            else if (Reading == 2)
            {
                // Memory: everywhere the water has ever run, including the courses
                // it has since abandoned.
                float m = saturate(s.w);
                float3 dark = rock * 0.10 * (0.4 + 0.6 * ao);
                float3 trace = lerp(float3(0.10, 0.22, 0.42), float3(0.85, 0.95, 1.0), pow(m, 0.55));
                col = dark + trace * pow(m, 1.35) * 1.9;
            }
            else if (Reading == 3)
            {
                // Cut: how much rock this place has lost, measured against the
                // surface the land would have had if it had never rained.
                float cut = saturate((ref0 - h) / 90.0);
                float3 heat = lerp(float3(0.04, 0.05, 0.09), float3(0.95, 0.42, 0.12), pow(cut, 0.6));
                heat = lerp(heat, float3(1.0, 0.96, 0.80), smoothstep(0.65, 1.0, cut));
                col = heat * (0.55 + 0.75 * lam) * lerp(0.55, 1.0, ao);
            }
            else
            {
                float3 skyLight = float3(0.30, 0.36, 0.48);
                float3 sunLight = float3(1.20, 1.02, 0.82);
                col = rock * (skyLight * sky * ao * 0.55 + sunLight * lam * lerp(0.35, 1.0, ao));

                // A whisper of the abandoned channels, damp in the shade.
                col += rock * saturate(s.w) * 0.05;

                // The waterline. It is worth marking because it moves: everything
                // above it is being taken apart and everything below is being
                // buried, and which of those a place is doing changes with the sea.
                float3 soft2, mid2, hard2, wtint;
                rockColours(Palette, soft2, mid2, hard2, wtint);
                float band = smoothstep(1.8, 0.0, abs(h - SeaLevel));
                col += band * wtint * 0.30 * lerp(0.4, 1.0, ao);
            }

            if (Reading == 0 || Reading == 2)
            {
                float3 soft, mid, hard, wcol;
                rockColours(Palette, soft, mid, hard, wcol);

                float w = waterAt(uv, texel);
                float cover = saturate((w - 0.012) * 22.0);
                if (cover > 0.001)
                {
                    float speed = length(vel);
                    float sea = saturate((SeaLevel - h) * 0.9);   // 0 river, 1 open water
                    float3 body = lerp(wcol * 1.35, wcol * 0.34, saturate(w * 9.0));
                    float foam = saturate(speed * 0.10 - 0.30) * (1.0 - sea);

                    // The surface of the water, sloped in BOTH directions. Leaving
                    // one of them at zero gives every column the same highlight all
                    // the way down, which the eye reads as rain on the lens.
                    float2 e = float2(texel, 0.0);
                    float wl = heightAt(uv - e.xy) + waterAt(uv - e.xy, texel);
                    float wr = heightAt(uv + e.xy) + waterAt(uv + e.xy, texel);
                    float wt = heightAt(uv - e.yx) + waterAt(uv - e.yx, texel);
                    float wb = heightAt(uv + e.yx) + waterAt(uv + e.yx, texel);
                    float3 wn = normalize(float3((wl - wr) * vs * 2.0, (wt - wb) * vs * 2.0, 2.0));
                    float fres = pow(1.0 - saturate(wn.z), 3.0);
                    float glint = pow(saturate(dot(reflect(-sun, wn), float3(0, 0, 1))), 24.0);

                    col = lerp(col, body * (0.55 + 0.9 * lam), cover * 0.80);
                    col += foam * cover * float3(0.9, 0.95, 1.0) * 0.8;
                    col += (fres * 0.55 + glint * 0.9) * cover * float3(0.35, 0.45, 0.60);
                }
            }

            return float4(max(col, 0.0), 1.0);
        }

        // ----------------------------------------------------------- post chain

        float4 BrightPS(FSOut i) : SV_Target
        {
            float3 c = max(Post0.SampleLevel(Samp, i.uv, 0).rgb, 0.0);
            float luma = max(c.r, max(c.g, c.b));
            float knee = smoothstep(BloomThreshold, BloomThreshold * 2.0 + 0.001, luma);
            return float4(c * knee, 1.0);
        }

        float3 blur13(float2 uv, float2 dir)
        {
            float3 sum = Post0.SampleLevel(Samp, uv, 0).rgb * 0.2270270270;
            float2 o1 = dir * 1.3846153846, o2 = dir * 3.2307692308;
            sum += Post0.SampleLevel(Samp, uv + o1, 0).rgb * 0.3162162162;
            sum += Post0.SampleLevel(Samp, uv - o1, 0).rgb * 0.3162162162;
            sum += Post0.SampleLevel(Samp, uv + o2, 0).rgb * 0.0702702703;
            sum += Post0.SampleLevel(Samp, uv - o2, 0).rgb * 0.0702702703;
            return sum;
        }

        float4 BlurHPS(FSOut i) : SV_Target { float2 t = 2.0 / Res; return float4(blur13(i.uv, float2(t.x, 0)), 1.0); }
        float4 BlurVPS(FSOut i) : SV_Target { float2 t = 2.0 / Res; return float4(blur13(i.uv, float2(0, t.y)), 1.0); }

        float4 TonemapPS(FSOut i) : SV_Target
        {
            float3 acc = max(Post0.SampleLevel(Samp, i.uv, 0).rgb, 0.0);
            float3 bloom = max(Post1.SampleLevel(Samp, i.uv, 0).rgb, 0.0);
            float3 hdr = (acc + bloom * BloomStrength) * Exposure;
            float3 mapped = 1.0 - exp(-hdr);
            mapped = pow(max(mapped, 0.0), 1.0 / 2.2);
            float2 q = i.uv - 0.5;
            float vig = smoothstep(1.05, 0.40, length(q));
            mapped *= lerp(0.80, 1.0, vig);
            return float4(mapped, 1.0);
        }
        """;
}
