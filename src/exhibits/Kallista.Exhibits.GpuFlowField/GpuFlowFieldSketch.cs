using System.Numerics;
using Kallista.Canvas;
using Kallista.Gpu;
using Silk.NET.Core.Native;
using Silk.NET.Direct3D11;
using Silk.NET.DXGI;

namespace Kallista.Exhibits.GpuFlowField;

/// <summary>
/// A fully GPU-resident flow field. Around 1.5 million particles live in a GPU
/// structured buffer; a compute shader advances them each frame through a
/// divergence-free curl-noise field (so the motion reads as an incompressible
/// fluid). The particles are drawn as additive points into a floating-point HDR
/// accumulation texture whose contents gently fade every frame, building luminous
/// trails, which a final tonemap pass grades into the swapchain. Nothing but the
/// per-frame constants ever leaves the GPU.
/// </summary>
public sealed unsafe class GpuFlowFieldSketch : IGpuSketch, IConfigurableSketch
{
    private const int ParticleCount = 1_500_000;
    private const int ThreadGroupSize = 256;

    private static readonly string[] ColorModeNames =
    {
        "Direction",   // hue by flow direction
        "Position",    // spatial spectrum
        "Aurora",      // curated cosine palette
        "Ember",       // age: hot to cool
        "Ink",         // monochrome, form from density
        "Confetti",    // per-particle random hue
    };

    public string Title => "Kallista · GPU Flow Field";

    private int _colorMode;

    public IReadOnlyList<SketchOption> Options => new[]
    {
        new SketchOption
        {
            Name = "Color",
            Choices = ColorModeNames,
            DefaultIndex = 0,
            OnSelected = i => _colorMode = i,
        },
    };

    private readonly Random _rng = new();

    private ComPtr<ID3D11Device> _device;
    private ComPtr<ID3D11DeviceContext> _context;

    private ComPtr<ID3D11ComputeShader> _simCs;
    private ComPtr<ID3D11VertexShader> _fullscreenVs;
    private ComPtr<ID3D11VertexShader> _particleVs;
    private ComPtr<ID3D11PixelShader> _fadePs;
    private ComPtr<ID3D11PixelShader> _particlePs;
    private ComPtr<ID3D11PixelShader> _tonemapPs;

    private ComPtr<ID3D11Buffer> _particleBuffer;
    private ComPtr<ID3D11UnorderedAccessView> _particleUav;
    private ComPtr<ID3D11ShaderResourceView> _particleSrv;
    private ComPtr<ID3D11Buffer> _cb;

    private ComPtr<ID3D11BlendState> _additiveBlend;
    private ComPtr<ID3D11BlendState> _fadeBlend;
    private ComPtr<ID3D11SamplerState> _sampler;

    private ComPtr<ID3D11Texture2D> _accumTex;
    private ComPtr<ID3D11RenderTargetView> _accumRtv;
    private ComPtr<ID3D11ShaderResourceView> _accumSrv;

    private struct SimParams
    {
        public Vector2 Resolution;
        public float Time;
        public float Dt;
        public float NoiseScale;
        public float FieldEvolution;
        public float Speed;
        public uint ParticleCount;
        public float TrailFade;
        public float Exposure;
        public uint ColorMode;
        public float Pad;
    }

    private struct Particle
    {
        public Vector2 Pos;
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
        CreateParticleBuffer(ctx);
        CreateConstantBuffer();
        CreateBlendStates();
        CreateSampler();
        CreateSizedResources(ctx);
    }

