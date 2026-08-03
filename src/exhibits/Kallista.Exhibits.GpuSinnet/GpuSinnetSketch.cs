using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kallista.Canvas;
using Kallista.Gpu;
using Silk.NET.Core.Native;
using Silk.NET.Direct3D11;
using Silk.NET.DXGI;

namespace Kallista.Exhibits.GpuSinnet;

/// <summary>
/// Sinnet — order that holds itself up. Everywhere else in this gallery, pattern is a field:
/// sand, particles, oscillators, cells, where order emerges statistically from many small things
/// and is always temporary. A knot is the opposite. It is discrete — tied or not, no probability
/// in it — and it is load-bearing: a macramé panel hangs because its topology and friction are
/// strong enough to carry it. From an alphabet of three knots, composed by a grammar, the whole
/// craft follows. The cords here are permuted by braid generators (see <see cref="SinnetPattern"/>),
/// laid out as paths, hung from a bar, and left to sway; below the last knot the fringe is cut
/// loose and swings on its own. Rendered as round shaded cord, drawn back to front so the
/// over-and-under of each crossing reads the way it does in the hand.
/// </summary>
public sealed unsafe class GpuSinnetSketch : IGpuSketch, IConfigurableSketch, IPointerSketch
{
    private const int MaxSegments = 40000;
    private const float CordR = 0.0104f;
    private const float QuadScale = 2.9f;

    public string Title => "Kallista · Sinnet";

    private static readonly string[] PatternNames = { "Composed", "Net", "Spiral", "Chevron", "Diamond" };
    private static readonly string[] PaletteNames = { "Linen", "Jute", "Indigo", "Rose" };
    private static readonly string[] MaterialNames = { "Jute", "Yarn", "Cotton", "Silk" };
    private static readonly string[] ReadingNames = { "Material", "Twist", "Cord" };
    private static readonly string[] ArchetypeNames = { "Auto", "King", "Lovers", "Quest", "Warrior", "Mother" };
    private static readonly string[] MountNames = { "Auto", "Bar", "Hoop", "Twin" };
    private static readonly string[] FormatNames = { "Auto", "Portrait", "Panel", "Landscape" };

    private int _patternMode;
    private int _palette;
    private int _material;
    private int _reading;
    private int _archetype;
    private int _mount;
    private int _format;
    private float _density = 0.55f;
    private float _exposure = 1.15f;

    public IReadOnlyList<SketchOption> Options => new[]
    {
        new SketchOption { Name = "Scene", Choices = ArchetypeNames, DefaultIndex = 0, OnSelected = i => { _archetype = i; _needRetie = true; } },
        new SketchOption { Name = "Mount", Choices = MountNames, DefaultIndex = 0, OnSelected = i => { _mount = i; _needRetie = true; } },
        new SketchOption { Name = "Format", Choices = FormatNames, DefaultIndex = 0, OnSelected = i => { _format = i; _needRetie = true; } },
        new SketchOption { Name = "Pattern", Choices = PatternNames, DefaultIndex = 0, OnSelected = i => { _patternMode = i; _needRetie = true; } },
        new SketchOption { Name = "Material", Choices = MaterialNames, DefaultIndex = 0, OnSelected = i => _material = i },
        new SketchOption { Name = "Palette", Choices = PaletteNames, DefaultIndex = 0, OnSelected = i => { _palette = i; _needRetie = true; } },
        new SketchOption { Name = "Reading", Choices = ReadingNames, DefaultIndex = 0, OnSelected = i => _reading = i },
    };

    public IReadOnlyList<SketchSlider> Sliders => new[]
    {
        new SketchSlider { Name = "Density", Min = 0.0, Max = 1.0, Default = 0.55, Format = "0.00", OnChanged = v => { _density = (float)v; _needRetie = true; } },
        new SketchSlider { Name = "Exposure", Min = 0.4, Max = 2.5, Default = 1.15, Format = "0.00", OnChanged = v => _exposure = (float)v },
    };

    // Flattened cord nodes.
    private float[] _baseX = Array.Empty<float>();
    private float[] _baseY = Array.Empty<float>();
    private float[] _nodeZ = Array.Empty<float>();
    private float[] _nodeT = Array.Empty<float>();
    private float[] _nodeW = Array.Empty<float>();
    private float[] _curX = Array.Empty<float>();
    private float[] _curY = Array.Empty<float>();
    private float[] _prevX = Array.Empty<float>();
    private float[] _prevY = Array.Empty<float>();
    private float[] _restLen = Array.Empty<float>();
    private int[] _cordStart = Array.Empty<int>();
    private int[] _cordCount = Array.Empty<int>();
    private int[] _fringeAt = Array.Empty<int>();
    private int _strandCount;
    private int _nodeCount;

    // Segment draw order (sorted back to front once; z never changes).
    private int[] _segNode = Array.Empty<int>();
    private float[] _segTone = Array.Empty<float>();
    private float[] _segArc = Array.Empty<float>();
    private float[] _segWidth = Array.Empty<float>();
    private int _segCount;

    private readonly float[] _gpu = new float[MaxSegments * 12];
    private readonly Random _master = new();
    private int _panelSeed;
    private int _forcedSeed = -1;

    /// <summary>Reproduce one particular panel; every panel is identified by its seed.</summary>
    public int ForcedSeed { get => _forcedSeed; set { _forcedSeed = value; _needRetie = true; } }

