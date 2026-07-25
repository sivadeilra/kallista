using System.Numerics;
using Kallista.Canvas;
using Kallista.Gpu;
using Silk.NET.Core.Native;
using Silk.NET.Direct3D11;
using Silk.NET.DXGI;

namespace Kallista.Exhibits.GpuStrange;

/// <summary>
/// Strange — the shape of deterministic chaos. Around two million particles live in a GPU
/// structured buffer; a compute shader flows each one along a 3-D strange-attractor ODE
/// (Lorenz, Aizawa, Thomas, Halvorsen) with a fixed-step midpoint integrator. Trajectories
/// are chaotic yet bounded, so the particles trace out the attractor's intricate eternal
/// form. Each is projected through a slowly rotating orthographic camera into a floating-point
/// HDR buffer, faded (leaving comet trails), bloomed and tonemapped. Nothing but the per-frame
/// constants ever leaves the GPU. New territory for the gallery: continuous-time chaos.
/// </summary>
public sealed unsafe class GpuStrangeSketch : IGpuSketch, IConfigurableSketch
{
    private const int ParticleCount = 2_000_000;
    private const int ThreadGroupSize = 256;

    private static readonly string[] AttractorNames = { "Lorenz", "Aizawa", "Thomas", "Halvorsen", "Dadras", "Chen" };
    private static readonly string[] ColorModeNames = { "Ember", "Aurora", "Ice", "Confetti" };

    public string Title => "Kallista · Strange";

    private int _attractor;
    private int _colorMode;
    private float _exposure = 1.2f;

    public IReadOnlyList<SketchOption> Options => new[]
    {
        new SketchOption { Name = "Attractor", Choices = AttractorNames, DefaultIndex = 0, OnSelected = i => _attractor = i },
        new SketchOption { Name = "Color", Choices = ColorModeNames, DefaultIndex = 0, OnSelected = i => _colorMode = i },
    };

    public IReadOnlyList<SketchSlider> Sliders => new[]
    {
        new SketchSlider { Name = "Exposure", Min = 0.4, Max = 3, Default = 1.2, Format = "0.00", OnChanged = v => _exposure = (float)v },
    };

    private readonly Random _rng = new();

    private ComPtr<ID3D11Device> _device;
    private ComPtr<ID3D11DeviceContext> _context;

    private ComPtr<ID3D11ComputeShader> _simCs;
    private ComPtr<ID3D11VertexShader> _fullscreenVs;
    private ComPtr<ID3D11VertexShader> _particleVs;
    private ComPtr<ID3D11PixelShader> _fadeClampPs;
    private ComPtr<ID3D11PixelShader> _particlePs;
    private ComPtr<ID3D11PixelShader> _brightPs;
    private ComPtr<ID3D11PixelShader> _blurHPs;
    private ComPtr<ID3D11PixelShader> _blurVPs;
    private ComPtr<ID3D11PixelShader> _tonemapPs;

    private ComPtr<ID3D11Buffer> _particleBuffer;
    private ComPtr<ID3D11UnorderedAccessView> _particleUav;
    private ComPtr<ID3D11ShaderResourceView> _particleSrv;
    private ComPtr<ID3D11Buffer> _cb;

    private ComPtr<ID3D11BlendState> _additiveBlend;
    private ComPtr<ID3D11SamplerState> _sampler;

