using System.Numerics;
using Kallista.Canvas;
using Kallista.Gpu;
using Silk.NET.Core.Native;
using Silk.NET.Direct3D11;
using Silk.NET.DXGI;

namespace Kallista.Exhibits.GpuPhysarumWorlds;

/// <summary>
/// Physarum on a world. The slime-mold agent simulation runs in a square,
/// toroidal UV trail texture (sense → steer → move → deposit, then diffuse and
/// decay), and a 3D pass drapes a parametric surface S(u,v) — torus, sphere,
/// trefoil knot, Klein bottle — over that trail, drawn as pure additive light.
/// The result is a self-organizing network wrapped around a turning body you can
/// grab and spin. Simulation and image both stay resident on the GPU.
/// </summary>
public sealed unsafe class GpuPhysarumWorldsSketch : IGpuSketch, IConfigurableSketch, IPointerSketch
{
    private const int MaxAgents = 2_000_000;
    private const int ThreadGroupSize = 256;
    private const int TrailSize = 2048;   // square, toroidal UV trail
    private const int GridN = 256;
    private const int GridW = GridN + 1;
    private const float Deg = MathF.PI / 180f;

    private static readonly string[] ShapeNames = { "Torus", "Sphere", "Trefoil", "Klein" };
    private static readonly string[] ColorModeNames = { "Amber", "Ice", "Spectrum", "Viridian" };

    public string Title => "Kallista · Physarum Worlds";

    private int _shapeMode;
    private int _colorMode;
    private bool _restart;

    // Physarum parameters.
    private int _activeCount = 1_000_000;
    private float _sensorAngle = 22.5f * Deg;
    private float _sensorDist = 9f;
    private float _turnAngle = 30f * Deg;
    private float _step = 1.0f;
    private float _decay = 4.0f;
    private float _deposit = 1.0f;
    private float _exposure = 1.0f;
    private float _tumbleRate = 0.6f;

    // Camera orientation (quaternion) + arcball state.
    private Quaternion _orientation = Quaternion.Identity;
    private bool _tumbleActive = true;
    private bool _dragging;
    private float _idleSeconds;
    private Vector3 _dragStartVec;
    private Quaternion _dragStartOrient = Quaternion.Identity;
    private const float ResumeTumbleAfterSeconds = 60f;

    private readonly Random _rng = new();

    private ComPtr<ID3D11Device> _device;
    private ComPtr<ID3D11DeviceContext> _context;

    private ComPtr<ID3D11ComputeShader> _agentCs;
    private ComPtr<ID3D11VertexShader> _fullscreenVs;
    private ComPtr<ID3D11VertexShader> _splatVs;
    private ComPtr<ID3D11VertexShader> _surfaceVs;
    private ComPtr<ID3D11PixelShader> _diffusePs;
    private ComPtr<ID3D11PixelShader> _splatPs;
    private ComPtr<ID3D11PixelShader> _surfacePs;
    private ComPtr<ID3D11PixelShader> _brightPs;
    private ComPtr<ID3D11PixelShader> _blurHPs;
    private ComPtr<ID3D11PixelShader> _blurVPs;
    private ComPtr<ID3D11PixelShader> _tonemapPs;

    private ComPtr<ID3D11Buffer> _agentBuffer;
    private ComPtr<ID3D11UnorderedAccessView> _agentUav;
    private ComPtr<ID3D11ShaderResourceView> _agentSrv;
    private ComPtr<ID3D11Buffer> _cb;
    private ComPtr<ID3D11Buffer> _indexBuffer;
    private int _indexCount;

    private ComPtr<ID3D11BlendState> _additiveBlend;
    private ComPtr<ID3D11RasterizerState> _noCull;
    private ComPtr<ID3D11SamplerState> _wrapSampler;
    private ComPtr<ID3D11SamplerState> _clampSampler;

    private ComPtr<ID3D11Texture2D> _trailTexA;
    private ComPtr<ID3D11RenderTargetView> _trailRtvA;
    private ComPtr<ID3D11ShaderResourceView> _trailSrvA;
    private ComPtr<ID3D11Texture2D> _trailTexB;
    private ComPtr<ID3D11RenderTargetView> _trailRtvB;
    private ComPtr<ID3D11ShaderResourceView> _trailSrvB;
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

    public IReadOnlyList<SketchOption> Options => new[]
    {
        new SketchOption { Name = "World", Choices = ShapeNames, DefaultIndex = 0, OnSelected = i => { _shapeMode = i; _restart = true; } },
        new SketchOption { Name = "Color", Choices = ColorModeNames, DefaultIndex = 0, OnSelected = i => _colorMode = i },
    };

