using System.Numerics;
using Kallista.Canvas;
using Kallista.Gpu;
using Silk.NET.Core.Native;
using Silk.NET.Direct3D11;
using Silk.NET.DXGI;

namespace Kallista.Exhibits.GpuCircleLimit;

/// <summary>
/// Circle Limit — a regular {p, q} tiling of the hyperbolic plane, drawn in the Poincaré
/// disk and drifting endlessly under a hyperbolic isometry, so tiles stream toward the
/// boundary circle at infinity and never repeat. There is no simulation state: every pixel
/// is folded into the fundamental triangle of the (2, p, q) reflection group by alternating
/// a dihedral angular fold with inversion in the third mirror-geodesic; the number of
/// inversions (distance in tiles from the centre) and the reflection parity give the colour.
/// A tribute to M. C. Escher's Circle Limit series and his correspondence with H. S. M.
/// Coxeter — the room's second "impossible" tiling, hyperbolic beside Penrose's aperiodic.
/// </summary>
public sealed unsafe class GpuCircleLimitSketch : IGpuSketch, IConfigurableSketch, IPointerSketch
{
    public string Title => "Kallista · Circle Limit";

    // {p, q} presets — each satisfies 1/p + 1/q < 1/2 (hyperbolic).
    private static readonly (int p, int q)[] Tilings = { (5, 4), (7, 3), (8, 3), (6, 4), (4, 5), (5, 5) };
    private static readonly string[] TilingNames = { "5,4", "7,3", "8,3", "6,4", "4,5", "5,5" };
    private static readonly string[] MotifNames = { "Solid", "Lattice", "Petals", "Rings" };
    private static readonly string[] ColorNames = { "Coxeter", "Lagoon", "Woodcut", "Nacre" };

    private int _tilingIndex = 1;   // {7,3}
    private int _motifMode;
    private int _colorMode;
    private float _driftSpeed = 0.18f;
    private float _reach = 0.55f;    // magnitude of the drift translation (|a| < 1)
    private float _edge = 0.035f;
    private float _exposure = 1.15f;

    // Precomputed mirror parameters for the current {p,q}.
    private float _halfAngle;        // pi / p
    private float _circleC;          // centre (on real axis) of the third mirror geodesic
    private float _rho;              // its radius
    private uint _pVal = 7;

    private bool _pointerActive;
    private Vector2 _pointerDrift;

    private ComPtr<ID3D11Device> _device;
    private ComPtr<ID3D11DeviceContext> _context;

    private ComPtr<ID3D11VertexShader> _fullscreenVs;
    private ComPtr<ID3D11PixelShader> _tilingPs;
    private ComPtr<ID3D11PixelShader> _brightPs;
    private ComPtr<ID3D11PixelShader> _blurHPs;
    private ComPtr<ID3D11PixelShader> _blurVPs;
    private ComPtr<ID3D11PixelShader> _tonemapPs;

    private ComPtr<ID3D11Buffer> _cb;
    private ComPtr<ID3D11SamplerState> _clampSampler;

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

    public GpuCircleLimitSketch() => SetTiling(_tilingIndex);

    public IReadOnlyList<SketchOption> Options => new[]
    {
        new SketchOption { Name = "Tiling", Choices = TilingNames, DefaultIndex = 1, OnSelected = SetTiling },
        new SketchOption { Name = "Motif", Choices = MotifNames, DefaultIndex = 0, OnSelected = i => _motifMode = i },
        new SketchOption { Name = "Color", Choices = ColorNames, DefaultIndex = 0, OnSelected = i => _colorMode = i },
    };

    public IReadOnlyList<SketchSlider> Sliders => new[]
    {
        new SketchSlider { Name = "Drift", Min = 0.0, Max = 0.6, Default = 0.18, Format = "0.00", OnChanged = v => _driftSpeed = (float)v },
        new SketchSlider { Name = "Reach", Min = 0.0, Max = 0.85, Default = 0.55, Format = "0.00", OnChanged = v => _reach = (float)v },
        new SketchSlider { Name = "Edge", Min = 0.0, Max = 0.10, Default = 0.035, Format = "0.000", OnChanged = v => _edge = (float)v },
        new SketchSlider { Name = "Exposure", Min = 0.4, Max = 3, Default = 1.15, Format = "0.00", OnChanged = v => _exposure = (float)v },
    };

