using System.Numerics;
using System.Runtime.CompilerServices;
using Kallista.Canvas;
using Kallista.Gpu;
using Silk.NET.Core.Native;
using Silk.NET.Direct3D11;
using Silk.NET.DXGI;

namespace Kallista.Exhibits.GpuAlmost;

/// <summary>
/// Almost — writing with everything except meaning.
///
/// Each page invents a script: a hand (its slant, its pen, how readily it loops),
/// an alphabet of twenty-odd letters built inside that hand, and a lexicon of
/// words built from that alphabet. Then it writes, stroke by stroke, at something
/// like the speed of a pen.
///
/// The piece is aimed at the half-second before recognition. What puts a page
/// there is not how beautiful the marks are — beautiful marks that never repeat
/// read as scribble. It is redundancy. A finite alphabet, used at wildly unequal
/// frequencies; a handful of very short words that come back four times a line;
/// a margin held, a baseline returned to, a right edge justified. Language is
/// recognised by its statistics long before it is recognised by its shapes, and
/// all of those statistics can be had without meaning any of it.
///
/// So the page is legible in every respect but one, and the eye will not stop
/// trying. The Specimen reading is the confession: it sets out the alphabet as a
/// type specimen, which answers the question the document keeps provoking.
/// </summary>
public sealed unsafe class GpuAlmostSketch : IGpuSketch, IConfigurableSketch
{
    private const int MaxSegments = 200_000;
    private const float PageAspect = 0.707f;   // the proportion of every sheet of paper you have ever held
    private const float QuadScale = 2.4f;

    private static readonly string[] ReadingNames = { "Hand", "Specimen", "Frequency", "Skeleton" };
    private static readonly string[] PaletteNames = { "Iron", "Indigo", "Graphite", "Ochre" };

    public string Title => "Kallista · Almost";

    private int _reading;
    private int _palette;
    private float _pace = 1.0f;
    private float _exposure = 1.0f;

    private readonly Random _master = new();
    private Page _page = null!;
    private int _pageSeed;
    private bool _needCompose = true;

    private int _stage;          // 0 writing, 1 holding, 2 fading
    private float _stageT;
    private float _progress;
    private float _fade = 1f;

    private ComPtr<ID3D11Device> _device;
    private ComPtr<ID3D11DeviceContext> _context;

    private ComPtr<ID3D11VertexShader> _fullscreenVs;
    private ComPtr<ID3D11VertexShader> _inkVs;
    private ComPtr<ID3D11PixelShader> _inkPs;
    private ComPtr<ID3D11PixelShader> _pagePs;

    private ComPtr<ID3D11Buffer> _cb;
    private ComPtr<ID3D11Buffer> _segBuf;
    private ComPtr<ID3D11ShaderResourceView> _segSrv;
    private ComPtr<ID3D11BlendState> _maxBlend;
    private ComPtr<ID3D11RasterizerState> _noCull;
    private ComPtr<ID3D11SamplerState> _sampler;

    private ComPtr<ID3D11Texture2D> _inkTex;
    private ComPtr<ID3D11RenderTargetView> _inkRtv;
    private ComPtr<ID3D11ShaderResourceView> _inkSrv;

    private float[] _gpu = new float[MaxSegments * 12];
    private int _segCount;

    public IReadOnlyList<SketchOption> Options => new[]
    {
        new SketchOption
        {
            Name = "Reading",
            Choices = ReadingNames,
            DefaultIndex = 0,
            OnSelected = i =>
            {
                bool wasSpecimen = _reading == 1;
                _reading = i;
                if (wasSpecimen != (i == 1)) _needCompose = true;
            },
        },
        new SketchOption { Name = "Palette", Choices = PaletteNames, DefaultIndex = 0, OnSelected = i => _palette = i },
    };

    public IReadOnlyList<SketchSlider> Sliders => new[]
    {
        new SketchSlider { Name = "Pace", Min = 0.2, Max = 4.0, Default = 1.0, Format = "0.00", OnChanged = v => _pace = (float)v },
        new SketchSlider { Name = "Exposure", Min = 0.3, Max = 2.5, Default = 1.0, Format = "0.00", OnChanged = v => _exposure = (float)v },
    };