    private bool _needRetie = true;
    private int _stage;          // 0 tying, 1 hanging, 2 releasing
    private float _tieY = 0.9f;
    private float _barY = 0.90f;
    private float _bottomY = -0.80f;
    private float _cordR = 0.0104f;
    private float _stageT;
    private float _fade = 1f;
    private float _sway, _swayV;
    private float _pointerPush;
    private string _recipe = "";

    private ComPtr<ID3D11Device> _device;
    private ComPtr<ID3D11DeviceContext> _context;
    private ComPtr<ID3D11VertexShader> _fullscreenVs;
    private ComPtr<ID3D11VertexShader> _cordVs;
    private ComPtr<ID3D11PixelShader> _cordPs;
    private ComPtr<ID3D11PixelShader> _wallPs;
    private ComPtr<ID3D11PixelShader> _brightPs;
    private ComPtr<ID3D11PixelShader> _blurHPs;
    private ComPtr<ID3D11PixelShader> _blurVPs;
    private ComPtr<ID3D11PixelShader> _tonemapPs;
    private ComPtr<ID3D11PixelShader> _captionPs;
    private ComPtr<ID3D11Texture2D> _capTex;
    private ComPtr<ID3D11ShaderResourceView> _capSrv;
    private float _capAspect = 6f;
    private float _capAlpha;
    private string _caption = "";
    private ComPtr<ID3D11Buffer> _cb;
    private ComPtr<ID3D11Buffer> _segBuf;
    private ComPtr<ID3D11ShaderResourceView> _segSrv;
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
    private int _bloomWidth, _bloomHeight, _texWidth, _texHeight;

    private string? _diagPath;
    private long _diagFrame;

    private struct SinnetParams
    {
        public Vector2 Res;
        public float CordRadius;
        public float QuadS;
        public uint Palette;
        public uint Material;
        public uint Reading;
        public float Exposure;
        public float BloomStrength;
        public float BloomThreshold;
        public float TieY;
        public float Fade;
        public float Time;
        public float CapY;
        public float CapHalfX;
        public float CapHalfY;
        public float CapAlpha;
        public float Pad0;
    }

    public void Initialize(GpuContext ctx)
    {
        _device = ctx.Device;
        _context = ctx.Context;
        CompileShaders(ctx);
        CreateConstantBuffer();
        CreateSegmentBuffer();
        CreateStates();
        CreateSizedResources(ctx);
        _diagPath = Environment.GetEnvironmentVariable("KALLISTA_SINNET_LOG");
        if (int.TryParse(Environment.GetEnvironmentVariable("KALLISTA_SINNET_SEED"), out int s) && s >= 0) _forcedSeed = s;
        _needRetie = true;
    }