    private void SetTiling(int i)
    {
        _tilingIndex = i;
        var (p, q) = Tilings[i];
        _pVal = (uint)p;
        _halfAngle = MathF.PI / p;
        // Distance from tile centre to an edge midpoint: cosh(u) = cos(pi/q) / sin(pi/p).
        float coshU = MathF.Cos(MathF.PI / q) / MathF.Sin(MathF.PI / p);
        float u = MathF.Log(coshU + MathF.Sqrt(coshU * coshU - 1f)); // acosh
        float b = MathF.Tanh(u / 2f);                                 // Euclidean radius in the disk
        _circleC = (b * b + 1f) / (2f * b);                           // orthogonal to the unit circle
        _rho = (1f - b * b) / (2f * b);
    }

    private struct CircleParams
    {
        public Vector2 Res;
        public Vector2 Drift;
        public float Time;
        public float HalfAngle;
        public float CircleC;
        public float Rho;
        public float EdgeThickness;
        public float Exposure;
        public float BloomStrength;
        public float BloomThreshold;
        public uint ColorMode;
        public uint MotifMode;
        public uint PVal;
        public float GlobalRot;
    }

    public void Initialize(GpuContext ctx)
    {
        _device = ctx.Device;
        _context = ctx.Context;

        CompileShaders(ctx);
        CreateConstantBuffer();
        CreateStates();
        CreateSizedResources(ctx);
    }