    private ComPtr<ID3D11Texture2D> _accumTexA;
    private ComPtr<ID3D11RenderTargetView> _accumRtvA;
    private ComPtr<ID3D11ShaderResourceView> _accumSrvA;
    private ComPtr<ID3D11Texture2D> _accumTexB;
    private ComPtr<ID3D11RenderTargetView> _accumRtvB;
    private ComPtr<ID3D11ShaderResourceView> _accumSrvB;
    private bool _readIsA = true;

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
        public Vector2 Resolution;
        public float Time;
        public float Dt;
        public uint Attractor;
        public uint ColorMode;
        public float TrailFade;
        public float Exposure;
        public float BloomStrength;
        public float BloomThreshold;
        public float Intensity;
        public float Pad0;
    }

    private struct Particle
    {
        public float PosX, PosY, PosZ;
        public float Age;
        public float MaxAge;
        public float Seed;
    }

    public void Initialize(GpuContext ctx)
    {
        _device = ctx.Device;
        _context = ctx.Context;
        CompileShaders(ctx);
        CreateParticleBuffer(ctx);
        CreateConstantBuffer();
        CreateBlendState();
        CreateSampler();
        CreateSizedResources(ctx);
    }

    private void CompileShaders(GpuContext ctx)
    {
        byte[] cs = ctx.Compile(ShaderSource, "SimulateCS", "cs_5_0");
        byte[] fsVs = ctx.Compile(ShaderSource, "FullscreenVS", "vs_5_0");
        byte[] pVs = ctx.Compile(ShaderSource, "ParticleVS", "vs_5_0");
        byte[] fadeClampPs = ctx.Compile(ShaderSource, "FadeClampPS", "ps_5_0");
        byte[] pPs = ctx.Compile(ShaderSource, "ParticlePS", "ps_5_0");
        byte[] brightPs = ctx.Compile(ShaderSource, "BrightPS", "ps_5_0");
        byte[] blurHPs = ctx.Compile(ShaderSource, "BlurHPS", "ps_5_0");
        byte[] blurVPs = ctx.Compile(ShaderSource, "BlurVPS", "ps_5_0");
        byte[] tmPs = ctx.Compile(ShaderSource, "TonemapPS", "ps_5_0");

        fixed (byte* p = cs) SilkMarshal.ThrowHResult(_device.CreateComputeShader(p, (nuint)cs.Length, (ID3D11ClassLinkage*)null, _simCs.GetAddressOf()));
        fixed (byte* p = fsVs) SilkMarshal.ThrowHResult(_device.CreateVertexShader(p, (nuint)fsVs.Length, (ID3D11ClassLinkage*)null, _fullscreenVs.GetAddressOf()));
        fixed (byte* p = pVs) SilkMarshal.ThrowHResult(_device.CreateVertexShader(p, (nuint)pVs.Length, (ID3D11ClassLinkage*)null, _particleVs.GetAddressOf()));
        fixed (byte* p = fadeClampPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)fadeClampPs.Length, (ID3D11ClassLinkage*)null, _fadeClampPs.GetAddressOf()));
        fixed (byte* p = pPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)pPs.Length, (ID3D11ClassLinkage*)null, _particlePs.GetAddressOf()));
        fixed (byte* p = brightPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)brightPs.Length, (ID3D11ClassLinkage*)null, _brightPs.GetAddressOf()));
        fixed (byte* p = blurHPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)blurHPs.Length, (ID3D11ClassLinkage*)null, _blurHPs.GetAddressOf()));
        fixed (byte* p = blurVPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)blurVPs.Length, (ID3D11ClassLinkage*)null, _blurVPs.GetAddressOf()));
        fixed (byte* p = tmPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)tmPs.Length, (ID3D11ClassLinkage*)null, _tonemapPs.GetAddressOf()));
    }

    private void CreateParticleBuffer(GpuContext ctx)
    {
        var particles = new Particle[ParticleCount];
        for (int i = 0; i < ParticleCount; i++)
        {
            float maxAge = 4f + (float)_rng.NextDouble() * 10f;
            particles[i] = new Particle
            {
                PosX = ((float)_rng.NextDouble() - 0.5f) * 6f,
                PosY = ((float)_rng.NextDouble() - 0.5f) * 6f,
                PosZ = 25f + ((float)_rng.NextDouble() - 0.5f) * 6f,
                Age = (float)_rng.NextDouble() * maxAge,
                MaxAge = maxAge,
                Seed = (float)_rng.NextDouble(),
            };
        }

        var desc = new BufferDesc
        {
            ByteWidth = (uint)(ParticleCount * sizeof(Particle)),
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
        uav.Anonymous.Buffer = new BufferUav { FirstElement = 0, NumElements = ParticleCount, Flags = 0 };
        SilkMarshal.ThrowHResult(_device.CreateUnorderedAccessView((ID3D11Resource*)_particleBuffer.Handle, &uav, _particleUav.GetAddressOf()));

        var srv = new ShaderResourceViewDesc { Format = Format.FormatUnknown, ViewDimension = D3DSrvDimension.D3D11SrvDimensionBuffer };
        srv.Anonymous.Buffer = new BufferSrv { FirstElement = 0, NumElements = ParticleCount };
        SilkMarshal.ThrowHResult(_device.CreateShaderResourceView((ID3D11Resource*)_particleBuffer.Handle, &srv, _particleSrv.GetAddressOf()));
    }

    private void CreateConstantBuffer()
    {
        var desc = new BufferDesc
        {
            ByteWidth = (uint)((sizeof(SimParams) + 15) & ~15),
            Usage = Usage.Dynamic,
            BindFlags = (uint)BindFlag.ConstantBuffer,
            CPUAccessFlags = (uint)CpuAccessFlag.Write,
        };
        SilkMarshal.ThrowHResult(_device.CreateBuffer(&desc, (SubresourceData*)null, _cb.GetAddressOf()));
    }

    private void CreateBlendState()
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
    }

    private void CreateSampler()
    {
        var desc = new SamplerDesc
        {
            Filter = Filter.MinMagMipLinear,
            AddressU = TextureAddressMode.Clamp,
            AddressV = TextureAddressMode.Clamp,
            AddressW = TextureAddressMode.Clamp,
            ComparisonFunc = ComparisonFunc.Never,
            MinLOD = 0,
            MaxLOD = float.MaxValue,
        };
        SilkMarshal.ThrowHResult(_device.CreateSamplerState(&desc, _sampler.GetAddressOf()));
    }

    public void Resize(GpuContext ctx) => CreateSizedResources(ctx);

    private ComPtr<ID3D11Texture2D> CreateColorTarget(int w, int h, out ComPtr<ID3D11RenderTargetView> rtv, out ComPtr<ID3D11ShaderResourceView> srv)
    {
        ComPtr<ID3D11Texture2D> tex = default;
        var desc = new Texture2DDesc
        {
            Width = (uint)w, Height = (uint)h, MipLevels = 1, ArraySize = 1,
            Format = Format.FormatR16G16B16A16Float, SampleDesc = new SampleDesc(1, 0),
            Usage = Usage.Default, BindFlags = (uint)(BindFlag.RenderTarget | BindFlag.ShaderResource),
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

    private void CreateSizedResources(GpuContext ctx)
    {
        _accumSrvA.Dispose(); _accumSrvA = default; _accumRtvA.Dispose(); _accumRtvA = default; _accumTexA.Dispose(); _accumTexA = default;
        _accumSrvB.Dispose(); _accumSrvB = default; _accumRtvB.Dispose(); _accumRtvB = default; _accumTexB.Dispose(); _accumTexB = default;
        _bloomSrvA.Dispose(); _bloomSrvA = default; _bloomRtvA.Dispose(); _bloomRtvA = default; _bloomTexA.Dispose(); _bloomTexA = default;
        _bloomSrvB.Dispose(); _bloomSrvB = default; _bloomRtvB.Dispose(); _bloomRtvB = default; _bloomTexB.Dispose(); _bloomTexB = default;

        _accumTexA = CreateColorTarget(ctx.Width, ctx.Height, out _accumRtvA, out _accumSrvA);
        _accumTexB = CreateColorTarget(ctx.Width, ctx.Height, out _accumRtvB, out _accumSrvB);
        _readIsA = true;

        _bloomWidth = Math.Max(1, (ctx.Width + 1) / 2);
        _bloomHeight = Math.Max(1, (ctx.Height + 1) / 2);
        _bloomTexA = CreateColorTarget(_bloomWidth, _bloomHeight, out _bloomRtvA, out _bloomSrvA);
        _bloomTexB = CreateColorTarget(_bloomWidth, _bloomHeight, out _bloomRtvB, out _bloomSrvB);

        float* black = stackalloc float[4] { 0, 0, 0, 0 };
        _context.ClearRenderTargetView(_accumRtvA, black);
        _context.ClearRenderTargetView(_accumRtvB, black);
    }

    public void Render(GpuContext ctx, FrameInfo frame)
    {
        UpdateConstants(ctx, frame);

        ID3D11Buffer* cb = _cb.Handle;
        _context.CSSetConstantBuffers(0, 1, &cb);
        _context.VSSetConstantBuffers(0, 1, &cb);
        _context.PSSetConstantBuffers(0, 1, &cb);

        SimulateParticles();

        ID3D11ShaderResourceView* readSrv = _readIsA ? _accumSrvA.Handle : _accumSrvB.Handle;
        ID3D11RenderTargetView* writeRtv = _readIsA ? _accumRtvB.Handle : _accumRtvA.Handle;
        ID3D11ShaderResourceView* writeSrv = _readIsA ? _accumSrvB.Handle : _accumSrvA.Handle;

        SetViewport(ctx.Width, ctx.Height);
        FadeClamp(writeRtv, readSrv);
        DrawParticles(writeRtv);
        Bloom(writeSrv);
        SetViewport(ctx.Width, ctx.Height);
        Composite(ctx, writeSrv);

        _readIsA = !_readIsA;
    }

    private void UpdateConstants(GpuContext ctx, FrameInfo frame)
    {
        var sp = new SimParams
        {
            Resolution = new Vector2(ctx.Width, ctx.Height),
            Time = (float)frame.TotalSeconds,
            Dt = (float)Math.Clamp(frame.DeltaSeconds, 0, 1.0 / 20),
            Attractor = (uint)_attractor,
            ColorMode = (uint)_colorMode,
            TrailFade = 0.09f,
            Exposure = _exposure,
            BloomStrength = 0.4f,
            BloomThreshold = 0.6f,
            Intensity = 0.0035f,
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
        _context.Dispatch((uint)((ParticleCount + ThreadGroupSize - 1) / ThreadGroupSize), 1, 1);
        ID3D11UnorderedAccessView* nullUav = null;
        _context.CSSetUnorderedAccessViews(0, 1, &nullUav, (uint*)null);
        _context.CSSetShader((ID3D11ComputeShader*)null, (ID3D11ClassInstance**)null, 0);
    }

    private void FadeClamp(ID3D11RenderTargetView* target, ID3D11ShaderResourceView* source)
    {
        _context.OMSetBlendState((ID3D11BlendState*)null, (float*)null, 0xffffffff);
        _context.IASetInputLayout((ID3D11InputLayout*)null);
        _context.IASetPrimitiveTopology(D3DPrimitiveTopology.D3DPrimitiveTopologyTrianglelist);
        _context.VSSetShader(_fullscreenVs, (ID3D11ClassInstance**)null, 0);
        ID3D11SamplerState* samp = _sampler.Handle;
        _context.PSSetSamplers(0, 1, &samp);
        FullscreenPass(_fadeClampPs, target, source);
    }

    private void DrawParticles(ID3D11RenderTargetView* target)
    {
        _context.OMSetRenderTargets(1, &target, (ID3D11DepthStencilView*)null);
        _context.OMSetBlendState(_additiveBlend, (float*)null, 0xffffffff);
        _context.IASetPrimitiveTopology(D3DPrimitiveTopology.D3DPrimitiveTopologyPointlist);
        _context.VSSetShader(_particleVs, (ID3D11ClassInstance**)null, 0);
        _context.PSSetShader(_particlePs, (ID3D11ClassInstance**)null, 0);
        ID3D11ShaderResourceView* srv = _particleSrv.Handle;
        _context.VSSetShaderResources(0, 1, &srv);
        _context.Draw(ParticleCount, 0);
        ID3D11ShaderResourceView* nullSrv = null;
        _context.VSSetShaderResources(0, 1, &nullSrv);
    }

    private void Bloom(ID3D11ShaderResourceView* accumSource)
    {
        SetViewport(_bloomWidth, _bloomHeight);
        _context.IASetPrimitiveTopology(D3DPrimitiveTopology.D3DPrimitiveTopologyTrianglelist);
        _context.OMSetBlendState((ID3D11BlendState*)null, (float*)null, 0xffffffff);
        _context.VSSetShader(_fullscreenVs, (ID3D11ClassInstance**)null, 0);
        ID3D11SamplerState* samp = _sampler.Handle;
        _context.PSSetSamplers(0, 1, &samp);
        FullscreenPass(_brightPs, _bloomRtvA.Handle, accumSource);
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

    private void Composite(GpuContext ctx, ID3D11ShaderResourceView* accumSource)
    {
        ID3D11RenderTargetView* backbuffer = ctx.BackbufferRtv.Handle;
        _context.OMSetRenderTargets(1, &backbuffer, (ID3D11DepthStencilView*)null);
        _context.OMSetBlendState((ID3D11BlendState*)null, (float*)null, 0xffffffff);
        _context.IASetPrimitiveTopology(D3DPrimitiveTopology.D3DPrimitiveTopologyTrianglelist);
        _context.VSSetShader(_fullscreenVs, (ID3D11ClassInstance**)null, 0);
        _context.PSSetShader(_tonemapPs, (ID3D11ClassInstance**)null, 0);
        ID3D11ShaderResourceView* bloom = _bloomSrvA.Handle;
        ID3D11SamplerState* samp = _sampler.Handle;
        _context.PSSetShaderResources(0, 1, &accumSource);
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
        _accumSrvB.Dispose(); _accumRtvB.Dispose(); _accumTexB.Dispose();
        _accumSrvA.Dispose(); _accumRtvA.Dispose(); _accumTexA.Dispose();
        _sampler.Dispose(); _additiveBlend.Dispose(); _cb.Dispose();
        _particleSrv.Dispose(); _particleUav.Dispose(); _particleBuffer.Dispose();
        _tonemapPs.Dispose(); _blurVPs.Dispose(); _blurHPs.Dispose(); _brightPs.Dispose();
        _particlePs.Dispose(); _fadeClampPs.Dispose(); _particleVs.Dispose(); _fullscreenVs.Dispose(); _simCs.Dispose();
    }

    private const string ShaderSource = """
        cbuffer SimCB : register(b0)
        {
            float2 Resolution;
            float Time;
            float Dt;
            uint Attractor;
            uint ColorMode;
            float TrailFade;
            float Exposure;
            float BloomStrength;
            float BloomThreshold;
            float Intensity;
            float _pad0;
        };

        struct Particle { float3 pos; float age; float maxAge; float seed; };

        RWStructuredBuffer<Particle> ParticlesRW : register(u0);
        StructuredBuffer<Particle> ParticlesRO : register(t0);

        float3 sanitize(float3 c)
        {
            return float3(
                c.x > 0.0 ? min(c.x, 32.0) : 0.0,
                c.y > 0.0 ? min(c.y, 32.0) : 0.0,
                c.z > 0.0 ? min(c.z, 32.0) : 0.0);
        }

        float hash11(float n) { return frac(sin(n * 127.1) * 43758.5453123); }

        float3 hsv2rgb(float3 c)
        {
            float3 rgb = clamp(abs(fmod(c.x * 6.0 + float3(0, 4, 2), 6.0) - 3.0) - 1.0, 0.0, 1.0);
            rgb = rgb * rgb * (3.0 - 2.0 * rgb);
            return c.z * lerp(float3(1, 1, 1), rgb, c.y);
        }

        float3 palette(float t, float3 a, float3 b, float3 c, float3 d)
        {
            return a + b * cos(6.2831853 * (c * t + d));
        }

        // ---- Attractor vector fields (continuous-time chaos) ----
        float3 deriv(float3 p, uint a)
        {
            if (a == 0) // Lorenz
                return float3(10.0 * (p.y - p.x), p.x * (28.0 - p.z) - p.y, p.x * p.y - 2.6667 * p.z);
            if (a == 1) // Aizawa
            {
                float aa = 0.95, bb = 0.7, cc = 0.6, dd = 3.5, ee = 0.25, ff = 0.1;
                float x = p.x, y = p.y, z = p.z;
                return float3((z - bb) * x - dd * y,
                              dd * x + (z - bb) * y,
                              cc + aa * z - z * z * z / 3.0 - (x * x + y * y) * (1.0 + ee * z) + ff * z * x * x * x);
            }
            if (a == 2) // Thomas (cyclically symmetric)
            {
                float b = 0.208;
                return float3(sin(p.y) - b * p.x, sin(p.z) - b * p.y, sin(p.x) - b * p.z);
            }
            if (a == 3) // Halvorsen
            {
                float av = 1.4;
                return float3(-av * p.x - 4.0 * p.y - 4.0 * p.z - p.y * p.y,
                              -av * p.y - 4.0 * p.z - 4.0 * p.x - p.z * p.z,
                              -av * p.z - 4.0 * p.x - 4.0 * p.y - p.x * p.x);
            }
            if (a == 4) // Dadras
            {
                float aa = 3.0, bb = 2.7, cc = 1.7, dd = 2.0, ee = 9.0;
                return float3(p.y - aa * p.x + bb * p.y * p.z,
                              cc * p.y - p.x * p.z + p.z,
                              dd * p.x * p.y - ee * p.z);
            }
            // Chen (double-scroll)
            float ca = 35.0, cb = 3.0, cc2 = 28.0;
            return float3(ca * (p.y - p.x),
                          (cc2 - ca) * p.x - p.x * p.z + cc2 * p.y,
                          p.x * p.y - cb * p.z);
        }

        float dtFor(uint a)      { return a == 0 ? 0.0045 : (a == 1 ? 0.009 : (a == 2 ? 0.022 : (a == 3 ? 0.006 : (a == 4 ? 0.004 : 0.0022)))); }
        float3 centerFor(uint a) { return a == 0 ? float3(0, 0, 25) : (a == 1 ? float3(0, 0, 0.2) : (a == 3 ? float3(-2.5, -2.5, -2.5) : (a == 5 ? float3(0, 0, 24) : float3(0, 0, 0)))); }
        float scaleFor(uint a)   { return a == 0 ? 1.0 / 30.0 : (a == 1 ? 1.0 / 2.1 : (a == 2 ? 1.0 / 5.5 : (a == 3 ? 1.0 / 13.0 : (a == 4 ? 1.0 / 22.0 : 1.0 / 34.0)))); }
        float3 boundFor(uint a)  { return a == 0 ? float3(40, 45, 45) : (a == 1 ? float3(3, 3, 3) : (a == 2 ? float3(9, 9, 9) : (a == 3 ? float3(16, 16, 16) : (a == 4 ? float3(50, 50, 50) : float3(60, 60, 70))))); }

        float3 seedFor(uint a, float s, float t)
        {
            float3 r = float3(hash11(s + t), hash11(s * 1.7 + t * 0.3), hash11(s * 2.3 + t * 0.7)) - 0.5;
            if (a == 0) return float3(0, 0, 25) + r * 4.0;
            if (a == 1) return r * 0.6;
            if (a == 2) return r * 8.0;
            if (a == 3) return float3(-1.5, -1.5, -1.5) + r * 3.0;
            if (a == 4) return r * 6.0;
            return float3(0, 0, 24) + r * 6.0;  // Chen
        }

        [numthreads(256, 1, 1)]
        void SimulateCS(uint3 tid : SV_DispatchThreadID)
        {
            uint i = tid.x;
            if (i >= 2000000u) return;

            Particle p = ParticlesRW[i];
            uint a = Attractor;
            float h = dtFor(a);
            [loop] for (int s = 0; s < 6; s++)
            {
                float3 k1 = deriv(p.pos, a);
                float3 k2 = deriv(p.pos + 0.5 * h * k1, a);   // midpoint (RK2)
                p.pos += h * k2;
            }
            p.age += Dt;

            float3 c = centerFor(a), b = boundFor(a);
            bool alive = p.age <= p.maxAge &&
                         abs(p.pos.x - c.x) < b.x && abs(p.pos.y - c.y) < b.y && abs(p.pos.z - c.z) < b.z;
            if (!alive)
            {
                float sd = p.seed;
                p.pos = seedFor(a, sd, Time);
                p.age = 0.0;
                p.maxAge = 4.0 + 10.0 * hash11(sd * 3.1 + Time);
                p.seed = frac(sd + 0.6180339887);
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

        Texture2D Tex0 : register(t0);
        Texture2D Tex1 : register(t1);
        SamplerState Samp : register(s0);

        float4 FadeClampPS(FSOut i) : SV_Target
        {
            float3 c = sanitize(Tex0.Sample(Samp, i.uv).rgb);
            return float4(c * (1.0 - TrailFade), 1.0);
        }

        float3 strangeColor(uint mode, float spd, float depth, float seed)
        {
            if (mode == 0) // Ember: slow=blue, fast=orange
            {
                float k = saturate(spd * 0.9);
                return lerp(float3(0.15, 0.35, 1.1), float3(1.5, 0.55, 0.15), k);
            }
            if (mode == 1) // Aurora by depth
                return palette(depth * 0.8 + Time * 0.02, float3(0.5, 0.5, 0.5), float3(0.5, 0.5, 0.5),
                               float3(1, 1, 1), float3(0.0, 0.33, 0.60)) * 1.2;
            if (mode == 2) // Ice
                return lerp(float3(0.10, 0.22, 0.55), float3(0.75, 0.92, 1.25), saturate(spd * 0.8));
            float h = frac(seed);   // Confetti
            return hsv2rgb(float3(h, 0.8, 1.0));
        }

        struct POut { float4 pos : SV_Position; float4 color : COLOR0; };
        POut ParticleVS(uint vid : SV_VertexID)
        {
            Particle p = ParticlesRO[vid];
            uint a = Attractor;
            float3 q = (p.pos - centerFor(a)) * scaleFor(a);

            // Slow yaw + fixed tilt to reveal the 3-D form.
            float yaw = Time * 0.10;
            float cy = cos(yaw), sy = sin(yaw);
            float3 r1 = float3(q.x * cy + q.z * sy, q.y, -q.x * sy + q.z * cy);
            float ct = cos(0.42), st = sin(0.42);
            float3 r = float3(r1.x, r1.y * ct - r1.z * st, r1.y * st + r1.z * ct);

            float aspect = Resolution.x / max(Resolution.y, 1.0);
            float2 ndc = float2(r.x / aspect, r.y) * 0.9;

            POut o;
            o.pos = float4(ndc, 0, 1);

            float spd = length(deriv(p.pos, a)) * scaleFor(a);
            float depth = saturate(r.z * 0.5 + 0.5);
            float lifeT = p.age / max(p.maxAge, 0.001);
            float fadeIn = saturate(p.age * 3.0);
            float fadeOut = saturate(1.0 - lifeT);
            float3 rgb = sanitize(strangeColor(ColorMode, spd, depth, p.seed));
            float intensity = Intensity * fadeIn * fadeOut * (0.45 + 0.55 * depth);
            o.color = float4(rgb * intensity, 1);
            return o;
        }

        float4 ParticlePS(POut i) : SV_Target { return i.color; }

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
            float2 o1 = dir * 1.3846153846, o2 = dir * 3.2307692308;
            sum += Tex0.Sample(Samp, uv + o1).rgb * 0.3162162162;
            sum += Tex0.Sample(Samp, uv - o1).rgb * 0.3162162162;
            sum += Tex0.Sample(Samp, uv + o2).rgb * 0.0702702703;
            sum += Tex0.Sample(Samp, uv - o2).rgb * 0.0702702703;
            return sum;
        }
        float4 BlurHPS(FSOut i) : SV_Target { float2 t = 2.0 / Resolution; return float4(blur13(i.uv, float2(t.x, 0)), 1.0); }
        float4 BlurVPS(FSOut i) : SV_Target { float2 t = 2.0 / Resolution; return float4(blur13(i.uv, float2(0, t.y)), 1.0); }

        float4 TonemapPS(FSOut i) : SV_Target
        {
            float3 acc = sanitize(Tex0.Sample(Samp, i.uv).rgb);
            float3 bloom = sanitize(Tex1.Sample(Samp, i.uv).rgb);
            float3 hdr = (acc + bloom * BloomStrength) * Exposure;
            float3 mapped = 1.0 - exp(-hdr);
            mapped = pow(max(mapped, 0.0), 1.0 / 2.2);
            float2 q = i.uv - 0.5;
            float vig = smoothstep(0.95, 0.35, length(q));
            mapped *= lerp(0.80, 1.0, vig);
            return float4(mapped, 1.0);
        }
        """;
}
