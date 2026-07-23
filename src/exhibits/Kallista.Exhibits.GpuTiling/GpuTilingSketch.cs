using System.Numerics;
using Kallista.Canvas;
using Kallista.Gpu;
using Silk.NET.Core.Native;
using Silk.NET.Direct3D11;
using Silk.NET.DXGI;

namespace Kallista.Exhibits.GpuTiling;

/// <summary>
/// A dynamic tessellated world that exercises weighted-CDF spawning. The plane is
/// tiled with equilateral triangles; each tile has a presence P in [0,1] driven by
/// a fixed schedule. Every frame the CPU builds a cumulative distribution over the
/// tiles weighted by (P x area); particles respawn by inverse-CDF sampling that
/// distribution (binary search on the GPU) and land uniformly inside the chosen
/// tile. A P-mask (tiles rasterized with a slight inset for "leading") scales the
/// deposit, so tiles fade in as their P rises (more spawns) and out as it falls
/// (less deposit + decay). Rendered through the gallery's HDR bloom/tonemap.
/// </summary>
public sealed unsafe class GpuTilingSketch : IGpuSketch, IConfigurableSketch
{
    private const int MaxParticles = 1_000_000;
    private const int ThreadGroupSize = 256;
    private const int Columns = 11;   // triangle grid density

    private static readonly string[] ColorModeNames = { "Amber", "Ice", "Spectrum", "Viridian" };

    public string Title => "Kallista · Tessellation";

    private int _colorMode;
    private int _activeCount = 400_000;
    private float _speed = 0.02f;
    private float _trailFade = 0.06f;
    private float _deposit = 1.0f;
    private float _exposure = 1.1f;
    private float _scheduleSpeed = 0.21f;

    private readonly Random _rng = new();

    private ComPtr<ID3D11Device> _device;
    private ComPtr<ID3D11DeviceContext> _context;

    private ComPtr<ID3D11ComputeShader> _moveCs;
    private ComPtr<ID3D11VertexShader> _fullscreenVs;
    private ComPtr<ID3D11VertexShader> _maskVs;
    private ComPtr<ID3D11VertexShader> _splatVs;
    private ComPtr<ID3D11PixelShader> _maskPs;
    private ComPtr<ID3D11PixelShader> _fadePs;
    private ComPtr<ID3D11PixelShader> _splatPs;
    private ComPtr<ID3D11PixelShader> _colorizePs;
    private ComPtr<ID3D11PixelShader> _brightPs;
    private ComPtr<ID3D11PixelShader> _blurHPs;
    private ComPtr<ID3D11PixelShader> _blurVPs;
    private ComPtr<ID3D11PixelShader> _tonemapPs;

    private ComPtr<ID3D11Buffer> _particleBuffer;
    private ComPtr<ID3D11UnorderedAccessView> _particleUav;
    private ComPtr<ID3D11ShaderResourceView> _particleSrv;
    private ComPtr<ID3D11Buffer> _cb;

    // Tile data: static vertices, per-frame P and cumulative weights.
    private ComPtr<ID3D11Buffer> _triVertsBuffer;
    private ComPtr<ID3D11ShaderResourceView> _triVertsSrv;
    private ComPtr<ID3D11Buffer> _triPBuffer;
    private ComPtr<ID3D11ShaderResourceView> _triPSrv;
    private ComPtr<ID3D11Buffer> _triCdfBuffer;
    private ComPtr<ID3D11ShaderResourceView> _triCdfSrv;

    private int _triCount;
    private Vector2[] _triVerts = Array.Empty<Vector2>();   // triCount*3
    private Vector2[] _triCentroid = Array.Empty<Vector2>();
    private float[] _triArea = Array.Empty<float>();
    private float[] _triP = Array.Empty<float>();
    private float[] _triCdf = Array.Empty<float>();
    private float _cdfTotal;

    private ComPtr<ID3D11BlendState> _additiveBlend;
    private ComPtr<ID3D11SamplerState> _sampler;

    private ComPtr<ID3D11Texture2D> _trailTexA;
    private ComPtr<ID3D11RenderTargetView> _trailRtvA;
    private ComPtr<ID3D11ShaderResourceView> _trailSrvA;
    private ComPtr<ID3D11Texture2D> _trailTexB;
    private ComPtr<ID3D11RenderTargetView> _trailRtvB;
    private ComPtr<ID3D11ShaderResourceView> _trailSrvB;
    private bool _readIsA = true;