    private void CompileShaders(GpuContext ctx)
    {
        byte[] fsVs = ctx.Compile(ShaderSource, "FullscreenVS", "vs_5_0");
        byte[] tilingPs = ctx.Compile(ShaderSource, "TilingPS", "ps_5_0");
        byte[] brightPs = ctx.Compile(ShaderSource, "BrightPS", "ps_5_0");
        byte[] blurHPs = ctx.Compile(ShaderSource, "BlurHPS", "ps_5_0");
        byte[] blurVPs = ctx.Compile(ShaderSource, "BlurVPS", "ps_5_0");
        byte[] tmPs = ctx.Compile(ShaderSource, "TonemapPS", "ps_5_0");

        fixed (byte* p = fsVs) SilkMarshal.ThrowHResult(_device.CreateVertexShader(p, (nuint)fsVs.Length, (ID3D11ClassLinkage*)null, _fullscreenVs.GetAddressOf()));
        fixed (byte* p = tilingPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)tilingPs.Length, (ID3D11ClassLinkage*)null, _tilingPs.GetAddressOf()));
        fixed (byte* p = brightPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)brightPs.Length, (ID3D11ClassLinkage*)null, _brightPs.GetAddressOf()));
        fixed (byte* p = blurHPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)blurHPs.Length, (ID3D11ClassLinkage*)null, _blurHPs.GetAddressOf()));
        fixed (byte* p = blurVPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)blurVPs.Length, (ID3D11ClassLinkage*)null, _blurVPs.GetAddressOf()));
        fixed (byte* p = tmPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)tmPs.Length, (ID3D11ClassLinkage*)null, _tonemapPs.GetAddressOf()));
    }

    private void CreateConstantBuffer()
    {
        var desc = new BufferDesc
        {
            ByteWidth = (uint)((sizeof(CircleParams) + 15) & ~15),
            Usage = Usage.Dynamic,
            BindFlags = (uint)BindFlag.ConstantBuffer,
            CPUAccessFlags = (uint)CpuAccessFlag.Write,
        };
        SilkMarshal.ThrowHResult(_device.CreateBuffer(&desc, (SubresourceData*)null, _cb.GetAddressOf()));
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
        float t = (float)frame.TotalSeconds;
        UpdateConstants(ctx, t);

        ID3D11Buffer* cb = _cb.Handle;
        _context.VSSetConstantBuffers(0, 1, &cb);
        _context.PSSetConstantBuffers(0, 1, &cb);

        _context.IASetInputLayout((ID3D11InputLayout*)null);
        _context.IASetPrimitiveTopology(D3DPrimitiveTopology.D3DPrimitiveTopologyTrianglelist);
        _context.OMSetBlendState((ID3D11BlendState*)null, (float*)null, 0xffffffff);
        _context.VSSetShader(_fullscreenVs, (ID3D11ClassInstance**)null, 0);

        SetViewport(_texWidth, _texHeight);
        RenderTiling();
        Bloom();
        SetViewport(_texWidth, _texHeight);
        Composite(ctx);
    }

    private void UpdateConstants(GpuContext ctx, float t)
    {
        // Drift: an orbiting hyperbolic translation so tiles stream past endlessly. The
        // pointer, while held, steers the drift toward the grabbed point.
        Vector2 drift;
        if (_pointerActive)
        {
            drift = _pointerDrift;
        }
        else
        {
            float phase = t * _driftSpeed;
            drift = new Vector2(MathF.Cos(phase), MathF.Sin(phase)) * _reach;
        }

        var sp = new CircleParams
        {
            Res = new Vector2(ctx.Width, ctx.Height),
            Drift = drift,
            Time = t,
            HalfAngle = _halfAngle,
            CircleC = _circleC,
            Rho = _rho,
            EdgeThickness = _edge,
            Exposure = _exposure,
            BloomStrength = 0.6f,
            BloomThreshold = 0.75f,
            ColorMode = (uint)_colorMode,
            MotifMode = (uint)_motifMode,
            PVal = _pVal,
            GlobalRot = t * 0.03f,
        };
        MappedSubresource mapped = default;
        SilkMarshal.ThrowHResult(_context.Map((ID3D11Resource*)_cb.Handle, 0, Map.WriteDiscard, 0, ref mapped));
        *(CircleParams*)mapped.PData = sp;
        _context.Unmap((ID3D11Resource*)_cb.Handle, 0);
    }

    private void SetViewport(int w, int h)
    {
        var vp = new Viewport(0, 0, w, h, 0, 1);
        _context.RSSetViewports(1, &vp);
    }

    private void RenderTiling()
    {
        ID3D11RenderTargetView* rtv = _screenRtv.Handle;
        _context.OMSetRenderTargets(1, &rtv, (ID3D11DepthStencilView*)null);
        _context.PSSetShader(_tilingPs, (ID3D11ClassInstance**)null, 0);
        ID3D11SamplerState* samp = _clampSampler.Handle;
        _context.PSSetSamplers(0, 1, &samp);
        _context.Draw(3, 0);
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

    // ---- Pointer: grab and swim through the hyperbolic plane ----
    public void PointerDown(float x, float y, int width, int height) => SetDrift(x, y, width, height);
    public void PointerDrag(float x, float y, int width, int height) => SetDrift(x, y, width, height);
    public void PointerUp() => _pointerActive = false;

    private void SetDrift(float x, float y, int width, int height)
    {
        float sx = x / Math.Max(1, width);
        float sy = y / Math.Max(1, height);
        Vector2 w = new Vector2(sx, sy) - new Vector2(0.5f);
        if (width >= height) w.X *= (float)width / height; else w.Y *= (float)height / width;
        w *= 2.05f; // same disk mapping as the shader
        float m = w.Length();
        if (m > 0.9f) w *= 0.9f / m; // stay inside the disk
        _pointerDrift = w;
        _pointerActive = true;
    }

    public void Dispose()
    {
        DisposeTarget(ref _bloomTexB, ref _bloomRtvB, ref _bloomSrvB);
        DisposeTarget(ref _bloomTexA, ref _bloomRtvA, ref _bloomSrvA);
        DisposeTarget(ref _screenTex, ref _screenRtv, ref _screenSrv);
        _clampSampler.Dispose();
        _cb.Dispose();
        _tonemapPs.Dispose(); _blurVPs.Dispose(); _blurHPs.Dispose(); _brightPs.Dispose();
        _tilingPs.Dispose(); _fullscreenVs.Dispose();
    }

    private const string ShaderSource = """
        cbuffer CB : register(b0)
        {
            float2 Res;
            float2 Drift;
            float Time;
            float HalfAngle;
            float CircleC;
            float Rho;
            float EdgeThickness;
            float Exposure;
            float BloomStrength;
            float BloomThreshold;
            uint ColorMode;
            uint MotifMode;
            uint PVal;
            float GlobalRot;
        };

        static const float TAU = 6.28318530718;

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

        float2 cmul(float2 a, float2 b) { return float2(a.x * b.x - a.y * b.y, a.x * b.y + a.y * b.x); }
        float2 cdiv(float2 a, float2 b) { float d = dot(b, b); return float2(a.x * b.x + a.y * b.y, a.y * b.x - a.x * b.y) / d; }
        float2 cconj(float2 a) { return float2(a.x, -a.y); }

        // Hyperbolic translation of the Poincaré disk by vector A: (z + A) / (1 + conj(A) z).
        float2 mobius(float2 z, float2 A)
        {
            float2 num = z + A;
            float2 den = float2(1, 0) + cmul(cconj(A), z);
            return cdiv(num, den);
        }

        float3 hsv2rgb(float3 c)
        {
            float3 rgb = clamp(abs(fmod(c.x * 6.0 + float3(0, 4, 2), 6.0) - 3.0) - 1.0, 0.0, 1.0);
            rgb = rgb * rgb * (3.0 - 2.0 * rgb);
            return c.z * lerp(float3(1, 1, 1), rgb, c.y);
        }

        float3 shellColor(uint mode, float shell, float parity)
        {
            float s = frac(shell * 0.14);
            float3 col;
            if (mode == 0)        // Coxeter: ochre / vermilion / indigo
                col = hsv2rgb(float3(0.06 + 0.62 * s, 0.72, 0.95));
            else if (mode == 1)   // Lagoon: teal -> deep blue
                col = hsv2rgb(float3(0.45 + 0.18 * s, 0.70, 0.95));
            else if (mode == 2)   // Woodcut: two-tone warm/dark
                col = lerp(float3(0.92, 0.86, 0.72), float3(0.10, 0.07, 0.06), step(0.5, frac(shell * 0.5)));
            else                  // Nacre: pale pearlescent
                col = hsv2rgb(float3(frac(0.55 + 0.3 * s), 0.28, 1.0));
            col *= lerp(0.72, 1.0, parity);
            return col;
        }

        // Fold a disk point into the fundamental triangle; report shell (inversion count),
        // parity, and Euclidean distance to the nearest tile edge (the third mirror).
        float3 foldColor(float2 z)
        {
            float2 cc = float2(CircleC, 0.0);
            float rho2 = Rho * Rho;
            float wedge = 2.0 * HalfAngle;
            int shell = 0;
            int reflect = 0;
            [loop] for (int iter = 0; iter < 96; iter++)
            {
                bool changed = false;
                // Dihedral angular fold into the wedge [0, HalfAngle].
                float ang = atan2(z.y, z.x);
                float rad = length(z);
                float a = ang - wedge * floor(ang / wedge);   // [0, wedge)
                if (a > HalfAngle) { a = wedge - a; reflect++; changed = true; }
                z = rad * float2(cos(a), sin(a));
                // Invert in the third mirror if we are beyond the tile edge.
                float2 dv = z - cc;
                float d2 = dot(dv, dv);
                if (d2 < rho2)
                {
                    z = cc + dv * (rho2 / d2);
                    shell++; reflect++; changed = true;
                }
                if (!changed) break;
            }

            float distEdge = abs(length(z - cc) - Rho);     // Euclidean distance to tile boundary
            float parity = (reflect & 1) ? 0.0 : 1.0;
            float3 col = shellColor(ColorMode, (float)shell, parity);

            // Motif inside the tile.
            if (MotifMode == 2)      // Petals: p-fold rosette from the folded angle
            {
                float pa = atan2(z.y, z.x);
                float petal = 0.5 + 0.5 * cos(pa * PVal);
                col *= 0.55 + 0.6 * petal;
            }
            else if (MotifMode == 3) // Rings: concentric bands by radius within the tile
            {
                float ring = 0.5 + 0.5 * cos(length(z) * 34.0);
                col *= 0.6 + 0.5 * ring;
            }

            // Edge lines (tile boundaries). Lattice mode draws lines on near-black.
            float w = EdgeThickness * (0.15 + length(z));   // widen toward tile centre
            float edgeLine = 1.0 - smoothstep(0.0, max(w, 1e-4), distEdge);
            if (MotifMode == 1)      // Lattice: only the net
                return edgeLine.xxx * shellColor(ColorMode, (float)shell, 1.0);
            col = lerp(col, col * 0.06, edgeLine);
            return col;
        }

        float4 TilingPS(FSOut i) : SV_Target
        {
            // Map pixel to a disk coordinate (unit disk inset slightly inside the square).
            float2 w = i.uv - 0.5;
            if (Res.x >= Res.y) w.x *= Res.x / Res.y; else w.y *= Res.y / Res.x;
            w *= 2.05;

            float rr = dot(w, w);
            if (rr >= 1.0)
            {
                // Outside the disk: the void at the boundary at infinity.
                float halo = exp(-(sqrt(rr) - 1.0) * 6.0);
                return float4(float3(0.02, 0.02, 0.03) * halo, 1.0);
            }

            // Slow global rotation, then the drifting hyperbolic translation.
            float cs = cos(GlobalRot), sn = sin(GlobalRot);
            w = float2(w.x * cs - w.y * sn, w.x * sn + w.y * cs);
            float2 z = mobius(w, Drift);

            float3 col = foldColor(z);

            // Fade gently into the boundary circle so tiles dissolve at infinity.
            float edgeFade = smoothstep(1.0, 0.86, sqrt(rr));
            col *= edgeFade;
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
            float vig = smoothstep(0.95, 0.30, length(q));
            mapped *= lerp(0.82, 1.0, vig);
            return float4(mapped, 1.0);
        }
        """;
}
