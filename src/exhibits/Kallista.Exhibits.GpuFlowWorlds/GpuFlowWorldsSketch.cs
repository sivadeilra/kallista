using System.Numerics;
using Kallista.Canvas;
using Kallista.Gpu;
using Silk.NET.Core.Native;
using Silk.NET.Direct3D11;
using Silk.NET.DXGI;

namespace Kallista.Exhibits.GpuFlowWorlds;

/// <summary>
/// A flow field that lives on the surface of a rotating 3D "world". The particle
/// simulation and its glowing trails live in a UV-space texture (our proven 2D
/// pipeline), and a 3D pass draws a parametric surface S(u,v) — a torus, a sphere,
/// … — sampling that trail texture as pure additive light, so the shape is a
/// luminous ghost you can see straight through. An auto-tumbling camera turns it.
/// Changing the world shape kills the particles and restarts.
/// </summary>
public sealed unsafe class GpuFlowWorldsSketch : IGpuSketch, IConfigurableSketch, IPointerSketch
{
    private const int MaxParticles = 2_000_000;
    private const int ThreadGroupSize = 256;
    private const int TrailSize = 2048;   // UV trail texture resolution
    private const int GridN = 256;        // surface tessellation (GridN x GridN quads)
    private const int GridW = GridN + 1;

    private static readonly string[] ShapeNames = { "Torus", "Sphere", "Trefoil", "Klein" };
    private static readonly string[] ColorModeNames =
    {
        "Direction", "Position", "Aurora", "Ember", "Ink", "Confetti",
    };

    public string Title => "Kallista · Flow Worlds";

    private int _shapeMode;
    private int _colorMode;
    private bool _restart;

    // Live-tunable parameters (driven by sliders).
    private int _activeCount = 1_000_000;
    private float _tumbleRate = 0.6f;
    private float _splatIntensity = 0.18f;
    private float _trailFade = 0.05f;
    private float _speed = 0.03f;
    private float _exposure = 0.8f;
    private float _bloomStrength = 0.8f;

    // World orientation as a quaternion, driven by auto-tumble and/or the mouse.
    private Quaternion _orientation = Quaternion.Identity;
    private bool _tumbleActive = true;
    private bool _dragging;
    private float _idleSeconds;
    private Vector3 _dragStartVec;
    private Quaternion _dragStartOrient = Quaternion.Identity;
    private const float ResumeTumbleAfterSeconds = 60f;

    public IReadOnlyList<SketchOption> Options => new[]
    {
        new SketchOption
        {
            Name = "World",
            Choices = ShapeNames,
            DefaultIndex = 0,
            OnSelected = i => { _shapeMode = i; _restart = true; },
        },
        new SketchOption
        {
            Name = "Color",
            Choices = ColorModeNames,
            DefaultIndex = 0,
            OnSelected = i => _colorMode = i,
        },
    };

    public IReadOnlyList<SketchSlider> Sliders => new[]
    {
        new SketchSlider { Name = "Tumble", Min = 0, Max = 2.0, Default = 0.6, Format = "0.00", OnChanged = v => _tumbleRate = (float)v },
        new SketchSlider { Name = "Particles", Min = 50_000, Max = MaxParticles, Default = 1_000_000, Steps = 195, Format = "#,0", OnChanged = v => _activeCount = (int)v },
        new SketchSlider { Name = "Intensity", Min = 0.0, Max = 0.5, Default = 0.18, Format = "0.00", OnChanged = v => _splatIntensity = (float)v },
        new SketchSlider { Name = "Trail", Min = 0.01, Max = 0.15, Default = 0.05, Format = "0.000", OnChanged = v => _trailFade = (float)v },
        new SketchSlider { Name = "Speed", Min = 0.005, Max = 0.08, Default = 0.03, Format = "0.000", OnChanged = v => _speed = (float)v },
        new SketchSlider { Name = "Exposure", Min = 0.2, Max = 2.0, Default = 0.8, Format = "0.00", OnChanged = v => _exposure = (float)v },
        new SketchSlider { Name = "Bloom", Min = 0.0, Max = 2.0, Default = 0.8, Format = "0.00", OnChanged = v => _bloomStrength = (float)v },
    };

    private readonly Random _rng = new();