    private ComPtr<ID3D11Texture2D> _maskTex;
    private ComPtr<ID3D11RenderTargetView> _maskRtv;
    private ComPtr<ID3D11ShaderResourceView> _maskSrv;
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
    private bool _clearTrails = true;

    public IReadOnlyList<SketchOption> Options => new[]
    {
        new SketchOption { Name = "Color", Choices = ColorModeNames, DefaultIndex = 3, OnSelected = i => _colorMode = i },
    };

    public IReadOnlyList<SketchSlider> Sliders => new[]
    {
        new SketchSlider { Name = "Particles", Min = 20_000, Max = MaxParticles, Default = 400_000, Steps = 196, Format = "#,0", OnChanged = v => _activeCount = (int)v },
        new SketchSlider { Name = "Flow", Min = 0, Max = 0.1, Default = 0.02, Format = "0.000", OnChanged = v => _speed = (float)v },
        new SketchSlider { Name = "Trail", Min = 0.01, Max = 0.2, Default = 0.06, Format = "0.000", OnChanged = v => _trailFade = (float)v },
        new SketchSlider { Name = "Deposit", Min = 0.1, Max = 3, Default = 1.0, Format = "0.00", OnChanged = v => _deposit = (float)v },
        new SketchSlider { Name = "Exposure", Min = 0.2, Max = 3, Default = 1.1, Format = "0.00", OnChanged = v => _exposure = (float)v },
        new SketchSlider { Name = "Schedule", Min = 0, Max = 2, Default = 0.21, Format = "0.00", OnChanged = v => _scheduleSpeed = (float)v },
    };

    private struct SimParams
    {
        public Vector2 Res;
        public float Time;
        public float Dt;
        public uint ParticleCount;
        public uint TriCount;
        public float CdfTotal;
        public float NoiseScale;
        public float FieldDrift;
        public float Speed;
        public float TrailFade;
        public float DepositAmount;
        public float TrailGain;
        public float Exposure;
        public float BloomStrength;
        public float BloomThreshold;
        public uint ColorMode;
        public float Inset;
#pragma warning disable CS0649 // padding to keep the constant buffer 16-byte aligned
        public float Pad0;
        public float Pad1;
#pragma warning restore CS0649
    }

    private struct Particle
    {
        public Vector2 Pos;   // UV [0,1]
        public float Age;
        public float MaxAge;
        public float Seed;
        public float Pad;
    }

    public void Initialize(GpuContext ctx)
    {
        _device = ctx.Device;
        _context = ctx.Context;

        BuildTriangleGrid();
        CompileShaders(ctx);
        CreateParticleBuffer();
        CreateTileBuffers();
        CreateConstantBuffer();
        CreateStates();
        CreateSizedResources(ctx);
    }

    // ---- Equilateral triangle tiling of the unit square (triangular lattice) ----
    private void BuildTriangleGrid()
    {
        float b = 1f / Columns;                 // triangle side
        float h = b * MathF.Sqrt(3f) / 2f;      // row height
        int rows = (int)MathF.Ceiling(1f / h) + 1;

        var verts = new List<Vector2>();
        Vector2 Lattice(int i, int j) => new(i * b + (j & 1) * (b * 0.5f), j * h);

        for (int j = 0; j < rows; j++)
        {
            for (int i = 0; i < Columns + 1; i++)
            {
                Vector2 v00 = Lattice(i, j);
                Vector2 v10 = Lattice(i + 1, j);
                Vector2 v01 = Lattice(i, j + 1);
                Vector2 v11 = Lattice(i + 1, j + 1);
                if ((j & 1) == 0)
                {
                    verts.Add(v00); verts.Add(v10); verts.Add(v01);      // up
                    verts.Add(v10); verts.Add(v11); verts.Add(v01);      // down
                }
                else
                {
                    verts.Add(v00); verts.Add(v10); verts.Add(v11);      // down
                    verts.Add(v00); verts.Add(v11); verts.Add(v01);      // up
                }
            }
        }

        _triCount = verts.Count / 3;
        _triVerts = verts.ToArray();
        _triCentroid = new Vector2[_triCount];
        _triArea = new float[_triCount];
        _triP = new float[_triCount];
        _triCdf = new float[_triCount];

        for (int t = 0; t < _triCount; t++)
        {
            Vector2 a = _triVerts[t * 3 + 0], c = _triVerts[t * 3 + 1], d = _triVerts[t * 3 + 2];
            _triCentroid[t] = (a + c + d) / 3f;
            _triArea[t] = MathF.Abs((c.X - a.X) * (d.Y - a.Y) - (d.X - a.X) * (c.Y - a.Y)) * 0.5f;
        }
    }