    public IReadOnlyList<SketchSlider> Sliders => new[]
    {
        new SketchSlider { Name = "Agents", Min = 50_000, Max = MaxAgents, Default = 1_000_000, Steps = 195, Format = "#,0", OnChanged = v => _activeCount = (int)v },
        new SketchSlider { Name = "Sensor\u00b0", Min = 1, Max = 60, Default = 22.5, Format = "0.0", OnChanged = v => _sensorAngle = (float)v * Deg },
        new SketchSlider { Name = "Dist", Min = 1, Max = 30, Default = 9, Format = "0.0", OnChanged = v => _sensorDist = (float)v },
        new SketchSlider { Name = "Turn\u00b0", Min = 1, Max = 90, Default = 30, Format = "0.0", OnChanged = v => _turnAngle = (float)v * Deg },
        new SketchSlider { Name = "Speed", Min = 0.2, Max = 4, Default = 1.0, Format = "0.00", OnChanged = v => _step = (float)v },
        new SketchSlider { Name = "Decay", Min = 0.5, Max = 15, Default = 4.0, Format = "0.0", OnChanged = v => _decay = (float)v },
        new SketchSlider { Name = "Deposit", Min = 0.1, Max = 3, Default = 1.0, Format = "0.00", OnChanged = v => _deposit = (float)v },
        new SketchSlider { Name = "Exposure", Min = 0.2, Max = 3, Default = 1.0, Format = "0.00", OnChanged = v => _exposure = (float)v },
        new SketchSlider { Name = "Tumble", Min = 0, Max = 2, Default = 0.6, Format = "0.00", OnChanged = v => _tumbleRate = (float)v },
    };

    private struct SimParams
    {
        public Vector2 TrailRes;
        public float Time;
        public float Dt;
        public uint AgentCount;
        public float SensorAngle;
        public float SensorDist;
        public float TurnAngle;
        public float StepSize;
        public float DecayRate;
        public float DepositAmount;
        public float TrailGain;
        public float Exposure;
        public float BloomStrength;
        public float BloomThreshold;
        public float SurfaceScale;
        public uint ShapeMode;
        public uint ColorMode;
        public Vector2 ScreenRes;
        public Matrix4x4 Mvp;
    }

    private struct Agent
    {
        public Vector2 Pos;
        public float Heading;
        public float Pad;
    }

    public void Initialize(GpuContext ctx)
    {
        _device = ctx.Device;
        _context = ctx.Context;

        CompileShaders(ctx);
        CreateAgentBuffer();
        CreateConstantBuffer();
        CreateStates();
        CreateIndexBuffer();
        CreateTrailTextures();
        CreateSizedResources(ctx);
    }