    private ComPtr<ID3D11Device> _device;
    private ComPtr<ID3D11DeviceContext> _context;

    private ComPtr<ID3D11ComputeShader> _simCs;
    private ComPtr<ID3D11VertexShader> _fullscreenVs;
    private ComPtr<ID3D11VertexShader> _splatVs;
    private ComPtr<ID3D11VertexShader> _surfaceVs;
    private ComPtr<ID3D11PixelShader> _fadeClampPs;
    private ComPtr<ID3D11PixelShader> _splatPs;
    private ComPtr<ID3D11PixelShader> _surfacePs;
    private ComPtr<ID3D11PixelShader> _brightPs;
    private ComPtr<ID3D11PixelShader> _blurHPs;
    private ComPtr<ID3D11PixelShader> _blurVPs;
    private ComPtr<ID3D11PixelShader> _tonemapPs;

    private ComPtr<ID3D11Buffer> _particleBuffer;
    private ComPtr<ID3D11UnorderedAccessView> _particleUav;
    private ComPtr<ID3D11ShaderResourceView> _particleSrv;
    private ComPtr<ID3D11Buffer> _cb;
    private ComPtr<ID3D11Buffer> _indexBuffer;
    private int _indexCount;

    private ComPtr<ID3D11BlendState> _additiveBlend;
    private ComPtr<ID3D11RasterizerState> _noCull;
    private ComPtr<ID3D11SamplerState> _wrapSampler;
    private ComPtr<ID3D11SamplerState> _clampSampler;

    // UV-space trail (ping-pong).
    private ComPtr<ID3D11Texture2D> _trailTexA;
    private ComPtr<ID3D11RenderTargetView> _trailRtvA;
    private ComPtr<ID3D11ShaderResourceView> _trailSrvA;
    private ComPtr<ID3D11Texture2D> _trailTexB;
    private ComPtr<ID3D11RenderTargetView> _trailRtvB;
    private ComPtr<ID3D11ShaderResourceView> _trailSrvB;
    private bool _readIsA = true;

    // Screen-space HDR (surface is drawn here, then bloomed/tonemapped).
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

    private struct SimParams
    {
        public Vector2 TrailRes;
        public float Time;
        public float Dt;
        public float Period;
        public float FieldDrift;
        public float Speed;
        public uint ParticleCount;
        public float TrailFade;
        public float Exposure;
        public float BloomStrength;
        public float BloomThreshold;
        public uint ShapeMode;
        public uint ColorMode;
        public Vector2 ScreenRes;
        public float SplatIntensity;
        public float SurfaceScale;
#pragma warning disable CS0649 // padding to keep the constant buffer 16-byte aligned
        public float PadA;
        public float PadB;
#pragma warning restore CS0649
        public Matrix4x4 Mvp;
    }

    private struct Particle
    {
        public Vector2 Uv;
        public Vector2 Vel;
        public float Age;
        public float MaxAge;
        public float Seed;
        public float Pad;
    }

    public void Initialize(GpuContext ctx)
    {
        _device = ctx.Device;
        _context = ctx.Context;

        CompileShaders(ctx);
        CreateParticleBuffer();
        CreateConstantBuffer();
        CreateStates();
        CreateIndexBuffer();
        CreateTrailTextures();
        CreateSizedResources(ctx);
    }