    private void CompileShaders(GpuContext ctx)
    {
        byte[] fsVs = ctx.Compile(ShaderSource, "FullscreenVS", "vs_5_0");
        byte[] cordVs = ctx.Compile(ShaderSource, "CordVS", "vs_5_0");
        byte[] cordPs = ctx.Compile(ShaderSource, "CordPS", "ps_5_0");
        byte[] wallPs = ctx.Compile(ShaderSource, "WallPS", "ps_5_0");
        byte[] brightPs = ctx.Compile(ShaderSource, "BrightPS", "ps_5_0");
        byte[] blurHPs = ctx.Compile(ShaderSource, "BlurHPS", "ps_5_0");
        byte[] blurVPs = ctx.Compile(ShaderSource, "BlurVPS", "ps_5_0");
        byte[] tmPs = ctx.Compile(ShaderSource, "TonemapPS", "ps_5_0");
        byte[] capPs = ctx.Compile(ShaderSource, "CaptionPS", "ps_5_0");

        fixed (byte* p = fsVs) SilkMarshal.ThrowHResult(_device.CreateVertexShader(p, (nuint)fsVs.Length, (ID3D11ClassLinkage*)null, _fullscreenVs.GetAddressOf()));
        fixed (byte* p = cordVs) SilkMarshal.ThrowHResult(_device.CreateVertexShader(p, (nuint)cordVs.Length, (ID3D11ClassLinkage*)null, _cordVs.GetAddressOf()));
        fixed (byte* p = cordPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)cordPs.Length, (ID3D11ClassLinkage*)null, _cordPs.GetAddressOf()));
        fixed (byte* p = wallPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)wallPs.Length, (ID3D11ClassLinkage*)null, _wallPs.GetAddressOf()));
        fixed (byte* p = brightPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)brightPs.Length, (ID3D11ClassLinkage*)null, _brightPs.GetAddressOf()));
        fixed (byte* p = blurHPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)blurHPs.Length, (ID3D11ClassLinkage*)null, _blurHPs.GetAddressOf()));
        fixed (byte* p = blurVPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)blurVPs.Length, (ID3D11ClassLinkage*)null, _blurVPs.GetAddressOf()));
        fixed (byte* p = tmPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)tmPs.Length, (ID3D11ClassLinkage*)null, _tonemapPs.GetAddressOf()));
        fixed (byte* p = capPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)capPs.Length, (ID3D11ClassLinkage*)null, _captionPs.GetAddressOf()));
    }

    private void CreateConstantBuffer()
    {
        var desc = new BufferDesc
        {
            ByteWidth = (uint)((sizeof(SinnetParams) + 15) & ~15),
            Usage = Usage.Dynamic,
            BindFlags = (uint)BindFlag.ConstantBuffer,
            CPUAccessFlags = (uint)CpuAccessFlag.Write,
        };
        SilkMarshal.ThrowHResult(_device.CreateBuffer(&desc, (SubresourceData*)null, _cb.GetAddressOf()));
    }

    private void CreateSegmentBuffer()
    {
        var desc = new BufferDesc
        {
            ByteWidth = (uint)(MaxSegments * 48),
            Usage = Usage.Dynamic,
            BindFlags = (uint)BindFlag.ShaderResource,
            CPUAccessFlags = (uint)CpuAccessFlag.Write,
        };
        SilkMarshal.ThrowHResult(_device.CreateBuffer(&desc, (SubresourceData*)null, _segBuf.GetAddressOf()));
        var srv = new ShaderResourceViewDesc
        {
            Format = Format.FormatR32G32B32A32Float,
            ViewDimension = D3DSrvDimension.D3D11SrvDimensionBuffer,
        };
        srv.Anonymous.Buffer.FirstElement = 0;
        srv.Anonymous.Buffer.NumElements = MaxSegments * 3;
        SilkMarshal.ThrowHResult(_device.CreateShaderResourceView((ID3D11Resource*)_segBuf.Handle, &srv, _segSrv.GetAddressOf()));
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

        var rd = new RasterizerDesc { FillMode = FillMode.Solid, CullMode = CullMode.None, FrontCounterClockwise = 0, DepthClipEnable = 1 };
        SilkMarshal.ThrowHResult(_device.CreateRasterizerState(&rd, _noCull.GetAddressOf()));
    }

    private ComPtr<ID3D11Texture2D> CreateTarget(int w, int h, Format fmt, out ComPtr<ID3D11RenderTargetView> rtv, out ComPtr<ID3D11ShaderResourceView> srv)
    {
        ComPtr<ID3D11Texture2D> tex = default;
        var desc = new Texture2DDesc
        {
            Width = (uint)w, Height = (uint)h, MipLevels = 1, ArraySize = 1, Format = fmt,
            SampleDesc = new SampleDesc(1, 0), Usage = Usage.Default,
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

    // ---- Composition ----

    /// <summary>Compose a panel, then lay out its cords for drawing.</summary>
    private void Tie()
    {
        _panelSeed = _forcedSeed >= 0 ? _forcedSeed : _master.Next(1, int.MaxValue);
        var rng = new Random(_panelSeed);
        var pat = SinnetPattern.Compose(rng, _density, _patternMode, _palette == 2 ? 1 : (_palette == 3 ? 2 : 0), _archetype, _mount, _format);
        _recipe = string.Join(" · ", pat.Recipe);
        if (pat.Caption != _caption) { _caption = pat.Caption; BuildCaption(_caption); }
        _capAlpha = 0f;

        Flatten(pat);
        _stage = 0;
        _tieY = _barY + 0.06f;
        _stageT = 0;
        _fade = 1f;
        _sway = 0; _swayV = 0;
    }

    /// <summary>Rasterise the placard once per panel; a few glyphs are not worth a font atlas.</summary>
    private void BuildCaption(string text)
    {
        _capSrv.Dispose(); _capSrv = default;
        _capTex.Dispose(); _capTex = default;
        if (string.IsNullOrWhiteSpace(text)) return;

        using var probe = new System.Drawing.Bitmap(1, 1);
        using var gp = System.Drawing.Graphics.FromImage(probe);
        using var font = new System.Drawing.Font("Georgia", 46f, System.Drawing.FontStyle.Italic, System.Drawing.GraphicsUnit.Pixel);
        var m = gp.MeasureString(text, font);
        int w = Math.Max(8, (int)MathF.Ceiling(m.Width) + 20);
        int h = Math.Max(8, (int)MathF.Ceiling(m.Height) + 14);

        using var bmp = new System.Drawing.Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = System.Drawing.Graphics.FromImage(bmp))
        {
            g.Clear(System.Drawing.Color.Transparent);
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using var brush = new System.Drawing.SolidBrush(System.Drawing.Color.White);
            g.DrawString(text, font, brush, 10, 7);
        }

        var rect = new System.Drawing.Rectangle(0, 0, w, h);
        var data = bmp.LockBits(rect, System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        var pixels = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
            Marshal.Copy(data.Scan0 + y * data.Stride, pixels, y * w * 4, w * 4);
        bmp.UnlockBits(data);
        // premultiply so it composites with the same blend state as the cords
        for (int i = 0; i < pixels.Length; i += 4)
        {
            float a = pixels[i + 3] / 255f;
            pixels[i] = (byte)(pixels[i] * a);
            pixels[i + 1] = (byte)(pixels[i + 1] * a);
            pixels[i + 2] = (byte)(pixels[i + 2] * a);
        }

        var desc = new Texture2DDesc
        {
            Width = (uint)w, Height = (uint)h, MipLevels = 1, ArraySize = 1,
            Format = Format.FormatB8G8R8A8Unorm, SampleDesc = new SampleDesc(1, 0),
            Usage = Usage.Immutable, BindFlags = (uint)BindFlag.ShaderResource,
        };
        fixed (byte* p = pixels)
        {
            var init = new SubresourceData { PSysMem = p, SysMemPitch = (uint)(w * 4) };
            SilkMarshal.ThrowHResult(_device.CreateTexture2D(&desc, &init, _capTex.GetAddressOf()));
        }
        SilkMarshal.ThrowHResult(_device.CreateShaderResourceView((ID3D11Resource*)_capTex.Handle, (ShaderResourceViewDesc*)null, _capSrv.GetAddressOf()));
        _capAspect = w / (float)h;
    }

    private static float Lerp(float a, float b, float t) => a + (b - a) * Math.Clamp(t, 0f, 1f);

    private void Flatten(SinnetPattern pat)
    {
        _barY = pat.BarY; _bottomY = pat.BottomY; _cordR = pat.CordRadius;
        int n = 0;
        for (int c = 0; c < SinnetPattern.Cords; c++) n += pat.Paths[c].Count;
        foreach (var hw in pat.Hardware) n += hw.Path.Count;
        int total = n;
        _strandCount = SinnetPattern.Cords + pat.Hardware.Count;

        Array.Resize(ref _baseX, total); Array.Resize(ref _baseY, total); Array.Resize(ref _nodeZ, total);
        Array.Resize(ref _nodeT, total); Array.Resize(ref _nodeW, total);
        Array.Resize(ref _curX, total); Array.Resize(ref _curY, total);
        Array.Resize(ref _prevX, total); Array.Resize(ref _prevY, total);
        Array.Resize(ref _restLen, total);
        Array.Resize(ref _cordStart, _strandCount);
        Array.Resize(ref _cordCount, _strandCount);
        Array.Resize(ref _fringeAt, _strandCount);

        int k = 0;
        var tone = new float[total];
        for (int c = 0; c < SinnetPattern.Cords; c++)
        {
            _cordStart[c] = k;
            _cordCount[c] = pat.Paths[c].Count;
            _fringeAt[c] = k + pat.FringeStart[c];
            float t = pat.Tone[c] + pat.Dye[c] * 2f;
            foreach (var nd in pat.Paths[c])
            {
                _baseX[k] = nd.X; _baseY[k] = nd.Y; _nodeZ[k] = nd.Z; _nodeT[k] = nd.T;
                _nodeW[k] = _cordR; tone[k] = t;
                k++;
            }
        }
        for (int h = 0; h < pat.Hardware.Count; h++)
        {
            int c = SinnetPattern.Cords + h;
            var hw = pat.Hardware[h];
            _cordStart[c] = k;
            _cordCount[c] = hw.Path.Count;
            _fringeAt[c] = k + hw.Path.Count;
            foreach (var nd in hw.Path)
            {
                _baseX[k] = nd.X; _baseY[k] = nd.Y; _nodeZ[k] = nd.Z; _nodeT[k] = 0f;
                _nodeW[k] = hw.Radius; tone[k] = 4.5f;
                k++;
            }
        }
        _nodeCount = total;

        Array.Copy(_baseX, _curX, total);
        Array.Copy(_baseY, _curY, total);
        Array.Copy(_baseX, _prevX, total);
        Array.Copy(_baseY, _prevY, total);

        // rest lengths for the free fringe
        for (int c = 0; c < _strandCount; c++)
        {
            int s = _cordStart[c], cnt = _cordCount[c];
            for (int i = s + 1; i < s + cnt; i++)
            {
                float dx = _baseX[i] - _baseX[i - 1], dy = _baseY[i] - _baseY[i - 1];
                _restLen[i] = MathF.Sqrt(dx * dx + dy * dy);
            }
        }

        // segment descriptors, sorted back to front so painter's order resolves crossings
        int segs = 0;
        for (int c = 0; c < _strandCount; c++) segs += Math.Max(0, _cordCount[c] - 1);
        segs = Math.Min(segs, MaxSegments);
        Array.Resize(ref _segNode, segs); Array.Resize(ref _segTone, segs);
        Array.Resize(ref _segArc, segs); Array.Resize(ref _segWidth, segs);

        var idx = new List<int>(segs);
        var arcOf = new float[total];
        for (int c = 0; c < _strandCount; c++)
        {
            int s = _cordStart[c], cnt = _cordCount[c];
            float arc = 0;
            for (int i = s; i < s + cnt - 1; i++)
            {
                arcOf[i] = arc;
                arc += _restLen[i + 1];
                idx.Add(i);
            }
        }
        idx.Sort((a, b) =>
        {
            float za = (_nodeZ[a] + _nodeZ[a + 1]) * 0.5f;
            float zb = (_nodeZ[b] + _nodeZ[b + 1]) * 0.5f;
            return za.CompareTo(zb);
        });
        _segCount = Math.Min(idx.Count, segs);
        for (int i = 0; i < _segCount; i++)
        {
            int nd = idx[i];
            _segNode[i] = nd;
            _segTone[i] = tone[nd];
            _segArc[i] = arcOf[nd];
            _segWidth[i] = _nodeW[nd];
        }
    }

    // ---- Drape ----

    private void Step(float dt)
    {
        // the knotted body is stiff: it swings from the bar as one piece
        float k = 5.0f, damp = 0.6f;
        _swayV += (-k * _sway - damp * _swayV + _pointerPush) * dt;
        _sway += _swayV * dt;
        _pointerPush *= MathF.Exp(-dt * 3f);
        float breeze = 0.010f * MathF.Sin((float)Environment.TickCount64 * 0.00021f)
                     + 0.005f * MathF.Sin((float)Environment.TickCount64 * 0.00047f + 1.3f);
        float theta = _sway + breeze;

        for (int c = 0; c < _strandCount; c++)
        {
            int s = _cordStart[c], cnt = _cordCount[c], fr = _fringeAt[c];
            for (int i = s; i < s + cnt && i < fr; i++)
            {
                _curX[i] = _baseX[i] + theta * (_barY - _baseY[i]);
                _curY[i] = _baseY[i];
            }
        }

        // below the last knot the cords are cut loose and swing on their own
        float gy = -2.6f;
        float wind = 0.22f * MathF.Sin((float)Environment.TickCount64 * 0.00033f) + 0.10f * MathF.Sin((float)Environment.TickCount64 * 0.00091f + 2.1f);
        float dt2 = dt * dt;
        for (int c = 0; c < SinnetPattern.Cords; c++)
        {
            int s = _cordStart[c], cnt = _cordCount[c], fr = _fringeAt[c];
            for (int i = Math.Max(fr, s + 1); i < s + cnt; i++)
            {
                float px = _curX[i], py = _curY[i];
                float vx = (px - _prevX[i]) * 0.94f, vy = (py - _prevY[i]) * 0.94f;
                float below = MathF.Max(0f, _baseY[Math.Min(fr, s + cnt - 1)] - _baseY[i]);
                _curX[i] = px + vx + (wind * below) * dt2;
                _curY[i] = py + vy + gy * dt2;
                _prevX[i] = px; _prevY[i] = py;
            }
            for (int pass = 0; pass < 3; pass++)
            {
                for (int i = Math.Max(fr, s + 1); i < s + cnt; i++)
                {
                    float dx = _curX[i] - _curX[i - 1], dy = _curY[i] - _curY[i - 1];
                    float d = MathF.Sqrt(dx * dx + dy * dy);
                    if (d < 1e-6f) continue;
                    float diff = (d - _restLen[i]) / d;
                    bool anchored = i - 1 < fr;
                    float wA = anchored ? 0f : 0.5f;
                    float wB = anchored ? 1f : 0.5f;
                    _curX[i - 1] += dx * diff * wA; _curY[i - 1] += dy * diff * wA;
                    _curX[i] -= dx * diff * wB; _curY[i] -= dy * diff * wB;
                }
            }
        }
    }

    private void Cycle(float dt)
    {
        if (_stage == 0)
        {
            _tieY -= dt * 0.42f;   // the hands work down the panel
            if (_tieY < _bottomY - 0.10f) { _stage = 1; _stageT = 0; }
        }
        else if (_stage == 1)
        {
            _stageT += dt;
            // the piece is named once it is finished, not while it is being tied
            _capAlpha = Math.Min(1f, _capAlpha + dt * 0.7f);
            if (_stageT > 14f) { _stage = 2; _stageT = 0; }
        }
        else
        {
            _stageT += dt;
            _fade = Math.Max(0f, 1f - _stageT * 0.7f);
            _capAlpha = _fade;
            if (_fade <= 0.001f) _needRetie = true;
        }
    }

    public void Render(GpuContext ctx, FrameInfo frame)
    {
        if (_needRetie) { Tie(); _needRetie = false; }
        float dt = (float)Math.Min(frame.DeltaSeconds, 1.0 / 30.0);
        Step(dt);
        Cycle(dt);
        UploadSegments();
        UpdateConstants(ctx, (float)frame.TotalSeconds);

        if (_diagPath != null && (++_diagFrame % 60 == 0))
            File.AppendAllText(_diagPath, $"f={_diagFrame} seed={_panelSeed} stage={_stage} tieY={_tieY:0.00} segs={_segCount} caption=\"{_caption}\" recipe={_recipe}\n");

        ID3D11Buffer* cb = _cb.Handle;
        _context.VSSetConstantBuffers(0, 1, &cb);
        _context.PSSetConstantBuffers(0, 1, &cb);
        _context.IASetInputLayout((ID3D11InputLayout*)null);
        _context.IASetPrimitiveTopology(D3DPrimitiveTopology.D3DPrimitiveTopologyTrianglelist);
        _context.RSSetState(_noCull);

        SetViewport(_texWidth, _texHeight);
        _context.OMSetBlendState((ID3D11BlendState*)null, (float*)null, 0xffffffff);
        ID3D11RenderTargetView* screen = _screenRtv.Handle;
        _context.OMSetRenderTargets(1, &screen, (ID3D11DepthStencilView*)null);
        _context.VSSetShader(_fullscreenVs, (ID3D11ClassInstance**)null, 0);
        _context.PSSetShader(_wallPs, (ID3D11ClassInstance**)null, 0);
        _context.Draw(3, 0);

        _context.OMSetBlendState(_alphaBlend, (float*)null, 0xffffffff);
        _context.VSSetShader(_cordVs, (ID3D11ClassInstance**)null, 0);
        _context.PSSetShader(_cordPs, (ID3D11ClassInstance**)null, 0);
        ID3D11ShaderResourceView* ssrv = _segSrv.Handle;
        _context.VSSetShaderResources(3, 1, &ssrv);
        _context.Draw((uint)(_segCount * 6), 0);
        ID3D11ShaderResourceView* nullSrv = null;
        _context.VSSetShaderResources(3, 1, &nullSrv);

        _context.OMSetBlendState((ID3D11BlendState*)null, (float*)null, 0xffffffff);
        Bloom();
        SetViewport(_texWidth, _texHeight);
        Composite(ctx);
    }

    private void UploadSegments()
    {
        for (int i = 0; i < _segCount; i++)
        {
            int n = _segNode[i];
            int o = i * 12;
            _gpu[o] = _curX[n]; _gpu[o + 1] = _curY[n];
            _gpu[o + 2] = _curX[n + 1]; _gpu[o + 3] = _curY[n + 1];
            _gpu[o + 4] = (_nodeZ[n] + _nodeZ[n + 1]) * 0.5f;
            _gpu[o + 5] = _segWidth[i];
            _gpu[o + 6] = _segTone[i];
            _gpu[o + 7] = _segArc[i];
            _gpu[o + 8] = _nodeT[n];
            _gpu[o + 9] = _nodeT[n + 1];
            _gpu[o + 10] = _restLen[n + 1];
            _gpu[o + 11] = 0f;
        }
        MappedSubresource mapped = default;
        SilkMarshal.ThrowHResult(_context.Map((ID3D11Resource*)_segBuf.Handle, 0, Map.WriteDiscard, 0, ref mapped));
        fixed (float* src = _gpu) Unsafe.CopyBlock(mapped.PData, src, (uint)(_segCount * 48));
        _context.Unmap((ID3D11Resource*)_segBuf.Handle, 0);
    }

    private void UpdateConstants(GpuContext ctx, float t)
    {
        var sp = new SinnetParams
        {
            Res = new Vector2(ctx.Width, ctx.Height),
            CordRadius = _cordR,
            QuadS = QuadScale,
            Palette = (uint)_palette,
            Material = (uint)_material,
            Reading = (uint)_reading,
            Exposure = _exposure,
            BloomStrength = 0.35f,
            BloomThreshold = 0.75f,
            TieY = _tieY,
            Fade = _fade,
            Time = t,
            CapY = _bottomY - 0.105f,
            CapHalfX = 0.042f * _capAspect,
            CapHalfY = 0.042f,
            CapAlpha = _capAlpha,
            Pad0 = 0,
        };
        MappedSubresource mapped = default;
        SilkMarshal.ThrowHResult(_context.Map((ID3D11Resource*)_cb.Handle, 0, Map.WriteDiscard, 0, ref mapped));
        *(SinnetParams*)mapped.PData = sp;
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

        if (_capAlpha > 0.002f && _capSrv.Handle != null)
        {
            _context.OMSetBlendState(_alphaBlend, (float*)null, 0xffffffff);
            _context.PSSetShader(_captionPs, (ID3D11ClassInstance**)null, 0);
            ID3D11ShaderResourceView* cap = _capSrv.Handle;
            _context.PSSetShaderResources(2, 1, &cap);
            _context.Draw(3, 0);
            ID3D11ShaderResourceView* nullCap = null;
            _context.PSSetShaderResources(2, 1, &nullCap);
            _context.OMSetBlendState((ID3D11BlendState*)null, (float*)null, 0xffffffff);
        }
    }

    public void PointerDown(float x, float y, int width, int height) => Push(x, width);
    public void PointerDrag(float x, float y, int width, int height) => Push(x, width);
    public void PointerUp() { }

    private void Push(float x, int width)
    {
        float sx = x / Math.Max(1, width) * 2f - 1f;
        _pointerPush = sx * 1.6f;
    }

    public void Dispose()
    {
        _capSrv.Dispose(); _capTex.Dispose();
        DisposeTarget(ref _bloomTexB, ref _bloomRtvB, ref _bloomSrvB);
        DisposeTarget(ref _bloomTexA, ref _bloomRtvA, ref _bloomSrvA);
        DisposeTarget(ref _screenTex, ref _screenRtv, ref _screenSrv);
        _alphaBlend.Dispose(); _noCull.Dispose(); _clampSampler.Dispose();
        _segSrv.Dispose(); _segBuf.Dispose(); _cb.Dispose();
        _tonemapPs.Dispose(); _blurVPs.Dispose(); _blurHPs.Dispose(); _brightPs.Dispose();
        _wallPs.Dispose(); _captionPs.Dispose(); _cordPs.Dispose(); _cordVs.Dispose(); _fullscreenVs.Dispose();
    }

    private const string ShaderSource = """
        cbuffer CB : register(b0)
        {
            float2 Res;
            float CordRadius;
            float QuadS;
            uint Palette;
            uint Material;
            uint Reading;
            float Exposure;
            float BloomStrength;
            float BloomThreshold;
            float TieY;
            float Fade;
            float Time;
            float CapY;
            float CapHalfX;
            float CapHalfY;
            float CapAlpha;
            float Pad0;
        };

        Buffer<float4> Segs : register(t3);
        Texture2D Tex0 : register(t0);
        Texture2D Tex1 : register(t1);
        Texture2D CapTex : register(t2);
        SamplerState Samp : register(s0);

        struct FSOut { float4 pos : SV_Position; float2 uv : TEXCOORD0; };
        FSOut FullscreenVS(uint vid : SV_VertexID)
        {
            FSOut o;
            o.uv = float2((vid << 1) & 2, vid & 2);
            o.pos = float4(o.uv * float2(2, -2) + float2(-1, 1), 0, 1);
            return o;
        }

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
            float2(0,-1), float2(1,-1), float2(1,1),
            float2(0,-1), float2(1,1), float2(0,1)
        };

        struct COut
        {
            float4 pos : SV_Position;
            float2 bpos : TEXCOORD0;
            float4 seg : TEXCOORD1;    // p0.xy, p1.xy
            float4 misc : TEXCOORD2;   // depth, cord radius, tone code, arc at p0
            float3 twist : TEXCOORD3;  // turns at p0 and p1, then the segment's rest length
        };

        COut CordVS(uint vid : SV_VertexID)
        {
            uint si = vid / 6;
            uint k = vid % 6;
            float4 a = Segs[si * 3];
            float4 b = Segs[si * 3 + 1];
            float4 c3 = Segs[si * 3 + 2];
            float2 p0 = a.xy, p1 = a.zw;
            float2 d = p1 - p0;
            float len = length(d);
            float2 t = len > 1e-6 ? d / len : float2(0, 1);
            float2 n = float2(-t.y, t.x);

            float hw = b.y * QuadS;
            // the panel is tied from the top down; anything below the working line is not there yet
            float midY = (p0.y + p1.y) * 0.5;
            if (midY < TieY) hw = 0.0;

            float2 q = QUAD[k];
            float2 p = lerp(p0, p1, q.x) + n * q.y * hw + t * (q.x * 2.0 - 1.0) * hw;

            COut o;
            o.pos = float4(boardToClip(p), 0, 1);
            o.bpos = p;
            o.seg = float4(p0, p1);
            o.misc = float4(b.x, b.y, b.z, b.w);
            o.twist = c3.xyz;
            return o;
        }

        void paletteColors(uint pal, out float3 lo, out float3 hi, out float3 dye)
        {
            if (pal == 1) { lo = float3(0.34, 0.24, 0.13); hi = float3(0.86, 0.68, 0.42); dye = float3(0.40, 0.26, 0.15); }
            else if (pal == 2) { lo = float3(0.44, 0.41, 0.35); hi = float3(0.94, 0.90, 0.80); dye = float3(0.13, 0.20, 0.44); }
            else if (pal == 3) { lo = float3(0.46, 0.42, 0.38); hi = float3(0.95, 0.90, 0.84); dye = float3(0.62, 0.34, 0.36); }
            else { lo = float3(0.42, 0.37, 0.30); hi = float3(0.96, 0.90, 0.78); dye = float3(0.55, 0.48, 0.38); }
        }

        float h21(float2 p)
        {
            p = frac(p * float2(123.34, 345.45));
            p += dot(p, p + 34.345);
            return frac(p.x * p.y);
        }

        // Each cord is a real material: how hard it is spun, how much it frays, how it takes light.
        void materialParams(uint m, out float plies, out float plyPitch, out float grain,
                            out float fuzzLen, out float fuzzAmt, out float fuzzDens,
                            out float specPow, out float specAmt, out float edge)
        {
            if (m == 1)        // yarn: soft, light, a dense halo of fibres
            { plies = 2.0; plyPitch = 128.0; grain = 0.07; fuzzLen = 1.05; fuzzAmt = 0.40; fuzzDens = 190.0; specPow = 5.0;  specAmt = 0.05; edge = 0.55; }
            else if (m == 2)   // cotton rope: three plies, mild nap, gentle sheen
            { plies = 3.0; plyPitch = 172.0; grain = 0.05; fuzzLen = 0.34; fuzzAmt = 0.18; fuzzDens = 120.0; specPow = 18.0; specAmt = 0.22; edge = 0.90; }
            else if (m == 3)   // silk: smooth, hard-edged, a bright band down its length
            { plies = 2.0; plyPitch = 210.0; grain = 0.015; fuzzLen = 0.0; fuzzAmt = 0.0;  fuzzDens = 60.0;  specPow = 70.0; specAmt = 0.85; edge = 1.00; }
            else               // jute: dense, wiry, hard-spun, with the occasional stray strand
            { plies = 3.0; plyPitch = 158.0; grain = 0.13; fuzzLen = 0.85; fuzzAmt = 0.20; fuzzDens = 55.0;  specPow = 9.0;  specAmt = 0.10; edge = 0.95; }
        }

        float3 twistRamp(float x)
        {
            // cool where rotation cancels, hot where it accumulates
            float3 a = float3(0.20, 0.32, 0.46);
            float3 b = float3(0.35, 0.72, 0.72);
            float3 c = float3(0.98, 0.78, 0.32);
            float3 d = float3(1.05, 0.36, 0.22);
            return x < 0.33 ? lerp(a, b, x / 0.33)
                 : (x < 0.66 ? lerp(b, c, (x - 0.33) / 0.33) : lerp(c, d, saturate((x - 0.66) / 0.34)));
        }

        float4 CordPS(COut i) : SV_Target
        {
            float2 p0 = i.seg.xy, p1 = i.seg.zw;
            float2 ba = p1 - p0, pa = i.bpos - p0;
            float bb = max(dot(ba, ba), 1e-12);
            float hRaw = dot(pa, ba) / bb;
            // Keep the start hemisphere but drop the end cap: consecutive segments then tile
            // without overlapping, and the next segment's hemisphere fills the corner as a round
            // join. A cord's last segment ends flat, which is what a cut end looks like anyway.
            if (hRaw > 1.0) discard;
            float hParam = saturate(hRaw);
            float2 delta = pa - ba * hParam;
            float dist = length(delta);
            float rad = i.misc.y;
            float r = dist / max(rad, 1e-6);
            float2 dir = dist > 1e-6 ? delta / dist : float2(0, 1);

            float tv = i.misc.z;
            float isWood = tv >= 4.0 ? 1.0 : 0.0;
            float isDye = (tv >= 2.0 && tv < 4.0) ? 1.0 : 0.0;
            float tone = tv - isWood * 4.0 - isDye * 2.0;

            float plies, plyPitch, grain, fuzzLen, fuzzAmt, fuzzDens, specPow, specAmt, edge;
            materialParams(Material, plies, plyPitch, grain, fuzzLen, fuzzAmt, fuzzDens, specPow, specAmt, edge);
            if (isWood > 0.5) { fuzzLen = 0.0; fuzzAmt = 0.0; grain = 0.10; specPow = 24.0; specAmt = 0.18; plies = 0.0; }

            // arc length along the cord, measured on the rest shape so the fibre pattern stays
            // continuous across nodes even where the fringe stretches
            float segLen = sqrt(bb);
            float arc = i.misc.w + hParam * (i.twist.z > 1e-6 ? i.twist.z : segLen);

            float aCord = smoothstep(1.0 + 0.10 * (1.0 - edge), 1.0 - 0.16 * (2.0 - edge), r);

            float inSpan = step(0.0, hRaw) * step(hRaw, 1.0);

            // fuzz: strands standing off the surface. Sparse and long reads as stray fibres
            // (jute); dense and short reads as a soft halo (yarn). Sideways only, like the
            // shadow below, or each node would print a tick on its neighbour.
            float fuzzA = 0.0;
            if (fuzzAmt > 0.0 && r > 0.85)
            {
                float ang = atan2(dir.y, dir.x);
                float cell = floor(ang * fuzzDens * 0.15) + floor(arc * fuzzDens);
                float hcell = h21(float2(cell, cell * 0.37));
                float reach = 1.0 + fuzzLen * hcell * hcell;
                fuzzA = (r < reach) ? fuzzAmt * saturate(1.0 - (r - 1.0) / max(fuzzLen, 1e-3)) * (0.55 + 0.45 * hcell) : 0.0;
                fuzzA *= (1.0 - aCord) * inSpan;
            }

            // Contact shadow, cast only alongside the cord. If it spilled past the caps, every
            // node would tick-mark its own neighbour and the cord would read as a string of beads.
            float shadowA = (r > 1.0) ? inSpan * saturate((QuadS - r) / (QuadS - 1.0)) * (1.0 - aCord) * 0.40 : 0.0;
            shadowA *= saturate(1.0 - fuzzA * 2.2);
            if (aCord + fuzzA + shadowA <= 0.004) discard;

            // round cord: the surface normal comes straight from the capsule distance field
            float rc = min(r, 1.0);
            float3 nrm = normalize(float3(dir * rc, sqrt(saturate(1.0 - rc * rc))));
            float3 L = normalize(float3(-0.42, 0.52, 0.74));
            float diff = saturate(dot(nrm, L));
            float3 H = normalize(L + float3(0, 0, 1));
            float spec = pow(saturate(dot(nrm, H)), specPow) * specAmt;

            float3 lo, hi, dye;
            paletteColors(Palette, lo, hi, dye);
            float3 baseCol = lerp(lo, hi, tone);
            baseCol = lerp(baseCol, dye, isDye);
            baseCol = lerp(baseCol, float3(0.20, 0.14, 0.09), isWood);

            if (Reading == 1)
            {
                float turns = lerp(i.twist.x, i.twist.y, hParam);
                baseCol = lerp(baseCol, twistRamp(saturate(abs(turns) / 5.0)), isWood > 0.5 ? 0.0 : 0.92);
            }
            else if (Reading == 2)
            {
                float hue = frac(tone * 3.17 + isDye * 0.5);
                float3 rgb = saturate(abs(frac(hue + float3(0, 2.0 / 3.0, 1.0 / 3.0)) * 6.0 - 3.0) - 1.0);
                baseCol = lerp(baseCol, 0.30 + 0.70 * rgb, isWood > 0.5 ? 0.0 : 0.80);
            }

            // The plies spiralling around the cord. The across-cord term is deliberately under
            // one full turn so it resolves as a groove rather than aliasing, and each cord gets
            // its own phase so the twist does not line up into rows across the panel.
            float2 tang = ba / max(segLen, 1e-6);
            float2 perp = float2(-tang.y, tang.x);
            float csign = clamp(dot(dir, perp) * rc, -1.0, 1.0);
            float phi = asin(csign);
            float ply = plies > 0.0 ? 0.5 + 0.5 * cos(phi * plies * 0.42 + arc * plyPitch + tone * 43.0) : 1.0;
            float fib = h21(float2(floor(arc * 900.0), floor(csign * 3.0 + 4.0)));
            float shade = (0.32 + 0.86 * diff) * lerp(0.93, 1.0, ply) * (1.0 - grain * fib);

            float dz = saturate(i.misc.x * 0.5 + 0.5);
            shade *= lerp(0.55, 1.0, dz);

            float3 col = baseCol * shade + spec * (1.0 - isWood);
            float3 fuzzCol = baseCol * (0.86 + 0.34 * diff) * 1.18;

            float3 outRgb = (col * aCord + fuzzCol * fuzzA) * Fade;
            float outA = (aCord + fuzzA + shadowA) * Fade;
            return float4(outRgb, outA);
        }

        float4 WallPS(FSOut i) : SV_Target
        {
            float2 b = clipToBoard(i.uv);
            float3 top = float3(0.070, 0.063, 0.056);
            float3 bot = float3(0.030, 0.026, 0.024);
            float3 col = lerp(bot, top, saturate(b.y * 0.5 + 0.5));
            // a soft pool of light behind the piece
            float g = exp(-dot(b, b) * 0.9);
            col += float3(0.045, 0.038, 0.030) * g;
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
            float vig = smoothstep(0.98, 0.32, length(q));
            mapped *= lerp(0.72, 1.0, vig);
            return float4(mapped, 1.0);
        }

        // The placard, set below the hem once the panel is finished.
        float4 CaptionPS(FSOut i) : SV_Target
        {
            float2 b = clipToBoard(i.uv);
            float2 d = (b - float2(0.0, CapY)) / float2(CapHalfX, CapHalfY);
            if (abs(d.x) > 1.0 || abs(d.y) > 1.0) discard;
            float2 uv = float2(d.x * 0.5 + 0.5, 0.5 - d.y * 0.5);
            float4 t = CapTex.SampleLevel(Samp, uv, 0);
            return t * CapAlpha * float4(0.78, 0.73, 0.64, 0.88);
        }
        """;
}