    private void CompileShaders(GpuContext ctx)
    {
        byte[] cs = ctx.Compile(ShaderSource, "SimulateCS", "cs_5_0");
        byte[] fsVs = ctx.Compile(ShaderSource, "FullscreenVS", "vs_5_0");
        byte[] pVs = ctx.Compile(ShaderSource, "ParticleVS", "vs_5_0");
        byte[] fadePs = ctx.Compile(ShaderSource, "FadePS", "ps_5_0");
        byte[] pPs = ctx.Compile(ShaderSource, "ParticlePS", "ps_5_0");
        byte[] tmPs = ctx.Compile(ShaderSource, "TonemapPS", "ps_5_0");

        fixed (byte* p = cs)
            SilkMarshal.ThrowHResult(_device.CreateComputeShader(p, (nuint)cs.Length, (ID3D11ClassLinkage*)null, _simCs.GetAddressOf()));
        fixed (byte* p = fsVs)
            SilkMarshal.ThrowHResult(_device.CreateVertexShader(p, (nuint)fsVs.Length, (ID3D11ClassLinkage*)null, _fullscreenVs.GetAddressOf()));
        fixed (byte* p = pVs)
            SilkMarshal.ThrowHResult(_device.CreateVertexShader(p, (nuint)pVs.Length, (ID3D11ClassLinkage*)null, _particleVs.GetAddressOf()));
        fixed (byte* p = fadePs)
            SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)fadePs.Length, (ID3D11ClassLinkage*)null, _fadePs.GetAddressOf()));
        fixed (byte* p = pPs)
            SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)pPs.Length, (ID3D11ClassLinkage*)null, _particlePs.GetAddressOf()));
        fixed (byte* p = tmPs)
            SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)tmPs.Length, (ID3D11ClassLinkage*)null, _tonemapPs.GetAddressOf()));
    }

    private void CreateParticleBuffer(GpuContext ctx)
    {
        var particles = new Particle[ParticleCount];
        for (int i = 0; i < ParticleCount; i++)
        {
            float maxAge = 2f + (float)_rng.NextDouble() * 6f;
            particles[i] = new Particle
            {
                Pos = new Vector2((float)(_rng.NextDouble() * ctx.Width), (float)(_rng.NextDouble() * ctx.Height)),
                Vel = Vector2.Zero,
                Age = (float)_rng.NextDouble() * maxAge,
                MaxAge = maxAge,
                Seed = (float)_rng.NextDouble(),
                Pad = 0,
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

        var uav = new UnorderedAccessViewDesc
        {
            Format = Format.FormatUnknown,
            ViewDimension = UavDimension.Buffer,
        };
        uav.Anonymous.Buffer = new BufferUav { FirstElement = 0, NumElements = ParticleCount, Flags = 0 };
        SilkMarshal.ThrowHResult(_device.CreateUnorderedAccessView((ID3D11Resource*)_particleBuffer.Handle, &uav, _particleUav.GetAddressOf()));

        var srv = new ShaderResourceViewDesc
        {
            Format = Format.FormatUnknown,
            ViewDimension = D3DSrvDimension.D3D11SrvDimensionBuffer,
        };
        srv.Anonymous.Buffer = new BufferSrv { FirstElement = 0, NumElements = ParticleCount };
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

    private void CreateBlendStates()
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

        var fade = new BlendDesc();
        fade.RenderTarget[0].BlendEnable = 1;
        fade.RenderTarget[0].SrcBlend = Blend.Zero;
        fade.RenderTarget[0].DestBlend = Blend.InvSrcAlpha;
        fade.RenderTarget[0].BlendOp = BlendOp.Add;
        fade.RenderTarget[0].SrcBlendAlpha = Blend.Zero;
        fade.RenderTarget[0].DestBlendAlpha = Blend.InvSrcAlpha;
        fade.RenderTarget[0].BlendOpAlpha = BlendOp.Add;
        fade.RenderTarget[0].RenderTargetWriteMask = (byte)ColorWriteEnable.All;
        SilkMarshal.ThrowHResult(_device.CreateBlendState(&fade, _fadeBlend.GetAddressOf()));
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

    private void CreateSizedResources(GpuContext ctx)
    {
        _accumSrv.Dispose(); _accumSrv = default;
        _accumRtv.Dispose(); _accumRtv = default;
        _accumTex.Dispose(); _accumTex = default;

        var desc = new Texture2DDesc
        {
            Width = (uint)ctx.Width,
            Height = (uint)ctx.Height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.FormatR16G16B16A16Float,
            SampleDesc = new SampleDesc(1, 0),
            Usage = Usage.Default,
            BindFlags = (uint)(BindFlag.RenderTarget | BindFlag.ShaderResource),
        };
        SilkMarshal.ThrowHResult(_device.CreateTexture2D(&desc, (SubresourceData*)null, _accumTex.GetAddressOf()));
        SilkMarshal.ThrowHResult(_device.CreateRenderTargetView((ID3D11Resource*)_accumTex.Handle, (RenderTargetViewDesc*)null, _accumRtv.GetAddressOf()));
        SilkMarshal.ThrowHResult(_device.CreateShaderResourceView((ID3D11Resource*)_accumTex.Handle, (ShaderResourceViewDesc*)null, _accumSrv.GetAddressOf()));

        float* black = stackalloc float[4] { 0, 0, 0, 0 };
        _context.ClearRenderTargetView(_accumRtv, black);
    }

    public void Render(GpuContext ctx, FrameInfo frame)
    {
        UpdateConstants(ctx, frame);

        ID3D11Buffer* cb = _cb.Handle;
        _context.CSSetConstantBuffers(0, 1, &cb);
        _context.VSSetConstantBuffers(0, 1, &cb);
        _context.PSSetConstantBuffers(0, 1, &cb);

        SimulateParticles();
        FadeAccumulation();
        DrawParticles();
        Composite(ctx);
    }

    private void UpdateConstants(GpuContext ctx, FrameInfo frame)
    {
        var sp = new SimParams
        {
            Resolution = new Vector2(ctx.Width, ctx.Height),
            Time = (float)frame.TotalSeconds,
            Dt = (float)Math.Clamp(frame.DeltaSeconds, 0, 1.0 / 20),
            NoiseScale = 0.0016f,
            FieldEvolution = 0.15f,
            Speed = 90f,
            ParticleCount = ParticleCount,
            TrailFade = 0.055f,
            Exposure = 1.35f,
            ColorMode = (uint)_colorMode,
            Pad = 0,
        };

        MappedSubresource mapped = default;
        SilkMarshal.ThrowHResult(_context.Map((ID3D11Resource*)_cb.Handle, 0, Map.WriteDiscard, 0, ref mapped));
        *(SimParams*)mapped.PData = sp;
        _context.Unmap((ID3D11Resource*)_cb.Handle, 0);
    }

    private void SimulateParticles()
    {
        ID3D11UnorderedAccessView* uav = _particleUav.Handle;
        _context.CSSetShader(_simCs, (ID3D11ClassInstance**)null, 0);
        _context.CSSetUnorderedAccessViews(0, 1, &uav, (uint*)null);
        _context.Dispatch((uint)((ParticleCount + ThreadGroupSize - 1) / ThreadGroupSize), 1, 1);

        // Unbind the UAV so the buffer can be read as an SRV in the draw pass.
        ID3D11UnorderedAccessView* nullUav = null;
        _context.CSSetUnorderedAccessViews(0, 1, &nullUav, (uint*)null);
        _context.CSSetShader((ID3D11ComputeShader*)null, (ID3D11ClassInstance**)null, 0);
    }

    private void FadeAccumulation()
    {
        ID3D11RenderTargetView* rtv = _accumRtv.Handle;
        _context.OMSetRenderTargets(1, &rtv, (ID3D11DepthStencilView*)null);
        _context.OMSetBlendState(_fadeBlend, (float*)null, 0xffffffff);
        _context.IASetInputLayout((ID3D11InputLayout*)null);
        _context.IASetPrimitiveTopology(D3DPrimitiveTopology.D3DPrimitiveTopologyTrianglelist);
        _context.VSSetShader(_fullscreenVs, (ID3D11ClassInstance**)null, 0);
        _context.PSSetShader(_fadePs, (ID3D11ClassInstance**)null, 0);
        _context.Draw(3, 0);
    }

    private void DrawParticles()
    {
        ID3D11RenderTargetView* rtv = _accumRtv.Handle;
        _context.OMSetRenderTargets(1, &rtv, (ID3D11DepthStencilView*)null);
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

    private void Composite(GpuContext ctx)
    {
        ID3D11RenderTargetView* backbuffer = ctx.BackbufferRtv.Handle;
        _context.OMSetRenderTargets(1, &backbuffer, (ID3D11DepthStencilView*)null);
        _context.OMSetBlendState((ID3D11BlendState*)null, (float*)null, 0xffffffff);
        _context.IASetPrimitiveTopology(D3DPrimitiveTopology.D3DPrimitiveTopologyTrianglelist);
        _context.VSSetShader(_fullscreenVs, (ID3D11ClassInstance**)null, 0);
        _context.PSSetShader(_tonemapPs, (ID3D11ClassInstance**)null, 0);

        ID3D11ShaderResourceView* srv = _accumSrv.Handle;
        ID3D11SamplerState* samp = _sampler.Handle;
        _context.PSSetShaderResources(0, 1, &srv);
        _context.PSSetSamplers(0, 1, &samp);
        _context.Draw(3, 0);

        ID3D11ShaderResourceView* nullSrv = null;
        _context.PSSetShaderResources(0, 1, &nullSrv);
    }

    public void Dispose()
    {
        _accumSrv.Dispose();
        _accumRtv.Dispose();
        _accumTex.Dispose();
        _sampler.Dispose();
        _fadeBlend.Dispose();
        _additiveBlend.Dispose();
        _cb.Dispose();
        _particleSrv.Dispose();
        _particleUav.Dispose();
        _particleBuffer.Dispose();
        _tonemapPs.Dispose();
        _particlePs.Dispose();
        _fadePs.Dispose();
        _particleVs.Dispose();
        _fullscreenVs.Dispose();
        _simCs.Dispose();
    }

    private const string ShaderSource = """
        cbuffer SimCB : register(b0)
        {
            float2 Resolution;
            float Time;
            float Dt;
            float NoiseScale;
            float FieldEvolution;
            float Speed;
            uint ParticleCount;
            float TrailFade;
            float Exposure;
            uint ColorMode;
            float _pad;
        };

        struct Particle
        {
            float2 pos;
            float2 vel;
            float age;
            float maxAge;
            float seed;
            float _p;
        };

        RWStructuredBuffer<Particle> ParticlesRW : register(u0);
        StructuredBuffer<Particle> ParticlesRO : register(t0);

        float hash11(float n) { return frac(sin(n * 127.1) * 43758.5453123); }

        float hash21(float2 p)
        {
            p = frac(p * float2(123.34, 345.45));
            p += dot(p, p + 34.345);
            return frac(p.x * p.y);
        }

        float vnoise(float2 p)
        {
            float2 i = floor(p);
            float2 f = frac(p);
            float2 u = f * f * (3.0 - 2.0 * f);
            float a = hash21(i);
            float b = hash21(i + float2(1, 0));
            float c = hash21(i + float2(0, 1));
            float d = hash21(i + float2(1, 1));
            return lerp(lerp(a, b, u.x), lerp(c, d, u.x), u.y);
        }

        float fbm(float2 p, float t)
        {
            float sum = 0.0, amp = 0.5, freq = 1.0;
            [unroll]
            for (int i = 0; i < 4; i++)
            {
                sum += amp * vnoise(p * freq + float2(t, -t) * 0.6);
                amp *= 0.5;
                freq *= 2.0;
            }
            return sum;
        }

        float2 curl(float2 p, float t)
        {
            float e = 0.01;
            float n1 = fbm(p + float2(0, e), t);
            float n2 = fbm(p - float2(0, e), t);
            float n3 = fbm(p + float2(e, 0), t);
            float n4 = fbm(p - float2(e, 0), t);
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
            return a + b * cos(6.2831853 * (c * t + d));
        }

        float3 colorFor(uint mode, float2 uv, float ang, float lifeT, float seed)
        {
            if (mode == 0)
            {
                float hue = frac(ang / 6.2831853 + 0.55 + Time * 0.02);
                return hsv2rgb(float3(hue, 0.72, 1.0));
            }
            if (mode == 1)
            {
                float hue = frac(uv.x * 0.5 + uv.y * 0.5 + Time * 0.02);
                return hsv2rgb(float3(hue, 0.70, 1.0));
            }
            if (mode == 2)
            {
                float t = uv.y * 0.7 + 0.15 * sin(ang) + Time * 0.03;
                return palette(t, float3(0.5, 0.5, 0.5), float3(0.5, 0.5, 0.5),
                                  float3(1.0, 1.0, 1.0), float3(0.0, 0.33, 0.60)) * 1.1;
            }
            if (mode == 3)
            {
                float k = saturate(lifeT);
                float3 hot = float3(1.8, 1.5, 0.9);
                float3 mid = float3(1.3, 0.45, 0.12);
                float3 cool = float3(0.35, 0.05, 0.12);
                return k < 0.5 ? lerp(hot, mid, k * 2.0) : lerp(mid, cool, (k - 0.5) * 2.0);
            }
            if (mode == 4)
            {
                return float3(0.65, 0.78, 1.0);
            }
            float h = frac(seed + Time * 0.01);
            return hsv2rgb(float3(h, 0.85, 1.0));
        }

        [numthreads(256, 1, 1)]
        void SimulateCS(uint3 tid : SV_DispatchThreadID)
        {
            uint i = tid.x;
            if (i >= ParticleCount) return;

            Particle p = ParticlesRW[i];
            float2 dir = curl(p.pos * NoiseScale, Time * FieldEvolution);
            float2 v = normalize(dir + float2(1e-5, 1e-5)) * Speed;
            p.vel = v;
            p.pos += v * Dt;
            p.age += Dt;

            bool dead = p.age > p.maxAge ||
                        p.pos.x < 0.0 || p.pos.x > Resolution.x ||
                        p.pos.y < 0.0 || p.pos.y > Resolution.y;
            if (dead)
            {
                float s = p.seed;
                p.pos = float2(hash11(s + Time), hash11(s * 1.7 + Time * 0.3)) * Resolution;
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

        float4 FadePS(FSOut i) : SV_Target
        {
            return float4(0, 0, 0, TrailFade);
        }

        struct POut { float4 pos : SV_Position; float4 color : COLOR0; };

        POut ParticleVS(uint vid : SV_VertexID)
        {
            Particle p = ParticlesRO[vid];
            float2 uv = p.pos / Resolution;
            float2 ndc = float2(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0);
            POut o;
            o.pos = float4(ndc, 0, 1);

            float ang = atan2(p.vel.y, p.vel.x);
            float lifeT = p.age / max(p.maxAge, 0.001);
            float life = saturate(1.0 - lifeT);
            float fadeIn = saturate(p.age * 4.0);
            float3 rgb = colorFor(ColorMode, uv, ang, lifeT, p.seed);
            float intensity = 0.5 * life * fadeIn;
            o.color = float4(rgb * intensity, 1);
            return o;
        }

        float4 ParticlePS(POut i) : SV_Target { return i.color; }

        Texture2D Accum : register(t0);
        SamplerState Samp : register(s0);

        float4 TonemapPS(FSOut i) : SV_Target
        {
            float3 hdr = Accum.Sample(Samp, i.uv).rgb * Exposure;
            float3 mapped = 1.0 - exp(-hdr);
            mapped = pow(max(mapped, 0.0), 1.0 / 2.2);
            return float4(mapped, 1.0);
        }
        """;
}