    private void CompileShaders(GpuContext ctx)
    {
        byte[] cs = ctx.Compile(ShaderSource, "AgentCS", "cs_5_0");
        byte[] fsVs = ctx.Compile(ShaderSource, "FullscreenVS", "vs_5_0");
        byte[] splatVs = ctx.Compile(ShaderSource, "SplatVS", "vs_5_0");
        byte[] surfaceVs = ctx.Compile(ShaderSource, "SurfaceVS", "vs_5_0");
        byte[] diffusePs = ctx.Compile(ShaderSource, "DiffusePS", "ps_5_0");
        byte[] splatPs = ctx.Compile(ShaderSource, "SplatPS", "ps_5_0");
        byte[] surfacePs = ctx.Compile(ShaderSource, "SurfacePS", "ps_5_0");
        byte[] brightPs = ctx.Compile(ShaderSource, "BrightPS", "ps_5_0");
        byte[] blurHPs = ctx.Compile(ShaderSource, "BlurHPS", "ps_5_0");
        byte[] blurVPs = ctx.Compile(ShaderSource, "BlurVPS", "ps_5_0");
        byte[] tmPs = ctx.Compile(ShaderSource, "TonemapPS", "ps_5_0");

        fixed (byte* p = cs)
            SilkMarshal.ThrowHResult(_device.CreateComputeShader(p, (nuint)cs.Length, (ID3D11ClassLinkage*)null, _agentCs.GetAddressOf()));
        fixed (byte* p = fsVs)
            SilkMarshal.ThrowHResult(_device.CreateVertexShader(p, (nuint)fsVs.Length, (ID3D11ClassLinkage*)null, _fullscreenVs.GetAddressOf()));
        fixed (byte* p = splatVs)
            SilkMarshal.ThrowHResult(_device.CreateVertexShader(p, (nuint)splatVs.Length, (ID3D11ClassLinkage*)null, _splatVs.GetAddressOf()));
        fixed (byte* p = surfaceVs)
            SilkMarshal.ThrowHResult(_device.CreateVertexShader(p, (nuint)surfaceVs.Length, (ID3D11ClassLinkage*)null, _surfaceVs.GetAddressOf()));
        fixed (byte* p = diffusePs)
            SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)diffusePs.Length, (ID3D11ClassLinkage*)null, _diffusePs.GetAddressOf()));
        fixed (byte* p = splatPs)
            SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)splatPs.Length, (ID3D11ClassLinkage*)null, _splatPs.GetAddressOf()));
        fixed (byte* p = surfacePs)
            SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)surfacePs.Length, (ID3D11ClassLinkage*)null, _surfacePs.GetAddressOf()));
        fixed (byte* p = brightPs)
            SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)brightPs.Length, (ID3D11ClassLinkage*)null, _brightPs.GetAddressOf()));
        fixed (byte* p = blurHPs)
            SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)blurHPs.Length, (ID3D11ClassLinkage*)null, _blurHPs.GetAddressOf()));
        fixed (byte* p = blurVPs)
            SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)blurVPs.Length, (ID3D11ClassLinkage*)null, _blurVPs.GetAddressOf()));
        fixed (byte* p = tmPs)
            SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)tmPs.Length, (ID3D11ClassLinkage*)null, _tonemapPs.GetAddressOf()));
    }

    private void CreateAgentBuffer()
    {
        _agentSrv.Dispose(); _agentSrv = default;
        _agentUav.Dispose(); _agentUav = default;
        _agentBuffer.Dispose(); _agentBuffer = default;

        var agents = new Agent[MaxAgents];
        for (int i = 0; i < MaxAgents; i++)
        {
            agents[i] = new Agent
            {
                Pos = new Vector2((float)(_rng.NextDouble() * TrailSize), (float)(_rng.NextDouble() * TrailSize)),
                Heading = (float)(_rng.NextDouble() * Math.Tau),
                Pad = 0,
            };
        }

        var desc = new BufferDesc
        {
            ByteWidth = (uint)(MaxAgents * sizeof(Agent)),
            Usage = Usage.Default,
            BindFlags = (uint)(BindFlag.ShaderResource | BindFlag.UnorderedAccess),
            MiscFlags = (uint)ResourceMiscFlag.BufferStructured,
            StructureByteStride = (uint)sizeof(Agent),
        };
        fixed (Agent* pData = agents)
        {
            var init = new SubresourceData { PSysMem = pData };
            SilkMarshal.ThrowHResult(_device.CreateBuffer(&desc, &init, _agentBuffer.GetAddressOf()));
        }

        var uav = new UnorderedAccessViewDesc { Format = Format.FormatUnknown, ViewDimension = UavDimension.Buffer };
        uav.Anonymous.Buffer = new BufferUav { FirstElement = 0, NumElements = MaxAgents, Flags = 0 };
        SilkMarshal.ThrowHResult(_device.CreateUnorderedAccessView((ID3D11Resource*)_agentBuffer.Handle, &uav, _agentUav.GetAddressOf()));

        var srv = new ShaderResourceViewDesc { Format = Format.FormatUnknown, ViewDimension = D3DSrvDimension.D3D11SrvDimensionBuffer };
        srv.Anonymous.Buffer = new BufferSrv { FirstElement = 0, NumElements = MaxAgents };
        SilkMarshal.ThrowHResult(_device.CreateShaderResourceView((ID3D11Resource*)_agentBuffer.Handle, &srv, _agentSrv.GetAddressOf()));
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

    private void CreateStates()
    {
        var additive = new BlendDesc();
        additive.RenderTarget[0].BlendEnable = 1;
        additive.RenderTarget[0].SrcBlend = Blend.One;
        additive.RenderTarget[0].DestBlend = Blend.One;
        additive.RenderTarget[0].BlendOp = BlendOp.Add;
        additive.RenderTarget[0].SrcBlendAlpha = Blend.One;
        additive.RenderTarget[0].DestBlendAlpha = Blend.One;
        additive.RenderTarget[0].BlendOpAlpha = BlendOp.Add;
        additive.RenderTarget[0].RenderTargetWriteMask = (byte)ColorWriteEnable.All;
        SilkMarshal.ThrowHResult(_device.CreateBlendState(&additive, _additiveBlend.GetAddressOf()));

        var raster = new RasterizerDesc { FillMode = FillMode.Solid, CullMode = CullMode.None, DepthClipEnable = 1 };
        SilkMarshal.ThrowHResult(_device.CreateRasterizerState(&raster, _noCull.GetAddressOf()));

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

    private void CreateIndexBuffer()
    {
        var indices = new uint[GridN * GridN * 6];
        int k = 0;
        for (int y = 0; y < GridN; y++)
        {
            for (int x = 0; x < GridN; x++)
            {
                uint i0 = (uint)(y * GridW + x);
                uint i1 = i0 + 1;
                uint i2 = (uint)((y + 1) * GridW + x);
                uint i3 = i2 + 1;
                indices[k++] = i0; indices[k++] = i2; indices[k++] = i1;
                indices[k++] = i1; indices[k++] = i2; indices[k++] = i3;
            }
        }
        _indexCount = indices.Length;

        var desc = new BufferDesc
        {
            ByteWidth = (uint)(indices.Length * sizeof(uint)),
            Usage = Usage.Immutable,
            BindFlags = (uint)BindFlag.IndexBuffer,
        };
        fixed (uint* pIdx = indices)
        {
            var init = new SubresourceData { PSysMem = pIdx };
            SilkMarshal.ThrowHResult(_device.CreateBuffer(&desc, &init, _indexBuffer.GetAddressOf()));
        }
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

    private void CreateTrailTextures()
    {
        _trailTexA = CreateTarget(TrailSize, TrailSize, Format.FormatR16Float, out _trailRtvA, out _trailSrvA);
        _trailTexB = CreateTarget(TrailSize, TrailSize, Format.FormatR16Float, out _trailRtvB, out _trailSrvB);
        _readIsA = true;
        ClearTrails();
    }

    private void ClearTrails()
    {
        float* black = stackalloc float[4] { 0, 0, 0, 0 };
        _context.ClearRenderTargetView(_trailRtvA, black);
        _context.ClearRenderTargetView(_trailRtvB, black);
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
        if (_restart)
        {
            CreateAgentBuffer();
            ClearTrails();
            _restart = false;
        }

        UpdateConstants(ctx, frame);

        ID3D11Buffer* cb = _cb.Handle;
        _context.CSSetConstantBuffers(0, 1, &cb);
        _context.VSSetConstantBuffers(0, 1, &cb);
        _context.PSSetConstantBuffers(0, 1, &cb);
        _context.RSSetState(_noCull);

        ID3D11ShaderResourceView* trailRead = _readIsA ? _trailSrvA.Handle : _trailSrvB.Handle;
        ID3D11RenderTargetView* trailWriteRtv = _readIsA ? _trailRtvB.Handle : _trailRtvA.Handle;
        ID3D11ShaderResourceView* trailWriteSrv = _readIsA ? _trailSrvB.Handle : _trailSrvA.Handle;

        StepAgents(trailRead);

        SetViewport(TrailSize, TrailSize);
        DiffuseDecay(trailWriteRtv, trailRead);
        Deposit(trailWriteRtv);

        SetViewport(ctx.Width, ctx.Height);
        RenderSurface(trailWriteSrv);

        Bloom();
        SetViewport(ctx.Width, ctx.Height);
        Composite(ctx);

        _readIsA = !_readIsA;
    }

    private void UpdateConstants(GpuContext ctx, FrameInfo frame)
    {
        float t = (float)frame.TotalSeconds;
        float dt = (float)Math.Clamp(frame.DeltaSeconds, 0, 1.0 / 20);
        float aspect = ctx.Height > 0 ? (float)ctx.Width / ctx.Height : 1f;

        if (!_dragging)
        {
            _idleSeconds += dt;
            if (_idleSeconds >= ResumeTumbleAfterSeconds)
                _tumbleActive = true;
        }
        if (_tumbleActive && !_dragging)
        {
            var rx = Quaternion.CreateFromAxisAngle(Vector3.UnitX, 0.17f * _tumbleRate * dt);
            var ry = Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.23f * _tumbleRate * dt);
            var rz = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.11f * _tumbleRate * dt);
            var dq = Quaternion.Concatenate(Quaternion.Concatenate(rx, ry), rz);
            _orientation = Quaternion.Normalize(Quaternion.Concatenate(_orientation, dq));
        }

        var model = Matrix4x4.CreateFromQuaternion(_orientation);
        var view = Matrix4x4.CreateLookAt(new Vector3(0, 0, 3.3f), Vector3.Zero, Vector3.UnitY);
        var proj = Matrix4x4.CreatePerspectiveFieldOfView(50f * MathF.PI / 180f, aspect, 0.1f, 100f);
        var mvp = model * view * proj;

        var sp = new SimParams
        {
            TrailRes = new Vector2(TrailSize, TrailSize),
            Time = t,
            Dt = dt,
            AgentCount = (uint)_activeCount,
            SensorAngle = _sensorAngle,
            SensorDist = _sensorDist,
            TurnAngle = _turnAngle,
            StepSize = _step,
            DecayRate = _decay,
            DepositAmount = _deposit,
            TrailGain = 0.12f,
            Exposure = _exposure,
            BloomStrength = 0.9f,
            BloomThreshold = 0.5f,
            SurfaceScale = 0.6f,
            ShapeMode = (uint)_shapeMode,
            ColorMode = (uint)_colorMode,
            ScreenRes = new Vector2(ctx.Width, ctx.Height),
            Mvp = mvp,
        };
        MappedSubresource mapped = default;
        SilkMarshal.ThrowHResult(_context.Map((ID3D11Resource*)_cb.Handle, 0, Map.WriteDiscard, 0, ref mapped));
        *(SimParams*)mapped.PData = sp;
        _context.Unmap((ID3D11Resource*)_cb.Handle, 0);
    }

    private void SetViewport(int w, int h)
    {
        var vp = new Viewport(0, 0, w, h, 0, 1);
        _context.RSSetViewports(1, &vp);
    }

    private void StepAgents(ID3D11ShaderResourceView* trailRead)
    {
        ID3D11UnorderedAccessView* uav = _agentUav.Handle;
        ID3D11SamplerState* samp = _wrapSampler.Handle;
        _context.CSSetShader(_agentCs, (ID3D11ClassInstance**)null, 0);
        _context.CSSetShaderResources(0, 1, &trailRead);
        _context.CSSetSamplers(0, 1, &samp);
        _context.CSSetUnorderedAccessViews(0, 1, &uav, (uint*)null);
        _context.Dispatch((uint)((_activeCount + ThreadGroupSize - 1) / ThreadGroupSize), 1, 1);

        ID3D11UnorderedAccessView* nullUav = null;
        ID3D11ShaderResourceView* nullSrv = null;
        _context.CSSetUnorderedAccessViews(0, 1, &nullUav, (uint*)null);
        _context.CSSetShaderResources(0, 1, &nullSrv);
        _context.CSSetShader((ID3D11ComputeShader*)null, (ID3D11ClassInstance**)null, 0);
    }

    private void DiffuseDecay(ID3D11RenderTargetView* target, ID3D11ShaderResourceView* source)
    {
        _context.OMSetBlendState((ID3D11BlendState*)null, (float*)null, 0xffffffff);
        _context.IASetInputLayout((ID3D11InputLayout*)null);
        _context.IASetPrimitiveTopology(D3DPrimitiveTopology.D3DPrimitiveTopologyTrianglelist);
        _context.VSSetShader(_fullscreenVs, (ID3D11ClassInstance**)null, 0);
        ID3D11SamplerState* samp = _wrapSampler.Handle;
        _context.PSSetSamplers(0, 1, &samp);
        FullscreenPass(_diffusePs, target, source);
    }

    private void Deposit(ID3D11RenderTargetView* target)
    {
        _context.OMSetRenderTargets(1, &target, (ID3D11DepthStencilView*)null);
        _context.OMSetBlendState(_additiveBlend, (float*)null, 0xffffffff);
        _context.IASetPrimitiveTopology(D3DPrimitiveTopology.D3DPrimitiveTopologyPointlist);
        _context.VSSetShader(_splatVs, (ID3D11ClassInstance**)null, 0);
        _context.PSSetShader(_splatPs, (ID3D11ClassInstance**)null, 0);

        ID3D11ShaderResourceView* srv = _agentSrv.Handle;
        _context.VSSetShaderResources(0, 1, &srv);
        _context.Draw((uint)_activeCount, 0);

        ID3D11ShaderResourceView* nullSrv = null;
        _context.VSSetShaderResources(0, 1, &nullSrv);
    }

    private void RenderSurface(ID3D11ShaderResourceView* trailSource)
    {
        float* black = stackalloc float[4] { 0, 0, 0, 0 };
        _context.ClearRenderTargetView(_screenRtv, black);

        ID3D11RenderTargetView* rtv = _screenRtv.Handle;
        _context.OMSetRenderTargets(1, &rtv, (ID3D11DepthStencilView*)null);
        _context.OMSetBlendState(_additiveBlend, (float*)null, 0xffffffff);
        _context.IASetInputLayout((ID3D11InputLayout*)null);
        _context.IASetPrimitiveTopology(D3DPrimitiveTopology.D3DPrimitiveTopologyTrianglelist);
        _context.IASetIndexBuffer(_indexBuffer, Format.FormatR32Uint, 0);
        _context.VSSetShader(_surfaceVs, (ID3D11ClassInstance**)null, 0);
        _context.PSSetShader(_surfacePs, (ID3D11ClassInstance**)null, 0);

        ID3D11ShaderResourceView* srv = trailSource;
        ID3D11SamplerState* samp = _wrapSampler.Handle;
        _context.PSSetShaderResources(0, 1, &srv);
        _context.PSSetSamplers(0, 1, &samp);
        _context.DrawIndexed((uint)_indexCount, 0, 0);

        ID3D11ShaderResourceView* nullSrv = null;
        _context.PSSetShaderResources(0, 1, &nullSrv);
    }

    private void Bloom()
    {
        SetViewport(_bloomWidth, _bloomHeight);
        _context.IASetPrimitiveTopology(D3DPrimitiveTopology.D3DPrimitiveTopologyTrianglelist);
        _context.OMSetBlendState((ID3D11BlendState*)null, (float*)null, 0xffffffff);
        _context.VSSetShader(_fullscreenVs, (ID3D11ClassInstance**)null, 0);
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
        _context.OMSetBlendState((ID3D11BlendState*)null, (float*)null, 0xffffffff);
        _context.IASetPrimitiveTopology(D3DPrimitiveTopology.D3DPrimitiveTopologyTrianglelist);
        _context.VSSetShader(_fullscreenVs, (ID3D11ClassInstance**)null, 0);
        _context.PSSetShader(_tonemapPs, (ID3D11ClassInstance**)null, 0);

        ID3D11ShaderResourceView* screen = _screenSrv.Handle;
        ID3D11ShaderResourceView* bloom = _bloomSrvA.Handle;
        ID3D11SamplerState* samp = _clampSampler.Handle;
        _context.PSSetShaderResources(0, 1, &screen);
        _context.PSSetShaderResources(1, 1, &bloom);
        _context.PSSetSamplers(0, 1, &samp);
        _context.Draw(3, 0);

        ID3D11ShaderResourceView* nullSrv = null;
        _context.PSSetShaderResources(0, 1, &nullSrv);
        _context.PSSetShaderResources(1, 1, &nullSrv);
    }

    // ---- Arcball ----
    public void PointerDown(float x, float y, int width, int height)
    {
        _dragging = true;
        _tumbleActive = false;
        _idleSeconds = 0;
        _dragStartVec = ArcballVector(x, y, width, height);
        _dragStartOrient = _orientation;
    }

    public void PointerDrag(float x, float y, int width, int height)
    {
        if (!_dragging)
            return;
        _idleSeconds = 0;
        Vector3 v = ArcballVector(x, y, width, height);
        Quaternion drag = RotationBetween(_dragStartVec, v);
        _orientation = Quaternion.Normalize(Quaternion.Concatenate(_dragStartOrient, drag));
    }

    public void PointerUp()
    {
        _dragging = false;
        _idleSeconds = 0;
    }

    private static Vector3 ArcballVector(float x, float y, int width, int height)
    {
        float nx = 2f * x / width - 1f;
        float ny = 1f - 2f * y / height;
        float d = nx * nx + ny * ny;
        if (d <= 1f)
            return new Vector3(nx, ny, MathF.Sqrt(1f - d));
        float inv = 1f / MathF.Sqrt(d);
        return new Vector3(nx * inv, ny * inv, 0f);
    }

    private static Quaternion RotationBetween(Vector3 a, Vector3 b)
    {
        Vector3 axis = Vector3.Cross(a, b);
        float len = axis.Length();
        if (len < 1e-6f)
            return Quaternion.Identity;
        float dot = Math.Clamp(Vector3.Dot(a, b), -1f, 1f);
        return Quaternion.CreateFromAxisAngle(axis / len, MathF.Acos(dot));
    }

    public void Dispose()
    {
        _bloomSrvB.Dispose(); _bloomRtvB.Dispose(); _bloomTexB.Dispose();
        _bloomSrvA.Dispose(); _bloomRtvA.Dispose(); _bloomTexA.Dispose();
        _screenSrv.Dispose(); _screenRtv.Dispose(); _screenTex.Dispose();
        _trailSrvB.Dispose(); _trailRtvB.Dispose(); _trailTexB.Dispose();
        _trailSrvA.Dispose(); _trailRtvA.Dispose(); _trailTexA.Dispose();
        _clampSampler.Dispose();
        _wrapSampler.Dispose();
        _noCull.Dispose();
        _additiveBlend.Dispose();
        _indexBuffer.Dispose();
        _cb.Dispose();
        _agentSrv.Dispose();
        _agentUav.Dispose();
        _agentBuffer.Dispose();
        _tonemapPs.Dispose();
        _blurVPs.Dispose();
        _blurHPs.Dispose();
        _brightPs.Dispose();
        _surfacePs.Dispose();
        _splatPs.Dispose();
        _diffusePs.Dispose();
        _surfaceVs.Dispose();
        _splatVs.Dispose();
        _fullscreenVs.Dispose();
        _agentCs.Dispose();
    }

    private const string ShaderSource = """
        cbuffer CB : register(b0)
        {
            float2 TrailRes;
            float Time;
            float Dt;
            uint AgentCount;
            float SensorAngle;
            float SensorDist;
            float TurnAngle;
            float StepSize;
            float DecayRate;
            float DepositAmount;
            float TrailGain;
            float Exposure;
            float BloomStrength;
            float BloomThreshold;
            float SurfaceScale;
            uint ShapeMode;
            uint ColorMode;
            float2 ScreenRes;
            row_major float4x4 Mvp;
        };

        struct Agent { float2 pos; float heading; float _p; };

        RWStructuredBuffer<Agent> AgentsRW : register(u0);
        StructuredBuffer<Agent> Agents : register(t0);
        Texture2D Tex0 : register(t0);
        Texture2D Tex1 : register(t1);
        SamplerState Samp : register(s0);

        static const float TAU = 6.2831853;

        float hashU(uint n)
        {
            n = (n << 13) ^ n;
            n = n * (n * n * 15731u + 789221u) + 1376312589u;
            return (n & 0x7fffffffu) / 2147483647.0;
        }

        float senseAt(float2 pos, float heading, float offset)
        {
            float a = heading + offset;
            float2 sp = pos + float2(cos(a), sin(a)) * SensorDist;
            return Tex0.SampleLevel(Samp, sp / TrailRes, 0).r;
        }

        [numthreads(256, 1, 1)]
        void AgentCS(uint3 tid : SV_DispatchThreadID)
        {
            uint i = tid.x;
            if (i >= AgentCount) return;

            Agent a = AgentsRW[i];
            float dtn = Dt * 60.0;

            float f = senseAt(a.pos, a.heading, 0.0);
            float l = senseAt(a.pos, a.heading, SensorAngle);
            float r = senseAt(a.pos, a.heading, -SensorAngle);

            float turn = TurnAngle * dtn;
            float rnd = hashU(i * 2654435761u + (uint)(Time * 240.0));

            if (f > l && f > r) { }
            else if (f < l && f < r) { a.heading += (rnd < 0.5 ? turn : -turn); }
            else if (l > r) { a.heading += turn; }
            else if (r > l) { a.heading -= turn; }

            a.pos += float2(cos(a.heading), sin(a.heading)) * StepSize * dtn;
            a.pos -= floor(a.pos / TrailRes) * TrailRes;   // toroidal wrap
            AgentsRW[i] = a;
        }

        struct FSOut { float4 pos : SV_Position; float2 uv : TEXCOORD0; };

        FSOut FullscreenVS(uint vid : SV_VertexID)
        {
            FSOut o;
            o.uv = float2((vid << 1) & 2, vid & 2);
            o.pos = float4(o.uv * float2(2, -2) + float2(-1, 1), 0, 1);
            return o;
        }

        float4 DiffusePS(FSOut i) : SV_Target
        {
            float2 t = 1.0 / TrailRes;
            float sum = 0.0;
            [unroll] for (int dy = -1; dy <= 1; dy++)
                [unroll] for (int dx = -1; dx <= 1; dx++)
                    sum += Tex0.SampleLevel(Samp, i.uv + float2(dx, dy) * t, 0).r;
            float decay = exp(-DecayRate * Dt);
            return float4(sum / 9.0 * decay, 0, 0, 1);
        }

        struct SplatOut { float4 pos : SV_Position; float amt : COLOR0; };

        SplatOut SplatVS(uint vid : SV_VertexID)
        {
            Agent a = Agents[vid];
            float2 uv = a.pos / TrailRes;
            SplatOut o;
            o.pos = float4(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0, 0, 1);
            o.amt = DepositAmount;
            return o;
        }

        float4 SplatPS(SplatOut i) : SV_Target { return float4(i.amt, 0, 0, 1); }

        float3 hsv2rgb(float3 c)
        {
            float3 rgb = clamp(abs(fmod(c.x * 6.0 + float3(0, 4, 2), 6.0) - 3.0) - 1.0, 0.0, 1.0);
            rgb = rgb * rgb * (3.0 - 2.0 * rgb);
            return c.z * lerp(float3(1, 1, 1), rgb, c.y);
        }

        float3 palette(uint mode, float t)
        {
            if (mode == 0)
                return lerp(float3(0.02, 0.008, 0.03), lerp(float3(0.9, 0.28, 0.05), float3(1.0, 0.95, 0.75), smoothstep(0.55, 1.0, t)), smoothstep(0.0, 0.55, t));
            if (mode == 1)
                return lerp(float3(0.01, 0.02, 0.05), lerp(float3(0.10, 0.45, 0.95), float3(0.85, 0.95, 1.0), smoothstep(0.55, 1.0, t)), smoothstep(0.0, 0.55, t));
            if (mode == 2)
                return hsv2rgb(float3(frac(0.62 + t * 0.6), 0.8, saturate(t * 1.2)));
            return lerp(float3(0.01, 0.03, 0.03), lerp(float3(0.05, 0.6, 0.45), float3(0.85, 1.0, 0.7), smoothstep(0.55, 1.0, t)), smoothstep(0.0, 0.55, t));
        }

        // ---- Parametric world surfaces ----
        float3 trefoilCurve(float t)
        {
            float R = 2.0 + cos(3.0 * t);
            return float3(R * cos(2.0 * t), R * sin(2.0 * t), sin(3.0 * t));
        }

        float3 surfacePos(uint mode, float2 uv)
        {
            if (mode == 1)
            {
                float lat = uv.y * 3.14159265;
                float lon = uv.x * TAU;
                return 1.15 * float3(sin(lat) * cos(lon), cos(lat), sin(lat) * sin(lon));
            }
            if (mode == 2)
            {
                float t = uv.y * TAU;
                float s = 0.38, rad = 0.15, h = 0.01;
                float3 c  = trefoilCurve(t);
                float3 cp = trefoilCurve(t + h);
                float3 cm = trefoilCurve(t - h);
                float3 T = normalize(cp - cm);
                float3 acc = cp - 2.0 * c + cm;
                float3 N = normalize(acc - dot(acc, T) * T);
                float3 B = cross(T, N);
                float a = uv.x * TAU;
                return s * c + rad * (cos(a) * N + sin(a) * B);
            }
            if (mode == 3)
            {
                float uu = uv.x * TAU;
                float vv = uv.y * TAU;
                float s = 0.36, R = 2.2;
                float cu = cos(uu * 0.5), su = sin(uu * 0.5);
                float rad2 = R + cu * sin(vv) - su * sin(2.0 * vv);
                float3 p = float3(rad2 * cos(uu), rad2 * sin(uu), su * sin(vv) + cu * sin(2.0 * vv));
                return s * p;
            }
            float a = uv.x * TAU;
            float b = uv.y * TAU;
            float R2 = 1.0, r = 0.42;
            return float3((R2 + r * cos(a)) * cos(b), r * sin(a), (R2 + r * cos(a)) * sin(b));
        }

        struct SurfOut { float4 pos : SV_Position; float2 uv : TEXCOORD0; };

        SurfOut SurfaceVS(uint vid : SV_VertexID)
        {
            uint gx = vid % 257u;
            uint gy = vid / 257u;
            float2 uv = float2(gx / 256.0, gy / 256.0);
            float3 obj = surfacePos(ShapeMode, uv);
            SurfOut o;
            o.pos = mul(float4(obj, 1.0), Mvp);
            o.uv = uv;
            return o;
        }

        float4 SurfacePS(SurfOut i) : SV_Target
        {
            float raw = Tex0.Sample(Samp, i.uv).r;
            float t = saturate(raw * TrailGain);
            float3 col = palette(ColorMode, t) * (0.35 + 1.8 * t);
            return float4(col * SurfaceScale, 1.0);
        }

        // ---- Bloom + tonemap ----
        float4 BrightPS(FSOut i) : SV_Target
        {
            float3 c = max(Tex0.Sample(Samp, i.uv).rgb, 0.0);
            float luma = max(c.r, max(c.g, c.b));
            float knee = smoothstep(BloomThreshold, BloomThreshold * 2.0 + 0.001, luma);
            return float4(c * knee, 1.0);
        }

        float3 blur13(float2 uv, float2 dir)
        {
            float3 sum = Tex0.Sample(Samp, uv).rgb * 0.2270270270;
            float2 o1 = dir * 1.3846153846, o2 = dir * 3.2307692308;
            sum += Tex0.Sample(Samp, uv + o1).rgb * 0.3162162162;
            sum += Tex0.Sample(Samp, uv - o1).rgb * 0.3162162162;
            sum += Tex0.Sample(Samp, uv + o2).rgb * 0.0702702703;
            sum += Tex0.Sample(Samp, uv - o2).rgb * 0.0702702703;
            return sum;
        }

        float4 BlurHPS(FSOut i) : SV_Target { float2 t = 2.0 / ScreenRes; return float4(blur13(i.uv, float2(t.x, 0)), 1.0); }
        float4 BlurVPS(FSOut i) : SV_Target { float2 t = 2.0 / ScreenRes; return float4(blur13(i.uv, float2(0, t.y)), 1.0); }

        float4 TonemapPS(FSOut i) : SV_Target
        {
            float3 acc = max(Tex0.Sample(Samp, i.uv).rgb, 0.0);
            float3 bloom = max(Tex1.Sample(Samp, i.uv).rgb, 0.0);
            float3 hdr = (acc + bloom * BloomStrength) * Exposure;
            float3 mapped = 1.0 - exp(-hdr);
            mapped = pow(max(mapped, 0.0), 1.0 / 2.2);
            float2 q = i.uv - 0.5;
            float vig = smoothstep(0.95, 0.35, length(q));
            mapped *= lerp(0.82, 1.0, vig);
            return float4(mapped, 1.0);
        }
        """;
}