    private void CompileShaders(GpuContext ctx)
    {
        byte[] cs = ctx.Compile(ShaderSource, "SimulateCS", "cs_5_0");
        byte[] fsVs = ctx.Compile(ShaderSource, "FullscreenVS", "vs_5_0");
        byte[] splatVs = ctx.Compile(ShaderSource, "SplatVS", "vs_5_0");
        byte[] surfaceVs = ctx.Compile(ShaderSource, "SurfaceVS", "vs_5_0");
        byte[] fadeClampPs = ctx.Compile(ShaderSource, "FadeClampPS", "ps_5_0");
        byte[] splatPs = ctx.Compile(ShaderSource, "SplatPS", "ps_5_0");
        byte[] surfacePs = ctx.Compile(ShaderSource, "SurfacePS", "ps_5_0");
        byte[] brightPs = ctx.Compile(ShaderSource, "BrightPS", "ps_5_0");
        byte[] blurHPs = ctx.Compile(ShaderSource, "BlurHPS", "ps_5_0");
        byte[] blurVPs = ctx.Compile(ShaderSource, "BlurVPS", "ps_5_0");
        byte[] tmPs = ctx.Compile(ShaderSource, "TonemapPS", "ps_5_0");

        fixed (byte* p = cs)
            SilkMarshal.ThrowHResult(_device.CreateComputeShader(p, (nuint)cs.Length, (ID3D11ClassLinkage*)null, _simCs.GetAddressOf()));
        fixed (byte* p = fsVs)
            SilkMarshal.ThrowHResult(_device.CreateVertexShader(p, (nuint)fsVs.Length, (ID3D11ClassLinkage*)null, _fullscreenVs.GetAddressOf()));
        fixed (byte* p = splatVs)
            SilkMarshal.ThrowHResult(_device.CreateVertexShader(p, (nuint)splatVs.Length, (ID3D11ClassLinkage*)null, _splatVs.GetAddressOf()));
        fixed (byte* p = surfaceVs)
            SilkMarshal.ThrowHResult(_device.CreateVertexShader(p, (nuint)surfaceVs.Length, (ID3D11ClassLinkage*)null, _surfaceVs.GetAddressOf()));
        fixed (byte* p = fadeClampPs)
            SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)fadeClampPs.Length, (ID3D11ClassLinkage*)null, _fadeClampPs.GetAddressOf()));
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

    private void CreateParticleBuffer()
    {
        _particleSrv.Dispose(); _particleSrv = default;
        _particleUav.Dispose(); _particleUav = default;
        _particleBuffer.Dispose(); _particleBuffer = default;

        var particles = new Particle[MaxParticles];
        for (int i = 0; i < MaxParticles; i++)
        {
            float maxAge = 2f + (float)_rng.NextDouble() * 6f;
            particles[i] = new Particle
            {
                Uv = new Vector2((float)_rng.NextDouble(), (float)_rng.NextDouble()),
                Vel = Vector2.Zero,
                Age = (float)_rng.NextDouble() * maxAge,
                MaxAge = maxAge,
                Seed = (float)_rng.NextDouble(),
                Pad = 0,
            };
        }

        var desc = new BufferDesc
        {
            ByteWidth = (uint)(MaxParticles * sizeof(Particle)),
            Usage = Usage.Default,
            BindFlags = (uint)(BindFlag.ShaderResource | BindFlag.UnorderedAccess),
            CPUAccessFlags = 0,
            MiscFlags = (uint)ResourceMiscFlag.BufferStructured,
            StructureByteStride = (uint)sizeof(Particle),
        };

        fixed (Particle* pData = particles)
        {
            var init = new SubresourceData { PSysMem = pData };
            SilkMarshal.ThrowHResult(_device.CreateBuffer(&desc, &init, _particleBuffer.GetAddressOf()));
        }

        var uav = new UnorderedAccessViewDesc { Format = Format.FormatUnknown, ViewDimension = UavDimension.Buffer };
        uav.Anonymous.Buffer = new BufferUav { FirstElement = 0, NumElements = MaxParticles, Flags = 0 };
        SilkMarshal.ThrowHResult(_device.CreateUnorderedAccessView((ID3D11Resource*)_particleBuffer.Handle, &uav, _particleUav.GetAddressOf()));

        var srv = new ShaderResourceViewDesc { Format = Format.FormatUnknown, ViewDimension = D3DSrvDimension.D3D11SrvDimensionBuffer };
        srv.Anonymous.Buffer = new BufferSrv { FirstElement = 0, NumElements = MaxParticles };
        SilkMarshal.ThrowHResult(_device.CreateShaderResourceView((ID3D11Resource*)_particleBuffer.Handle, &srv, _particleSrv.GetAddressOf()));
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

        var raster = new RasterizerDesc
        {
            FillMode = FillMode.Solid,
            CullMode = CullMode.None,
            FrontCounterClockwise = 0,
            DepthClipEnable = 1,
        };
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

    private ComPtr<ID3D11Texture2D> CreateColorTarget(int w, int h, out ComPtr<ID3D11RenderTargetView> rtv, out ComPtr<ID3D11ShaderResourceView> srv)
    {
        ComPtr<ID3D11Texture2D> tex = default;
        var desc = new Texture2DDesc
        {
            Width = (uint)w,
            Height = (uint)h,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.FormatR16G16B16A16Float,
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
        _trailTexA = CreateColorTarget(TrailSize, TrailSize, out _trailRtvA, out _trailSrvA);
        _trailTexB = CreateColorTarget(TrailSize, TrailSize, out _trailRtvB, out _trailSrvB);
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
        _screenSrv.Dispose(); _screenSrv = default;
        _screenRtv.Dispose(); _screenRtv = default;
        _screenTex.Dispose(); _screenTex = default;
        _bloomSrvA.Dispose(); _bloomRtvA.Dispose(); _bloomTexA.Dispose();
        _bloomSrvA = default; _bloomRtvA = default; _bloomTexA = default;
        _bloomSrvB.Dispose(); _bloomRtvB.Dispose(); _bloomTexB.Dispose();
        _bloomSrvB = default; _bloomRtvB = default; _bloomTexB = default;

        _screenTex = CreateColorTarget(ctx.Width, ctx.Height, out _screenRtv, out _screenSrv);

        _bloomWidth = Math.Max(1, (ctx.Width + 1) / 2);
        _bloomHeight = Math.Max(1, (ctx.Height + 1) / 2);
        _bloomTexA = CreateColorTarget(_bloomWidth, _bloomHeight, out _bloomRtvA, out _bloomSrvA);
        _bloomTexB = CreateColorTarget(_bloomWidth, _bloomHeight, out _bloomRtvB, out _bloomSrvB);
    }

    public void Render(GpuContext ctx, FrameInfo frame)
    {
        if (_restart)
        {
            CreateParticleBuffer();
            ClearTrails();
            _restart = false;
        }

        UpdateConstants(ctx, frame);

        ID3D11Buffer* cb = _cb.Handle;
        _context.CSSetConstantBuffers(0, 1, &cb);
        _context.VSSetConstantBuffers(0, 1, &cb);
        _context.PSSetConstantBuffers(0, 1, &cb);
        _context.RSSetState(_noCull);

        SimulateParticles();

        ID3D11ShaderResourceView* trailRead = _readIsA ? _trailSrvA.Handle : _trailSrvB.Handle;
        ID3D11RenderTargetView* trailWriteRtv = _readIsA ? _trailRtvB.Handle : _trailRtvA.Handle;
        ID3D11ShaderResourceView* trailWriteSrv = _readIsA ? _trailSrvB.Handle : _trailSrvA.Handle;

        SetViewport(TrailSize, TrailSize);
        FadeTrail(trailWriteRtv, trailRead);
        SplatParticles(trailWriteRtv);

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

        // After a spell with no mouse input, auto-tumble resumes from wherever we are.
        if (!_dragging)
        {
            _idleSeconds += dt;
            if (_idleSeconds >= ResumeTumbleAfterSeconds)
                _tumbleActive = true;
        }

        // Integrate tumble as small incremental rotations so rate changes and the
        // hand-off with the mouse are always smooth (no jumps, no gimbal lock).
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
            Period = 6f,
            FieldDrift = 0.01f,
            Speed = _speed,
            ParticleCount = (uint)_activeCount,
            TrailFade = _trailFade,
            Exposure = _exposure,
            BloomStrength = _bloomStrength,
            BloomThreshold = 0.4f,
            ShapeMode = (uint)_shapeMode,
            ColorMode = (uint)_colorMode,
            ScreenRes = new Vector2(ctx.Width, ctx.Height),
            SplatIntensity = _splatIntensity,
            SurfaceScale = 0.55f,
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

    private void SimulateParticles()
    {
        ID3D11UnorderedAccessView* uav = _particleUav.Handle;
        _context.CSSetShader(_simCs, (ID3D11ClassInstance**)null, 0);
        _context.CSSetUnorderedAccessViews(0, 1, &uav, (uint*)null);
        _context.Dispatch((uint)((_activeCount + ThreadGroupSize - 1) / ThreadGroupSize), 1, 1);

        ID3D11UnorderedAccessView* nullUav = null;
        _context.CSSetUnorderedAccessViews(0, 1, &nullUav, (uint*)null);
        _context.CSSetShader((ID3D11ComputeShader*)null, (ID3D11ClassInstance**)null, 0);
    }

    private void FadeTrail(ID3D11RenderTargetView* target, ID3D11ShaderResourceView* source)
    {
        _context.OMSetBlendState((ID3D11BlendState*)null, (float*)null, 0xffffffff);
        _context.IASetInputLayout((ID3D11InputLayout*)null);
        _context.IASetPrimitiveTopology(D3DPrimitiveTopology.D3DPrimitiveTopologyTrianglelist);
        _context.VSSetShader(_fullscreenVs, (ID3D11ClassInstance**)null, 0);
        ID3D11SamplerState* samp = _clampSampler.Handle;
        _context.PSSetSamplers(0, 1, &samp);
        FullscreenPass(_fadeClampPs, target, source);
    }

    private void SplatParticles(ID3D11RenderTargetView* target)
    {
        _context.OMSetRenderTargets(1, &target, (ID3D11DepthStencilView*)null);
        _context.OMSetBlendState(_additiveBlend, (float*)null, 0xffffffff);
        _context.IASetPrimitiveTopology(D3DPrimitiveTopology.D3DPrimitiveTopologyPointlist);
        _context.VSSetShader(_splatVs, (ID3D11ClassInstance**)null, 0);
        _context.PSSetShader(_splatPs, (ID3D11ClassInstance**)null, 0);

        ID3D11ShaderResourceView* srv = _particleSrv.Handle;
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
        _particleSrv.Dispose();
        _particleUav.Dispose();
        _particleBuffer.Dispose();
        _tonemapPs.Dispose();
        _blurVPs.Dispose();
        _blurHPs.Dispose();
        _brightPs.Dispose();
        _surfacePs.Dispose();
        _splatPs.Dispose();
        _fadeClampPs.Dispose();
        _surfaceVs.Dispose();
        _splatVs.Dispose();
        _fullscreenVs.Dispose();
        _simCs.Dispose();
    }

    // ---- Arcball mouse control ----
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
        _idleSeconds = 0; // idle countdown to auto-tumble starts now
    }

    // Map a screen point onto the virtual arcball sphere (z toward the viewer).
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

    private const string ShaderSource = """
        cbuffer CB : register(b0)
        {
            float2 TrailRes;
            float Time;
            float Dt;
            float Period;
            float FieldDrift;
            float Speed;
            uint ParticleCount;
            float TrailFade;
            float Exposure;
            float BloomStrength;
            float BloomThreshold;
            uint ShapeMode;
            uint ColorMode;
            float2 ScreenRes;
            float SplatIntensity;
            float SurfaceScale;
            float _padA;
            float _padB;
            row_major float4x4 Mvp;
        };

        struct Particle { float2 uv; float2 vel; float age; float maxAge; float seed; float _p; };

        RWStructuredBuffer<Particle> ParticlesRW : register(u0);
        StructuredBuffer<Particle> Particles : register(t0);
        Texture2D Tex0 : register(t0);
        Texture2D Tex1 : register(t1);
        SamplerState Samp : register(s0);

        static const float TAU = 6.2831853;

        float3 sanitize(float3 c)
        {
            return float3(
                c.x > 0.0 ? min(c.x, 32.0) : 0.0,
                c.y > 0.0 ? min(c.y, 32.0) : 0.0,
                c.z > 0.0 ? min(c.z, 32.0) : 0.0);
        }

        float hash11(float n) { return frac(sin(n * 127.1) * 43758.5453123); }

        float hash21(float2 p)
        {
            p = frac(p * float2(123.34, 345.45));
            p += dot(p, p + 34.345);
            return frac(p.x * p.y);
        }

        // Periodic value noise: wrap the integer lattice modulo P so it tiles.
        float phash(float2 ip, float P)
        {
            ip = fmod(ip + P * 1024.0, P);
            return hash21(ip + 0.5);
        }

        float pnoise(float2 x, float P)
        {
            float2 i = floor(x);
            float2 f = frac(x);
            float2 u = f * f * (3.0 - 2.0 * f);
            float a = phash(i, P);
            float b = phash(i + float2(1, 0), P);
            float c = phash(i + float2(0, 1), P);
            float d = phash(i + float2(1, 1), P);
            return lerp(lerp(a, b, u.x), lerp(c, d, u.x), u.y);
        }

        float pfbm(float2 uv, float P)
        {
            float sum = 0.0, amp = 0.5;
            [unroll]
            for (int k = 0; k < 3; k++)
            {
                float f = (float)(1 << k);
                sum += amp * pnoise(uv * (P * f), P * f);
                amp *= 0.5;
            }
            return sum;
        }

        // Curl of the periodic field -> divergence-free, tiles seamlessly in UV.
        float2 pcurl(float2 uv, float P)
        {
            float e = 1.0 / 512.0;
            float n1 = pfbm(uv + float2(0, e), P);
            float n2 = pfbm(uv - float2(0, e), P);
            float n3 = pfbm(uv + float2(e, 0), P);
            float n4 = pfbm(uv - float2(e, 0), P);
            return float2((n1 - n2), -(n3 - n4)) / (2.0 * e);
        }

        float3 hsv2rgb(float3 c)
        {
            float3 rgb = clamp(abs(fmod(c.x * 6.0 + float3(0, 4, 2), 6.0) - 3.0) - 1.0, 0.0, 1.0);
            rgb = rgb * rgb * (3.0 - 2.0 * rgb);
            return c.z * lerp(float3(1, 1, 1), rgb, c.y);
        }

        float3 palette(float t, float3 a, float3 b, float3 c, float3 d)
        {
            return a + b * cos(TAU * (c * t + d));
        }

        float3 colorFor(uint mode, float2 uv, float ang, float lifeT, float seed)
        {
            if (mode == 0) { float h = frac(ang / TAU + 0.55 + Time * 0.02); return hsv2rgb(float3(h, 0.72, 1.0)); }
            if (mode == 1) { float h = frac(uv.x * 0.5 + uv.y * 0.5 + Time * 0.02); return hsv2rgb(float3(h, 0.70, 1.0)); }
            if (mode == 2)
            {
                float t = uv.y * 0.7 + 0.15 * sin(ang) + Time * 0.03;
                return palette(t, float3(0.5,0.5,0.5), float3(0.5,0.5,0.5), float3(1,1,1), float3(0.0,0.33,0.60)) * 1.1;
            }
            if (mode == 3)
            {
                float k = saturate(lifeT);
                float3 hot = float3(1.8,1.5,0.9), mid = float3(1.3,0.45,0.12), cool = float3(0.35,0.05,0.12);
                return k < 0.5 ? lerp(hot, mid, k*2.0) : lerp(mid, cool, (k-0.5)*2.0);
            }
            if (mode == 4) { return float3(0.65, 0.78, 1.0); }
            float hh = frac(seed + Time * 0.01);
            return hsv2rgb(float3(hh, 0.85, 1.0));
        }

        // ---- Parametric world surfaces S(u,v) -> object-space position ----
        // ---- Parametric world surfaces S(u,v) -> object-space position ----
        // The (2,3) torus knot: winds an implied torus, so strands stay open.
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
                // Tube swept along the knot with a finite-difference Frenet frame
                // (pure function of t, so it closes seamlessly at the v-seam).
                float t = uv.y * TAU;
                float s = 0.38, rad = 0.15, h = 0.01;
                float3 c  = trefoilCurve(t);
                float3 cp = trefoilCurve(t + h);
                float3 cm = trefoilCurve(t - h);
                float3 T = normalize(cp - cm);
                float3 acc = cp - 2.0 * c + cm;          // proportional to c''
                float3 N = normalize(acc - dot(acc, T) * T);
                float3 B = cross(T, N);
                float a = uv.x * TAU;
                return s * c + rad * (cos(a) * N + sin(a) * B);
            }
            if (mode == 3)
            {
                // Klein bottle, figure-8 immersion. The figure-8 cross-section makes
                // a half-twist around the loop, so the surface is non-orientable and
                // doubly-periodic (fits the toroidal UV trail).
                float uu = uv.x * TAU;   // around the main loop
                float vv = uv.y * TAU;   // around the figure-8 cross-section
                float s = 0.36, R = 2.2;
                float cu = cos(uu * 0.5), su = sin(uu * 0.5);
                float rad2 = R + cu * sin(vv) - su * sin(2.0 * vv);
                float3 p = float3(rad2 * cos(uu), rad2 * sin(uu), su * sin(vv) + cu * sin(2.0 * vv));
                return s * p;
            }
            // Torus (default)
            float a = uv.x * TAU;   // around the tube
            float b = uv.y * TAU;   // around the ring
            float R = 1.0, r = 0.42;
            return float3((R + r * cos(a)) * cos(b), r * sin(a), (R + r * cos(a)) * sin(b));
        }

        [numthreads(256, 1, 1)]
        void SimulateCS(uint3 tid : SV_DispatchThreadID)
        {
            uint i = tid.x;
            if (i >= ParticleCount) return;

            Particle p = ParticlesRW[i];
            float2 dir = pcurl(p.uv + Time * FieldDrift, Period);
            float len = length(dir);
            float2 d = len > 1e-6 ? dir / len : float2(1.0, 0.0);
            p.vel = d * Speed;
            p.uv = frac(p.uv + p.vel * Dt);   // toroidal wrap in UV
            p.age += Dt;

            if (!(p.age <= p.maxAge))
            {
                float s = p.seed;
                p.uv = float2(hash11(s + Time), hash11(s * 1.7 + Time * 0.3));
                p.age = 0.0;
                p.maxAge = 2.0 + 6.0 * hash11(s * 3.1 + Time);
                p.vel = float2(0, 0);
                p.seed = frac(s + 0.6180339887);
            }
            ParticlesRW[i] = p;
        }

        struct FSOut { float4 pos : SV_Position; float2 uv : TEXCOORD0; };

        FSOut FullscreenVS(uint vid : SV_VertexID)
        {
            FSOut o;
            o.uv = float2((vid << 1) & 2, vid & 2);
            o.pos = float4(o.uv * float2(2, -2) + float2(-1, 1), 0, 1);
            return o;
        }

        float4 FadeClampPS(FSOut i) : SV_Target
        {
            float3 c = sanitize(Tex0.Sample(Samp, i.uv).rgb);
            return float4(c * (1.0 - TrailFade), 1.0);
        }

        // ---- Splat particles into the UV trail texture ----
        struct SplatOut { float4 pos : SV_Position; float4 color : COLOR0; };

        SplatOut SplatVS(uint vid : SV_VertexID)
        {
            Particle p = Particles[vid];
            SplatOut o;
            o.pos = float4(p.uv.x * 2.0 - 1.0, 1.0 - p.uv.y * 2.0, 0, 1);
            float ang = atan2(p.vel.y, p.vel.x);
            float lifeT = p.age / max(p.maxAge, 0.001);
            float life = saturate(1.0 - lifeT);
            float fadeIn = saturate(p.age * 4.0);
            float3 rgb = sanitize(colorFor(ColorMode, p.uv, ang, lifeT, p.seed));
            o.color = float4(rgb * (SplatIntensity * life * fadeIn), 1);
            return o;
        }

        float4 SplatPS(SplatOut i) : SV_Target { return i.color; }

        // ---- Draw the 3D world surface, sampling the trail as additive light ----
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
            // Scale per surface layer -- additive front+back would otherwise blow out.
            float3 c = sanitize(Tex0.Sample(Samp, i.uv).rgb) * SurfaceScale;
            return float4(c, 1.0);
        }

        // ---- Bloom + tonemap (screen space) ----
        float4 BrightPS(FSOut i) : SV_Target
        {
            float3 c = sanitize(Tex0.Sample(Samp, i.uv).rgb);
            float luma = max(c.r, max(c.g, c.b));
            float knee = smoothstep(BloomThreshold, BloomThreshold * 2.0 + 0.001, luma);
            return float4(c * knee, 1.0);
        }

        float3 blur13(float2 uv, float2 dir)
        {
            float3 sum = Tex0.Sample(Samp, uv).rgb * 0.2270270270;
            float2 o1 = dir * 1.3846153846;
            float2 o2 = dir * 3.2307692308;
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
            float3 acc = sanitize(Tex0.Sample(Samp, i.uv).rgb);
            float3 bloom = sanitize(Tex1.Sample(Samp, i.uv).rgb);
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