    private struct AlmostParams
    {
        public Vector2 Res;
        public float Aspect;
        public float Progress;

        public float Fade;
        public float Exposure;
        public uint Reading;
        public uint Palette;

        public float Time;
        public float Seed;
        public float QuadS;
        public float Pad;
    }

    public void Initialize(GpuContext ctx)
    {
        _device = ctx.Device;
        _context = ctx.Context;

        byte[] fsVs = ctx.Compile(ShaderSource, "FullscreenVS", "vs_5_0", "almost");
        byte[] inkVs = ctx.Compile(ShaderSource, "InkVS", "vs_5_0", "almost");
        byte[] inkPs = ctx.Compile(ShaderSource, "InkPS", "ps_5_0", "almost");
        byte[] pagePs = ctx.Compile(ShaderSource, "PagePS", "ps_5_0", "almost");

        fixed (byte* p = fsVs) SilkMarshal.ThrowHResult(_device.CreateVertexShader(p, (nuint)fsVs.Length, (ID3D11ClassLinkage*)null, _fullscreenVs.GetAddressOf()));
        fixed (byte* p = inkVs) SilkMarshal.ThrowHResult(_device.CreateVertexShader(p, (nuint)inkVs.Length, (ID3D11ClassLinkage*)null, _inkVs.GetAddressOf()));
        fixed (byte* p = inkPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)inkPs.Length, (ID3D11ClassLinkage*)null, _inkPs.GetAddressOf()));
        fixed (byte* p = pagePs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)pagePs.Length, (ID3D11ClassLinkage*)null, _pagePs.GetAddressOf()));

        var cbDesc = new BufferDesc
        {
            ByteWidth = (uint)sizeof(AlmostParams),
            Usage = Usage.Dynamic,
            BindFlags = (uint)BindFlag.ConstantBuffer,
            CPUAccessFlags = (uint)CpuAccessFlag.Write,
        };
        SilkMarshal.ThrowHResult(_device.CreateBuffer(&cbDesc, (SubresourceData*)null, _cb.GetAddressOf()));

        var segDesc = new BufferDesc
        {
            ByteWidth = (uint)(MaxSegments * 48),
            Usage = Usage.Dynamic,
            BindFlags = (uint)BindFlag.ShaderResource,
            CPUAccessFlags = (uint)CpuAccessFlag.Write,
            MiscFlags = (uint)ResourceMiscFlag.BufferStructured,
            StructureByteStride = 16,
        };
        SilkMarshal.ThrowHResult(_device.CreateBuffer(&segDesc, (SubresourceData*)null, _segBuf.GetAddressOf()));

        var srv = new ShaderResourceViewDesc { Format = Format.FormatUnknown, ViewDimension = D3DSrvDimension.D3D11SrvDimensionBuffer };
        srv.Anonymous.Buffer = new BufferSrv { FirstElement = 0, NumElements = (uint)(MaxSegments * 3) };
        SilkMarshal.ThrowHResult(_device.CreateShaderResourceView((ID3D11Resource*)_segBuf.Handle, &srv, _segSrv.GetAddressOf()));

        // Ink accumulates by MAXIMUM, not by adding. Two passes of a pen over the
        // same spot do not make it twice as black, and overlapping segments of one
        // stroke must not print their joins darker than the stroke.
        var blend = new BlendDesc();
        blend.RenderTarget[0].BlendEnable = 1;
        blend.RenderTarget[0].SrcBlend = Blend.One;
        blend.RenderTarget[0].DestBlend = Blend.One;
        blend.RenderTarget[0].BlendOp = BlendOp.Max;
        blend.RenderTarget[0].SrcBlendAlpha = Blend.One;
        blend.RenderTarget[0].DestBlendAlpha = Blend.One;
        blend.RenderTarget[0].BlendOpAlpha = BlendOp.Max;
        blend.RenderTarget[0].RenderTargetWriteMask = (byte)ColorWriteEnable.All;
        SilkMarshal.ThrowHResult(_device.CreateBlendState(&blend, _maxBlend.GetAddressOf()));

        var rs = new RasterizerDesc { FillMode = FillMode.Solid, CullMode = CullMode.None, DepthClipEnable = 1 };
        SilkMarshal.ThrowHResult(_device.CreateRasterizerState(&rs, _noCull.GetAddressOf()));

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

        CreateSizedResources(ctx);
    }

    public void Resize(GpuContext ctx) => CreateSizedResources(ctx);

    private void CreateSizedResources(GpuContext ctx)
    {
        _inkSrv.Dispose(); _inkRtv.Dispose(); _inkTex.Dispose();
        _inkSrv = default; _inkRtv = default; _inkTex = default;

        var desc = new Texture2DDesc
        {
            Width = (uint)Math.Max(1, ctx.Width),
            Height = (uint)Math.Max(1, ctx.Height),
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.FormatR16G16Float,
            SampleDesc = new SampleDesc(1, 0),
            Usage = Usage.Default,
            BindFlags = (uint)(BindFlag.RenderTarget | BindFlag.ShaderResource),
        };
        SilkMarshal.ThrowHResult(_device.CreateTexture2D(&desc, (SubresourceData*)null, _inkTex.GetAddressOf()));
        SilkMarshal.ThrowHResult(_device.CreateRenderTargetView((ID3D11Resource*)_inkTex.Handle, (RenderTargetViewDesc*)null, _inkRtv.GetAddressOf()));
        SilkMarshal.ThrowHResult(_device.CreateShaderResourceView((ID3D11Resource*)_inkTex.Handle, (ShaderResourceViewDesc*)null, _inkSrv.GetAddressOf()));
    }

    private void Compose()
    {
        _pageSeed = _master.Next(1, int.MaxValue);
        var rng = new Random(_pageSeed);
        var script = Script.Invent(rng);
        _page = Page.Write(rng, script, specimen: _reading == 1);
        Flatten();
        _needCompose = false;
        _stage = 0;
        _stageT = 0;
        _progress = 0;
        _fade = 1f;
    }

    private void Flatten()
    {
        _segCount = Math.Min(_page.Marks.Count, MaxSegments);
        for (int i = 0; i < _segCount; i++)
        {
            var m = _page.Marks[i];
            int o = i * 12;
            _gpu[o + 0] = m.X0; _gpu[o + 1] = m.Y0; _gpu[o + 2] = m.X1; _gpu[o + 3] = m.Y1;
            _gpu[o + 4] = m.W0; _gpu[o + 5] = m.W1; _gpu[o + 6] = m.Tone; _gpu[o + 7] = m.Order;
            _gpu[o + 8] = m.Freq; _gpu[o + 9] = 0; _gpu[o + 10] = 0; _gpu[o + 11] = 0;
        }

        MappedSubresource mapped = default;
        SilkMarshal.ThrowHResult(_context.Map((ID3D11Resource*)_segBuf.Handle, 0, Map.WriteDiscard, 0, ref mapped));
        fixed (float* src = _gpu) Unsafe.CopyBlock(mapped.PData, src, (uint)(_segCount * 48));
        _context.Unmap((ID3D11Resource*)_segBuf.Handle, 0);
    }

    public void Render(GpuContext ctx, FrameInfo frame)
    {
        if (_needCompose) Compose();

        float dt = (float)Math.Clamp(frame.DeltaSeconds, 0, 0.1);
        Step(dt);
        UpdateConstants(ctx, (float)frame.TotalSeconds);

        ID3D11Buffer* cb = _cb.Handle;
        _context.VSSetConstantBuffers(0, 1, &cb);
        _context.PSSetConstantBuffers(0, 1, &cb);
        _context.IASetInputLayout((ID3D11InputLayout*)null);
        _context.IASetPrimitiveTopology(D3DPrimitiveTopology.D3DPrimitiveTopologyTrianglelist);
        _context.RSSetState(_noCull);

        var vp = new Viewport(0, 0, ctx.Width, ctx.Height, 0, 1);
        _context.RSSetViewports(1, &vp);

        float* zero = stackalloc float[4] { 0, 0, 0, 0 };
        _context.ClearRenderTargetView(_inkRtv, zero);

        ID3D11RenderTargetView* inkTarget = _inkRtv.Handle;
        _context.OMSetRenderTargets(1, &inkTarget, (ID3D11DepthStencilView*)null);
        _context.OMSetBlendState(_maxBlend, (float*)null, 0xffffffff);
        _context.VSSetShader(_inkVs, (ID3D11ClassInstance**)null, 0);
        _context.PSSetShader(_inkPs, (ID3D11ClassInstance**)null, 0);
        ID3D11ShaderResourceView* segs = _segSrv.Handle;
        _context.VSSetShaderResources(3, 1, &segs);
        if (_segCount > 0) _context.Draw((uint)(_segCount * 6), 0);
        ID3D11ShaderResourceView* nullSrv = null;
        _context.VSSetShaderResources(3, 1, &nullSrv);

        ID3D11RenderTargetView* backbuffer = ctx.BackbufferRtv.Handle;
        _context.OMSetRenderTargets(1, &backbuffer, (ID3D11DepthStencilView*)null);
        _context.OMSetBlendState((ID3D11BlendState*)null, (float*)null, 0xffffffff);
        _context.VSSetShader(_fullscreenVs, (ID3D11ClassInstance**)null, 0);
        _context.PSSetShader(_pagePs, (ID3D11ClassInstance**)null, 0);
        ID3D11ShaderResourceView* ink = _inkSrv.Handle;
        ID3D11SamplerState* samp = _sampler.Handle;
        _context.PSSetShaderResources(0, 1, &ink);
        _context.PSSetSamplers(0, 1, &samp);
        _context.Draw(3, 0);
        _context.PSSetShaderResources(0, 1, &nullSrv);
    }

    private void Step(float dt)
    {
        _stageT += dt;
        switch (_stage)
        {
            case 0:
                // A page takes about as long to write as it takes to want to read it.
                _progress += dt * _pace / 30f;
                if (_progress >= 1f) { _progress = 1f; _stage = 1; _stageT = 0; }
                break;
            case 1:
                if (_stageT > 9f / _pace) { _stage = 2; _stageT = 0; }
                break;
            default:
                _fade = 1f - _stageT / 2.4f;
                if (_fade <= 0f) { _fade = 0f; _needCompose = true; }
                break;
        }
    }

    private void UpdateConstants(GpuContext ctx, float time)
    {
        var sp = new AlmostParams
        {
            Res = new Vector2(ctx.Width, ctx.Height),
            Aspect = PageAspect,
            Progress = _progress,
            Fade = _fade,
            Exposure = _exposure,
            Reading = (uint)_reading,
            Palette = (uint)_palette,
            Time = time,
            Seed = _pageSeed % 1024,
            QuadS = QuadScale,
            Pad = 0,
        };

        MappedSubresource mapped = default;
        SilkMarshal.ThrowHResult(_context.Map((ID3D11Resource*)_cb.Handle, 0, Map.WriteDiscard, 0, ref mapped));
        *(AlmostParams*)mapped.PData = sp;
        _context.Unmap((ID3D11Resource*)_cb.Handle, 0);
    }

    public void Dispose()
    {
        _inkSrv.Dispose(); _inkRtv.Dispose(); _inkTex.Dispose();
        _sampler.Dispose();
        _noCull.Dispose();
        _maxBlend.Dispose();
        _segSrv.Dispose();
        _segBuf.Dispose();
        _cb.Dispose();
        _pagePs.Dispose();
        _inkPs.Dispose();
        _inkVs.Dispose();
        _fullscreenVs.Dispose();
    }

    private const string ShaderSource = """
        cbuffer CB : register(b0)
        {
            float2 Res;
            float Aspect;
            float Progress;

            float Fade;
            float Exposure;
            uint Reading;
            uint Palette;

            float Time;
            float Seed;
            float QuadS;
            float Pad;
        };

        StructuredBuffer<float4> Segs : register(t3);
        Texture2D InkTex : register(t0);
        SamplerState Samp : register(s0);

        static const float2 QUAD[6] =
        {
            float2(0, -1), float2(1, -1), float2(0, 1),
            float2(1, -1), float2(1, 1), float2(0, 1),
        };

        // The sheet keeps its proportions whatever the window does, and sits on the
        // surface with a margin, because a page is an object in a room.
        float2 halfExtent()
        {
            float wa = Res.x / max(Res.y, 1.0);
            float2 h = (wa > Aspect) ? float2(Aspect / wa, 1.0) : float2(1.0, wa / Aspect);
            return h * 0.90;
        }

        float2 pageToClip(float2 p)
        {
            float2 h = halfExtent();
            return float2((p.x - 0.5) * 2.0 * h.x, (p.y - 0.5) * 2.0 * h.y);
        }

        float2 clipToPage(float2 uv)
        {
            float2 h = halfExtent();
            float2 ndc = float2(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0);
            return ndc / (2.0 * h) + 0.5;
        }

        float h21(float2 p)
        {
            float3 p3 = frac(float3(p.x, p.y, p.x) * 0.1031);
            p3 += dot(p3, float3(p3.y, p3.z, p3.x) + 33.33);
            return frac((p3.x + p3.y) * p3.z);
        }

        float vnoise(float2 p)
        {
            float2 i = floor(p), f = frac(p);
            f = f * f * (3.0 - 2.0 * f);
            return lerp(lerp(h21(i), h21(i + float2(1, 0)), f.x),
                        lerp(h21(i + float2(0, 1)), h21(i + float2(1, 1)), f.x), f.y);
        }

        float fbm(float2 p)
        {
            float s = 0.0, a = 0.5, n = 0.0;
            [unroll] for (int k = 0; k < 5; k++) { s += a * vnoise(p); n += a; p = p * 2.07 + 11.3; a *= 0.5; }
            return s / n;
        }

        struct IOut
        {
            float4 pos  : SV_Position;
            float2 pg   : TEXCOORD0;
            float4 seg  : TEXCOORD1;   // p0.xy p1.xy in page space
            float4 misc : TEXCOORD2;   // w0, w1, tone, order
            float  freq : TEXCOORD3;
        };

        IOut InkVS(uint vid : SV_VertexID)
        {
            uint si = vid / 6;
            uint k  = vid % 6;
            float4 a = Segs[si * 3 + 0];
            float4 b = Segs[si * 3 + 1];
            float4 c = Segs[si * 3 + 2];

            float2 p0 = a.xy, p1 = a.zw;
            float2 d = p1 - p0;
            float len = length(d);
            float2 t = len > 1e-7 ? d / len : float2(0, 1);
            float2 n = float2(-t.y, t.x);

            float hw = max(b.x, b.y) * QuadS;
            if (Reading == 3) hw = max(hw, 0.0016);

            float2 q = QUAD[k];
            float2 p = lerp(p0, p1, saturate(q.x)) + n * q.y * hw + t * (q.x * 2.0 - 1.0) * hw;

            IOut o;
            o.pos  = float4(pageToClip(p), 0, 1);
            o.pg   = p;
            o.seg  = float4(p0, p1);
            o.misc = b;
            o.freq = c.x;
            return o;
        }

        float4 InkPS(IOut i) : SV_Target
        {
            // Nothing exists before it has been written.
            float order = i.misc.w;
            if (order > Progress) discard;

            float2 p0 = i.seg.xy, p1 = i.seg.zw;
            float2 d = p1 - p0;
            float ll = max(dot(d, d), 1e-12);
            float h = saturate(dot(i.pg - p0, d) / ll);
            float2 near = p0 + d * h;
            float radius = lerp(i.misc.x, i.misc.y, h);
            if (Reading == 3) radius = 0.00042;

            float dist = length(i.pg - near) - radius;

            // The edge of a pen mark is not a step, and it is not the same width
            // everywhere: paper fibre lets ink out a little further in places.
            float feather = max(fwidth(i.pg.x) * 1.1, 0.00025);
            float bleed = (fbm(i.pg * 900.0 + Seed) - 0.5) * radius * 0.28;
            float cover = saturate(0.5 - (dist + bleed) / feather);
            if (cover <= 0.0) discard;

            float tone = i.misc.z;
            if (Reading == 3) tone = 0.85;

            // Ink pools where the pen dwelt and thins where it moved on.
            float pool = 1.0 - saturate(-dist / max(radius, 1e-5));
            float density = tone * (0.86 + 0.20 * pool);

            // The wet head of the stroke, for as long as it is the newest thing here.
            float wet = saturate(1.0 - (Progress - order) * 260.0);

            float value = Reading == 2 ? saturate(0.18 + i.freq * 9.0) : 1.0;
            return float4(cover * density * Fade, wet * cover, value, 1.0);
        }

        struct FSOut { float4 pos : SV_Position; float2 uv : TEXCOORD0; };

        FSOut FullscreenVS(uint vid : SV_VertexID)
        {
            FSOut o;
            o.uv = float2((vid << 1) & 2, vid & 2);
            o.pos = float4(o.uv * float2(2, -2) + float2(-1, 1), 0, 1);
            return o;
        }

        void inkColours(uint pal, out float3 ink, out float3 pale, out float3 paper)
        {
            if (pal == 1)      { ink = float3(0.09, 0.13, 0.30); pale = float3(0.34, 0.42, 0.62); paper = float3(0.91, 0.89, 0.83); }
            else if (pal == 2) { ink = float3(0.14, 0.14, 0.15); pale = float3(0.44, 0.45, 0.47); paper = float3(0.88, 0.88, 0.87); }
            else if (pal == 3) { ink = float3(0.34, 0.15, 0.07); pale = float3(0.62, 0.35, 0.17); paper = float3(0.92, 0.87, 0.76); }
            else               { ink = float3(0.15, 0.11, 0.08); pale = float3(0.42, 0.32, 0.22); paper = float3(0.90, 0.86, 0.77); }
        }

        float4 PagePS(FSOut i) : SV_Target
        {
            float3 ink, pale, paper;
            inkColours(Palette, ink, pale, paper);

            float2 pg = clipToPage(i.uv);
            float3 surround = float3(0.055, 0.052, 0.050);

            if (pg.x < 0.0 || pg.y < 0.0 || pg.x > 1.0 || pg.y > 1.0)
            {
                // The shadow the sheet casts on whatever it is lying on.
                float2 q = float2(max(max(-pg.x, pg.x - 1.0), 0.0), max(max(-pg.y, pg.y - 1.0), 0.0));
                float sh = exp(-length(q) * 46.0);
                return float4(surround * (1.0 - 0.55 * sh), 1.0);
            }

            // Laid paper: close-set chain lines one way, a slower weave the other,
            // and an uneven pulp behind both.
            float fibre = fbm(float2(pg.x * 620.0, pg.y * 90.0)) * 0.055
                        + fbm(float2(pg.x * 70.0, pg.y * 540.0)) * 0.035;
            float pulp = fbm(pg * 7.0 + 3.1) * 0.10;
            float3 sheet = paper * (0.94 + fibre + pulp);

            // Age gathers at the edges of a sheet, because that is what it touches.
            float2 e = min(pg, 1.0 - pg);
            float edge = smoothstep(0.10, 0.0, min(e.x, e.y));
            sheet *= lerp(1.0, 0.90, edge * 0.7);
            sheet = lerp(sheet, sheet * float3(1.02, 0.96, 0.86), smoothstep(0.55, 1.0, fbm(pg * 4.3 + 19.0)) * 0.5);

            float4 s = InkTex.SampleLevel(Samp, i.uv, 0);
            float cover = saturate(s.r);
            float wet = saturate(s.g);

            float3 inkCol = Reading == 2 ? lerp(pale, ink, saturate(s.b)) : ink;
            if (Reading == 3) inkCol = lerp(ink, pale, 0.45);

            // Ink is not paint: thin ink shows the paper through it.
            float3 col = lerp(sheet, inkCol, saturate(cover * 1.06));
            col = lerp(col, inkCol * 0.72, saturate(cover - 0.86) * 0.9);

            // Wet ink is glossy and slightly darker until it dries.
            col = lerp(col, inkCol * 0.55, wet * 0.5);
            col += wet * 0.10;

            col *= Exposure;
            float2 v = i.uv - 0.5;
            col *= lerp(0.86, 1.0, smoothstep(0.95, 0.30, length(v)));
            col *= lerp(0.55, 1.0, Fade);

            col += (h21(i.uv * Res + Time) - 0.5) * 0.012;
            return float4(max(col, 0.0), 1.0);
        }
        """;
}