    private static float Smoothstep(float e0, float e1, float x)
    {
        float t = Math.Clamp((x - e0) / (e1 - e0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    // Fixed schedule: diagonal waves sweep tiles in and out of presence.
    private void UpdateSchedule(float time)
    {
        for (int t = 0; t < _triCount; t++)
        {
            Vector2 c = _triCentroid[t];
            float phase = c.X * 3.0f + c.Y * 5.0f;
            float w = 0.5f + 0.5f * MathF.Sin(time * _scheduleSpeed - phase * MathF.Tau);
            _triP[t] = Smoothstep(0.42f, 0.62f, w);
        }

        float acc = 0f;
        for (int t = 0; t < _triCount; t++)
        {
            acc += _triP[t] * _triArea[t];
            _triCdf[t] = acc;
        }
        _cdfTotal = acc;
    }

    private void CompileShaders(GpuContext ctx)
    {
        byte[] cs = ctx.Compile(ShaderSource, "MoveCS", "cs_5_0");
        byte[] fsVs = ctx.Compile(ShaderSource, "FullscreenVS", "vs_5_0");
        byte[] maskVs = ctx.Compile(ShaderSource, "MaskVS", "vs_5_0");
        byte[] splatVs = ctx.Compile(ShaderSource, "SplatVS", "vs_5_0");
        byte[] maskPs = ctx.Compile(ShaderSource, "MaskPS", "ps_5_0");
        byte[] fadePs = ctx.Compile(ShaderSource, "FadePS", "ps_5_0");
        byte[] splatPs = ctx.Compile(ShaderSource, "SplatPS", "ps_5_0");
        byte[] colorizePs = ctx.Compile(ShaderSource, "ColorizePS", "ps_5_0");
        byte[] brightPs = ctx.Compile(ShaderSource, "BrightPS", "ps_5_0");
        byte[] blurHPs = ctx.Compile(ShaderSource, "BlurHPS", "ps_5_0");
        byte[] blurVPs = ctx.Compile(ShaderSource, "BlurVPS", "ps_5_0");
        byte[] tmPs = ctx.Compile(ShaderSource, "TonemapPS", "ps_5_0");

        fixed (byte* p = cs) SilkMarshal.ThrowHResult(_device.CreateComputeShader(p, (nuint)cs.Length, (ID3D11ClassLinkage*)null, _moveCs.GetAddressOf()));
        fixed (byte* p = fsVs) SilkMarshal.ThrowHResult(_device.CreateVertexShader(p, (nuint)fsVs.Length, (ID3D11ClassLinkage*)null, _fullscreenVs.GetAddressOf()));
        fixed (byte* p = maskVs) SilkMarshal.ThrowHResult(_device.CreateVertexShader(p, (nuint)maskVs.Length, (ID3D11ClassLinkage*)null, _maskVs.GetAddressOf()));
        fixed (byte* p = splatVs) SilkMarshal.ThrowHResult(_device.CreateVertexShader(p, (nuint)splatVs.Length, (ID3D11ClassLinkage*)null, _splatVs.GetAddressOf()));
        fixed (byte* p = maskPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)maskPs.Length, (ID3D11ClassLinkage*)null, _maskPs.GetAddressOf()));
        fixed (byte* p = fadePs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)fadePs.Length, (ID3D11ClassLinkage*)null, _fadePs.GetAddressOf()));
        fixed (byte* p = splatPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)splatPs.Length, (ID3D11ClassLinkage*)null, _splatPs.GetAddressOf()));
        fixed (byte* p = colorizePs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)colorizePs.Length, (ID3D11ClassLinkage*)null, _colorizePs.GetAddressOf()));
        fixed (byte* p = brightPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)brightPs.Length, (ID3D11ClassLinkage*)null, _brightPs.GetAddressOf()));
        fixed (byte* p = blurHPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)blurHPs.Length, (ID3D11ClassLinkage*)null, _blurHPs.GetAddressOf()));
        fixed (byte* p = blurVPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)blurVPs.Length, (ID3D11ClassLinkage*)null, _blurVPs.GetAddressOf()));
        fixed (byte* p = tmPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)tmPs.Length, (ID3D11ClassLinkage*)null, _tonemapPs.GetAddressOf()));
    }

    private void CreateParticleBuffer()
    {
        var particles = new Particle[MaxParticles];
        for (int i = 0; i < MaxParticles; i++)
        {
            particles[i] = new Particle
            {
                Pos = new Vector2((float)_rng.NextDouble(), (float)_rng.NextDouble()),
                Age = (float)_rng.NextDouble() * 2f,
                MaxAge = 1f + (float)_rng.NextDouble() * 2f,
                Seed = (float)_rng.NextDouble(),
                Pad = 0,
            };
        }

        var desc = new BufferDesc
        {
            ByteWidth = (uint)(MaxParticles * sizeof(Particle)),
            Usage = Usage.Default,
            BindFlags = (uint)(BindFlag.ShaderResource | BindFlag.UnorderedAccess),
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

    private void CreateTileBuffers()
    {
        // Static triangle vertices (float2 each; 3 per triangle).
        var vdesc = new BufferDesc
        {
            ByteWidth = (uint)(_triVerts.Length * sizeof(Vector2)),
            Usage = Usage.Immutable,
            BindFlags = (uint)BindFlag.ShaderResource,
            MiscFlags = (uint)ResourceMiscFlag.BufferStructured,
            StructureByteStride = (uint)sizeof(Vector2),
        };
        fixed (Vector2* pv = _triVerts)
        {
            var init = new SubresourceData { PSysMem = pv };
            SilkMarshal.ThrowHResult(_device.CreateBuffer(&vdesc, &init, _triVertsBuffer.GetAddressOf()));
        }
        var vsrv = new ShaderResourceViewDesc { Format = Format.FormatUnknown, ViewDimension = D3DSrvDimension.D3D11SrvDimensionBuffer };
        vsrv.Anonymous.Buffer = new BufferSrv { FirstElement = 0, NumElements = (uint)_triVerts.Length };
        SilkMarshal.ThrowHResult(_device.CreateShaderResourceView((ID3D11Resource*)_triVertsBuffer.Handle, &vsrv, _triVertsSrv.GetAddressOf()));

        _triPBuffer = CreateDynamicFloatBuffer(_triCount, out _triPSrv);
        _triCdfBuffer = CreateDynamicFloatBuffer(_triCount, out _triCdfSrv);
    }

    private ComPtr<ID3D11Buffer> CreateDynamicFloatBuffer(int count, out ComPtr<ID3D11ShaderResourceView> srv)
    {
        ComPtr<ID3D11Buffer> buf = default;
        var desc = new BufferDesc
        {
            ByteWidth = (uint)(count * sizeof(float)),
            Usage = Usage.Dynamic,
            BindFlags = (uint)BindFlag.ShaderResource,
            CPUAccessFlags = (uint)CpuAccessFlag.Write,
            MiscFlags = (uint)ResourceMiscFlag.BufferStructured,
            StructureByteStride = sizeof(float),
        };
        SilkMarshal.ThrowHResult(_device.CreateBuffer(&desc, (SubresourceData*)null, buf.GetAddressOf()));
        var s = new ShaderResourceViewDesc { Format = Format.FormatUnknown, ViewDimension = D3DSrvDimension.D3D11SrvDimensionBuffer };
        s.Anonymous.Buffer = new BufferSrv { FirstElement = 0, NumElements = (uint)count };
        ComPtr<ID3D11ShaderResourceView> sv = default;
        SilkMarshal.ThrowHResult(_device.CreateShaderResourceView((ID3D11Resource*)buf.Handle, &s, sv.GetAddressOf()));
        srv = sv;
        return buf;
    }

    private void UploadFloatBuffer(ComPtr<ID3D11Buffer> buf, float[] data)
    {
        MappedSubresource mapped = default;
        SilkMarshal.ThrowHResult(_context.Map((ID3D11Resource*)buf.Handle, 0, Map.WriteDiscard, 0, ref mapped));
        fixed (float* src = data)
            System.Buffer.MemoryCopy(src, mapped.PData, data.Length * sizeof(float), data.Length * sizeof(float));
        _context.Unmap((ID3D11Resource*)buf.Handle, 0);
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
        DisposeTarget(ref _trailTexA, ref _trailRtvA, ref _trailSrvA);
        DisposeTarget(ref _trailTexB, ref _trailRtvB, ref _trailSrvB);
        DisposeTarget(ref _maskTex, ref _maskRtv, ref _maskSrv);
        DisposeTarget(ref _screenTex, ref _screenRtv, ref _screenSrv);
        DisposeTarget(ref _bloomTexA, ref _bloomRtvA, ref _bloomSrvA);
        DisposeTarget(ref _bloomTexB, ref _bloomRtvB, ref _bloomSrvB);

        _trailTexA = CreateTarget(ctx.Width, ctx.Height, Format.FormatR16Float, out _trailRtvA, out _trailSrvA);
        _trailTexB = CreateTarget(ctx.Width, ctx.Height, Format.FormatR16Float, out _trailRtvB, out _trailSrvB);
        _maskTex = CreateTarget(ctx.Width, ctx.Height, Format.FormatR16Float, out _maskRtv, out _maskSrv);
        _screenTex = CreateTarget(ctx.Width, ctx.Height, Format.FormatR16G16B16A16Float, out _screenRtv, out _screenSrv);
        _texWidth = ctx.Width;
        _texHeight = ctx.Height;
        _bloomWidth = Math.Max(1, (ctx.Width + 1) / 2);
        _bloomHeight = Math.Max(1, (ctx.Height + 1) / 2);
        _bloomTexA = CreateTarget(_bloomWidth, _bloomHeight, Format.FormatR16G16B16A16Float, out _bloomRtvA, out _bloomSrvA);
        _bloomTexB = CreateTarget(_bloomWidth, _bloomHeight, Format.FormatR16G16B16A16Float, out _bloomRtvB, out _bloomSrvB);
        _readIsA = true;
        _clearTrails = true;
    }

    private void DisposeTarget(ref ComPtr<ID3D11Texture2D> tex, ref ComPtr<ID3D11RenderTargetView> rtv, ref ComPtr<ID3D11ShaderResourceView> srv)
    {
        srv.Dispose(); srv = default;
        rtv.Dispose(); rtv = default;
        tex.Dispose(); tex = default;
    }

    public void Render(GpuContext ctx, FrameInfo frame)
    {
        if (_clearTrails)
        {
            float* black = stackalloc float[4] { 0, 0, 0, 0 };
            _context.ClearRenderTargetView(_trailRtvA, black);
            _context.ClearRenderTargetView(_trailRtvB, black);
            _clearTrails = false;
        }

        UpdateSchedule((float)frame.TotalSeconds);
        UploadFloatBuffer(_triPBuffer, _triP);
        UploadFloatBuffer(_triCdfBuffer, _triCdf);
        UpdateConstants(ctx, frame);

        ID3D11Buffer* cb = _cb.Handle;
        _context.CSSetConstantBuffers(0, 1, &cb);
        _context.VSSetConstantBuffers(0, 1, &cb);
        _context.PSSetConstantBuffers(0, 1, &cb);

        ID3D11ShaderResourceView* trailRead = _readIsA ? _trailSrvA.Handle : _trailSrvB.Handle;
        ID3D11RenderTargetView* trailWriteRtv = _readIsA ? _trailRtvB.Handle : _trailRtvA.Handle;
        ID3D11ShaderResourceView* trailWriteSrv = _readIsA ? _trailSrvB.Handle : _trailSrvA.Handle;

        MoveParticles();
        RenderMask();

        SetViewport(ctx.Width, ctx.Height);
        FadeTrail(trailWriteRtv, trailRead);
        Deposit(trailWriteRtv);

        Colorize(trailWriteSrv);
        Bloom();
        SetViewport(ctx.Width, ctx.Height);
        Composite(ctx);

        _readIsA = !_readIsA;
    }

    private void UpdateConstants(GpuContext ctx, FrameInfo frame)
    {
        var sp = new SimParams
        {
            Res = new Vector2(ctx.Width, ctx.Height),
            Time = (float)frame.TotalSeconds,
            Dt = (float)Math.Clamp(frame.DeltaSeconds, 0, 1.0 / 20),
            ParticleCount = (uint)_activeCount,
            TriCount = (uint)_triCount,
            CdfTotal = _cdfTotal,
            NoiseScale = 3.0f,
            FieldDrift = 0.03f,
            Speed = _speed,
            TrailFade = _trailFade,
            DepositAmount = _deposit,
            TrailGain = 0.15f,
            Exposure = _exposure,
            BloomStrength = 0.85f,
            BloomThreshold = 0.5f,
            ColorMode = (uint)_colorMode,
            Inset = 0.90f,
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

    private void MoveParticles()
    {
        ID3D11UnorderedAccessView* uav = _particleUav.Handle;
        var srvs = stackalloc ID3D11ShaderResourceView*[2] { _triVertsSrv.Handle, _triCdfSrv.Handle };
        _context.CSSetShader(_moveCs, (ID3D11ClassInstance**)null, 0);
        _context.CSSetShaderResources(0, 2, srvs);
        _context.CSSetUnorderedAccessViews(0, 1, &uav, (uint*)null);
        _context.Dispatch((uint)((_activeCount + ThreadGroupSize - 1) / ThreadGroupSize), 1, 1);

        ID3D11UnorderedAccessView* nullUav = null;
        var nullSrvs = stackalloc ID3D11ShaderResourceView*[2] { null, null };
        _context.CSSetUnorderedAccessViews(0, 1, &nullUav, (uint*)null);
        _context.CSSetShaderResources(0, 2, nullSrvs);
        _context.CSSetShader((ID3D11ComputeShader*)null, (ID3D11ClassInstance**)null, 0);
    }

    private void RenderMask()
    {
        SetViewport(_texWidth, _texHeight);
        float* black = stackalloc float[4] { 0, 0, 0, 0 };
        _context.ClearRenderTargetView(_maskRtv, black);

        ID3D11RenderTargetView* rtv = _maskRtv.Handle;
        _context.OMSetRenderTargets(1, &rtv, (ID3D11DepthStencilView*)null);
        _context.OMSetBlendState((ID3D11BlendState*)null, (float*)null, 0xffffffff);
        _context.IASetInputLayout((ID3D11InputLayout*)null);
        _context.IASetPrimitiveTopology(D3DPrimitiveTopology.D3DPrimitiveTopologyTrianglelist);
        _context.VSSetShader(_maskVs, (ID3D11ClassInstance**)null, 0);
        _context.PSSetShader(_maskPs, (ID3D11ClassInstance**)null, 0);
        var srvs = stackalloc ID3D11ShaderResourceView*[2] { _triVertsSrv.Handle, _triPSrv.Handle };
        _context.VSSetShaderResources(0, 2, srvs);
        _context.Draw((uint)(_triCount * 3), 0);

        var nullSrvs = stackalloc ID3D11ShaderResourceView*[2] { null, null };
        _context.VSSetShaderResources(0, 2, nullSrvs);
    }

    private void FadeTrail(ID3D11RenderTargetView* target, ID3D11ShaderResourceView* source)
    {
        _context.OMSetBlendState((ID3D11BlendState*)null, (float*)null, 0xffffffff);
        _context.IASetInputLayout((ID3D11InputLayout*)null);
        _context.IASetPrimitiveTopology(D3DPrimitiveTopology.D3DPrimitiveTopologyTrianglelist);
        _context.VSSetShader(_fullscreenVs, (ID3D11ClassInstance**)null, 0);
        ID3D11SamplerState* samp = _sampler.Handle;
        _context.PSSetSamplers(0, 1, &samp);
        FullscreenPass(_fadePs, target, source);
    }

    private void Deposit(ID3D11RenderTargetView* target)
    {
        _context.OMSetRenderTargets(1, &target, (ID3D11DepthStencilView*)null);
        _context.OMSetBlendState(_additiveBlend, (float*)null, 0xffffffff);
        _context.IASetPrimitiveTopology(D3DPrimitiveTopology.D3DPrimitiveTopologyPointlist);
        _context.VSSetShader(_splatVs, (ID3D11ClassInstance**)null, 0);
        _context.PSSetShader(_splatPs, (ID3D11ClassInstance**)null, 0);
        var srvs = stackalloc ID3D11ShaderResourceView*[2] { _particleSrv.Handle, _maskSrv.Handle };
        _context.VSSetShaderResources(0, 2, srvs);
        ID3D11SamplerState* samp = _sampler.Handle;
        _context.VSSetSamplers(0, 1, &samp);
        _context.Draw((uint)_activeCount, 0);

        var nullSrvs = stackalloc ID3D11ShaderResourceView*[2] { null, null };
        _context.VSSetShaderResources(0, 2, nullSrvs);
    }

    private void Colorize(ID3D11ShaderResourceView* trailSource)
    {
        _context.OMSetBlendState((ID3D11BlendState*)null, (float*)null, 0xffffffff);
        _context.IASetPrimitiveTopology(D3DPrimitiveTopology.D3DPrimitiveTopologyTrianglelist);
        _context.VSSetShader(_fullscreenVs, (ID3D11ClassInstance**)null, 0);
        ID3D11SamplerState* samp = _sampler.Handle;
        _context.PSSetSamplers(0, 1, &samp);
        FullscreenPass(_colorizePs, _screenRtv.Handle, trailSource);
    }

    private void Bloom()
    {
        SetViewport(_bloomWidth, _bloomHeight);
        _context.IASetPrimitiveTopology(D3DPrimitiveTopology.D3DPrimitiveTopologyTrianglelist);
        _context.OMSetBlendState((ID3D11BlendState*)null, (float*)null, 0xffffffff);
        _context.VSSetShader(_fullscreenVs, (ID3D11ClassInstance**)null, 0);
        ID3D11SamplerState* samp = _sampler.Handle;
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
        var srvs = stackalloc ID3D11ShaderResourceView*[2] { _screenSrv.Handle, _bloomSrvA.Handle };
        _context.PSSetShaderResources(0, 2, srvs);
        ID3D11SamplerState* samp = _sampler.Handle;
        _context.PSSetSamplers(0, 1, &samp);
        _context.Draw(3, 0);
        var nullSrvs = stackalloc ID3D11ShaderResourceView*[2] { null, null };
        _context.PSSetShaderResources(0, 2, nullSrvs);
    }

    public void Dispose()
    {
        DisposeTarget(ref _bloomTexB, ref _bloomRtvB, ref _bloomSrvB);
        DisposeTarget(ref _bloomTexA, ref _bloomRtvA, ref _bloomSrvA);
        DisposeTarget(ref _screenTex, ref _screenRtv, ref _screenSrv);
        DisposeTarget(ref _maskTex, ref _maskRtv, ref _maskSrv);
        DisposeTarget(ref _trailTexB, ref _trailRtvB, ref _trailSrvB);
        DisposeTarget(ref _trailTexA, ref _trailRtvA, ref _trailSrvA);
        _sampler.Dispose();
        _additiveBlend.Dispose();
        _triCdfSrv.Dispose(); _triCdfBuffer.Dispose();
        _triPSrv.Dispose(); _triPBuffer.Dispose();
        _triVertsSrv.Dispose(); _triVertsBuffer.Dispose();
        _cb.Dispose();
        _particleSrv.Dispose(); _particleUav.Dispose(); _particleBuffer.Dispose();
        _tonemapPs.Dispose(); _blurVPs.Dispose(); _blurHPs.Dispose(); _brightPs.Dispose();
        _colorizePs.Dispose(); _splatPs.Dispose(); _fadePs.Dispose(); _maskPs.Dispose();
        _splatVs.Dispose(); _maskVs.Dispose(); _fullscreenVs.Dispose(); _moveCs.Dispose();
    }

    private const string ShaderSource = """
        cbuffer CB : register(b0)
        {
            float2 Res;
            float Time;
            float Dt;
            uint ParticleCount;
            uint TriCount;
            float CdfTotal;
            float NoiseScale;
            float FieldDrift;
            float Speed;
            float TrailFade;
            float DepositAmount;
            float TrailGain;
            float Exposure;
            float BloomStrength;
            float BloomThreshold;
            uint ColorMode;
            float Inset;
            float Pad0;
            float Pad1;
        };

        struct Particle { float2 pos; float age; float maxAge; float seed; float _p; };

        RWStructuredBuffer<Particle> ParticlesRW : register(u0);
        StructuredBuffer<Particle> Particles : register(t0);
        StructuredBuffer<float2> TriVerts : register(t0);
        StructuredBuffer<float> TriCdf : register(t1);
        StructuredBuffer<float> TriP : register(t1);
        Texture2D Tex0 : register(t0);
        Texture2D MaskTex : register(t1);
        Texture2D Tex1 : register(t1);
        SamplerState Samp : register(s0);

        static const float TAU = 6.2831853;

        float hashU(uint n)
        {
            n = (n << 13) ^ n;
            n = n * (n * n * 15731u + 789221u) + 1376312589u;
            return (n & 0x7fffffffu) / 2147483647.0;
        }

        float hash21(float2 p) { p = frac(p * float2(123.34, 345.45)); p += dot(p, p + 34.345); return frac(p.x * p.y); }
        float vnoise(float2 p)
        {
            float2 i = floor(p), f = frac(p);
            float2 u = f * f * (3.0 - 2.0 * f);
            float a = hash21(i), b = hash21(i + float2(1, 0)), c = hash21(i + float2(0, 1)), d = hash21(i + float2(1, 1));
            return lerp(lerp(a, b, u.x), lerp(c, d, u.x), u.y);
        }
        float fbm(float2 p) { float s = 0, a = 0.5; [unroll] for (int k = 0; k < 3; k++) { s += a * vnoise(p); p *= 2.0; a *= 0.5; } return s; }
        float2 curl(float2 p)
        {
            float e = 0.01;
            float n1 = fbm(p + float2(0, e)), n2 = fbm(p - float2(0, e));
            float n3 = fbm(p + float2(e, 0)), n4 = fbm(p - float2(e, 0));
            return float2(n1 - n2, -(n3 - n4)) / (2.0 * e);
        }

        // Respawn: inverse-CDF sample a tile weighted by (P*area), then a point in it.
        float2 respawn(uint i, float t)
        {
            if (CdfTotal < 1e-6) return float2(-1, -1);
            float u = hashU(i * 747796405u + (uint)(t * 60.0)) * CdfTotal;

            uint lo = 0, hi = TriCount - 1;
            [loop] while (lo < hi)
            {
                uint mid = (lo + hi) >> 1;
                if (TriCdf[mid] > u) hi = mid; else lo = mid + 1;
            }
            uint tri = lo;

            float2 A = TriVerts[tri * 3 + 0];
            float2 B = TriVerts[tri * 3 + 1];
            float2 C = TriVerts[tri * 3 + 2];
            float r1 = hashU(i * 2654435761u + (uint)(t * 97.0));
            float r2 = hashU(i * 40503u + (uint)(t * 131.0));
            float su = sqrt(r1);
            return A * (1.0 - su) + B * (su * (1.0 - r2)) + C * (su * r2);
        }

        [numthreads(256, 1, 1)]
        void MoveCS(uint3 tid : SV_DispatchThreadID)
        {
            uint i = tid.x;
            if (i >= ParticleCount) return;

            Particle p = ParticlesRW[i];
            float2 v = curl(p.pos * NoiseScale + FieldDrift * Time);
            float len = length(v);
            float2 dir = len > 1e-6 ? v / len : float2(1, 0);
            p.pos += dir * Speed * Dt;
            p.age += Dt;

            bool dead = p.age > p.maxAge || p.pos.x < 0.0 || p.pos.x > 1.0 || p.pos.y < 0.0 || p.pos.y > 1.0;
            if (dead)
            {
                p.pos = respawn(i, Time);
                p.age = 0.0;
                p.maxAge = 1.0 + 2.0 * hashU(i * 22695477u + (uint)(Time * 13.0));
                p.seed = frac(p.seed + 0.618);
            }
            ParticlesRW[i] = p;
        }

        // ---- P-mask: draw the tiles, inset toward their centroid, writing P ----
        struct MaskOut { float4 pos : SV_Position; float p : COLOR0; };
        MaskOut MaskVS(uint vid : SV_VertexID)
        {
            uint tri = vid / 3u;
            uint c = vid % 3u;
            float2 v = TriVerts[tri * 3u + c];
            float2 cen = (TriVerts[tri * 3u] + TriVerts[tri * 3u + 1u] + TriVerts[tri * 3u + 2u]) / 3.0;
            float2 pos = lerp(cen, v, Inset);
            MaskOut o;
            o.pos = float4(pos.x * 2.0 - 1.0, 1.0 - pos.y * 2.0, 0, 1);
            o.p = TriP[tri];
            return o;
        }
        float4 MaskPS(MaskOut i) : SV_Target { return float4(i.p, 0, 0, 1); }

        struct FSOut { float4 pos : SV_Position; float2 uv : TEXCOORD0; };
        FSOut FullscreenVS(uint vid : SV_VertexID)
        {
            FSOut o;
            o.uv = float2((vid << 1) & 2, vid & 2);
            o.pos = float4(o.uv * float2(2, -2) + float2(-1, 1), 0, 1);
            return o;
        }

        float4 FadePS(FSOut i) : SV_Target
        {
            float c = max(Tex0.SampleLevel(Samp, i.uv, 0).r, 0.0);
            return float4(c * (1.0 - TrailFade), 0, 0, 1);
        }

        // ---- Deposit: particle brightness scaled by the P-mask at its location ----
        struct SplatOut { float4 pos : SV_Position; float amt : COLOR0; };
        SplatOut SplatVS(uint vid : SV_VertexID)
        {
            Particle p = Particles[vid];
            float pmask = MaskTex.SampleLevel(Samp, p.pos, 0).r;
            float life = saturate(1.0 - p.age / max(p.maxAge, 0.001)) * saturate(p.age * 6.0);
            SplatOut o;
            o.pos = float4(p.pos.x * 2.0 - 1.0, 1.0 - p.pos.y * 2.0, 0, 1);
            o.amt = DepositAmount * pmask * life;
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

        float4 ColorizePS(FSOut i) : SV_Target
        {
            float raw = Tex0.SampleLevel(Samp, i.uv, 0).r;
            float t = saturate(raw * TrailGain);
            float3 col = palette(ColorMode, t);
            return float4(col * (0.3 + 1.9 * t), 1.0);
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
