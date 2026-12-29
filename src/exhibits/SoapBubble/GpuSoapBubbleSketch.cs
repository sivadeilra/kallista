using System.Numerics;
using System.Runtime.InteropServices;
using Kallista.Canvas;
using Kallista.Gpu;
using Silk.NET.Core.Native;
using Silk.NET.Direct3D11;
using Silk.NET.DXGI;

/// <summary>
/// SoapBubble — Prime-factorization cellular catenary foam on Direct3D 11.
///
/// Each unique prime F sprouts a logarithmic chain of vertices from the origin:
///   Origin (1) -> v_F(1) -> v_F(2) -> ... -> v_F(e)
/// Monochromatic integers (1 and prime powers F^e) are skipped; every polychromatic
/// integer N (>= 2 distinct prime factors) connects its terminal prime-power vertices
/// with flexible ropes pushed outward from the origin into iridescent catenaries, while
/// the v_F chains radially repulse each other to fill 2-D and vaulted 3-D space.
/// </summary>
public sealed unsafe class GpuSoapBubbleSketch : IGpuSketch, IConfigurableSketch, IPointerSketch {
    private const int MoteCount = 49_152;
    private const int ThreadGroupSize = 256;
    private const uint RopeSubdivs = 48;

    private static readonly string[] FormNames = {
        "Live Genesis (1 -> 540)",
        "Sparse Cells (N = 120)",
        "Rose Window (N = 360)",
        "Dense Lattice (N = 840)",
        "Vaulted Dome (3D)",
    };

    private static readonly string[] TopologyNames = {
        "Plateau Cells (120°)",
        "Pairwise Catenaries",
    };

    private static readonly string[] PaletteNames = {
        "Iridescent Film",
        "Venetian Glass",
        "Deep Radiolaria",
        "Platinum Minimal",
    };

    public string Title => "Kallista · Soap Bubble";

    private int _formIndex;
    private int _topologyIndex;
    private int _paletteIndex;
    private float _growthSpeed = 1.00f;
    private float _inflation = 0.65f;
    private float _chainRepulsion = 1.00f;
    private float _filmLuminance = 1.00f;
    private float _zoom = 1.00f;
    private float _soundVolume = 0.50f;

    public IReadOnlyList<SketchOption> Options => new[] {
        new SketchOption {
            Name = "Form",
            Choices = FormNames,
            DefaultIndex = 0,
            OnSelected = SetFormIndex,
        },
        new SketchOption {
            Name = "Topology",
            Choices = TopologyNames,
            DefaultIndex = 0,
            OnSelected = SetTopologyIndex,
        },
        new SketchOption {
            Name = "Palette",
            Choices = PaletteNames,
            DefaultIndex = 0,
            OnSelected = i => _paletteIndex = i,
        },
    };

    public IReadOnlyList<SketchSlider> Sliders => new[] {
        new SketchSlider {
            Name = "Growth",
            Min = 0.20,
            Max = 3.00,
            Default = 1.00,
            Format = "0.00x",
            OnChanged = v => _growthSpeed = (float)v,
        },
        new SketchSlider {
            Name = "Inflate",
            Min = 0.15,
            Max = 1.50,
            Default = 0.65,
            Format = "0.00",
            OnChanged = v => _inflation = (float)v,
        },
        new SketchSlider {
            Name = "Spread",
            Min = 0.35,
            Max = 2.00,
            Default = 1.00,
            Format = "0.00",
            OnChanged = v => _chainRepulsion = (float)v,
        },
        new SketchSlider {
            Name = "Film",
            Min = 0.35,
            Max = 2.00,
            Default = 1.00,
            Format = "0.00",
            OnChanged = v => _filmLuminance = (float)v,
        },
        new SketchSlider {
            Name = "Zoom",
            Min = 0.50,
            Max = 2.40,
            Default = 1.00,
            Format = "0.00",
            OnChanged = v => _zoom = (float)v,
        },
        new SketchSlider {
            Name = "Sound",
            Min = 0.00,
            Max = 1.00,
            Default = 0.50,
            Format = "0.00",
            OnChanged = v => {
                _soundVolume = (float)v;
                _audio.Synth.SetVolume(_soundVolume);
            },
        },
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct SoapParams {
        public Matrix4x4 ViewProj;
        public Vector2 Resolution;
        public float Time;
        public float Dt;
        public Vector3 CamRight;
        public uint ActiveRopes;
        public Vector3 CamUp;
        public uint MoteCount;
        public uint Palette;
        public float FilmLuminance;
        public float Exposure;
        public float BloomStrength;
        public float SanctuaryRadius;
        public float ShimmerSpeed;
        public float CamDist;
        public float DomeWeight;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MoteGpu {
        public uint RopeIdx;
        public float U;
        public float Speed;
        public float Seed;
    }

    private readonly PrimeFoamGraph _graph;
    private readonly PrimeFoamSolver _solver;
    private readonly SoapBubbleAudioEngine _audio = new();

    private readonly RopePointGpu[] _ropePointsCpu;
    private readonly RopeMetaGpu[] _ropeMetaCpu;
    private readonly SpokeSegGpu[] _spokeSegsCpu;
    private readonly FoamNodeGpu[] _nodesCpu;

    private int _activeSpokeSegs;
    private int _activeNodes;
    private double _elapsedTime;
    private bool _paused;

    // Camera orbit / 3D dome tilt state
    private float _camYaw;
    private float _camPitch;
    private float _targetYaw;
    private float _targetPitch;
    private bool _pointerDown;
    private bool _pointerDragged;
    private float _downX;
    private float _downY;
    private float _lastX;
    private float _lastY;
    private Matrix4x4 _lastViewProj = Matrix4x4.Identity;
    private int _lastWidth = 1280;
    private int _lastHeight = 800;

    // D3D11 resources
    private ComPtr<ID3D11Device> _device;
    private ComPtr<ID3D11DeviceContext> _context;

    private ComPtr<ID3D11ComputeShader> _moteCs;
    private ComPtr<ID3D11VertexShader> _membraneVs;
    private ComPtr<ID3D11PixelShader> _membranePs;
    private ComPtr<ID3D11VertexShader> _ropeVs;
    private ComPtr<ID3D11PixelShader> _ropePs;
    private ComPtr<ID3D11VertexShader> _spokeVs;
    private ComPtr<ID3D11PixelShader> _spokePs;
    private ComPtr<ID3D11VertexShader> _nodeVs;
    private ComPtr<ID3D11PixelShader> _nodePs;
    private ComPtr<ID3D11VertexShader> _moteVs;
    private ComPtr<ID3D11PixelShader> _motePs;
    private ComPtr<ID3D11VertexShader> _fullscreenVs;
    private ComPtr<ID3D11PixelShader> _brightPs;
    private ComPtr<ID3D11PixelShader> _blurHPs;
    private ComPtr<ID3D11PixelShader> _blurVPs;
    private ComPtr<ID3D11PixelShader> _tonemapPs;

    private ComPtr<ID3D11Buffer> _cb;
    private ComPtr<ID3D11Buffer> _ropePointBuf;
    private ComPtr<ID3D11ShaderResourceView> _ropePointSrv;
    private ComPtr<ID3D11Buffer> _ropeMetaBuf;
    private ComPtr<ID3D11ShaderResourceView> _ropeMetaSrv;
    private ComPtr<ID3D11Buffer> _spokeBuf;
    private ComPtr<ID3D11ShaderResourceView> _spokeSrv;
    private ComPtr<ID3D11Buffer> _nodeBuf;
    private ComPtr<ID3D11ShaderResourceView> _nodeSrv;
    private ComPtr<ID3D11Buffer> _moteBuf;
    private ComPtr<ID3D11UnorderedAccessView> _moteUav;
    private ComPtr<ID3D11ShaderResourceView> _moteSrv;

    private ComPtr<ID3D11BlendState> _additiveBlend;
    private ComPtr<ID3D11BlendState> _premulBlend;
    private ComPtr<ID3D11RasterizerState> _rasterNoCull;
    private ComPtr<ID3D11SamplerState> _linearClamp;

    private ComPtr<ID3D11Texture2D> _hdrTex;
    private ComPtr<ID3D11RenderTargetView> _hdrRtv;
    private ComPtr<ID3D11ShaderResourceView> _hdrSrv;
    private ComPtr<ID3D11Texture2D> _bloomTexA;
    private ComPtr<ID3D11RenderTargetView> _bloomRtvA;
    private ComPtr<ID3D11ShaderResourceView> _bloomSrvA;
    private ComPtr<ID3D11Texture2D> _bloomTexB;
    private ComPtr<ID3D11RenderTargetView> _bloomRtvB;
    private ComPtr<ID3D11ShaderResourceView> _bloomSrvB;
    private int _bloomW;
    private int _bloomH;

    public GpuSoapBubbleSketch() {
        _graph = PrimeFoamGraph.Build();
        _solver = new PrimeFoamSolver(_graph);

        _ropePointsCpu = new RopePointGpu[PrimeFoamSolver.MaxRopes * PrimeFoamSolver.PointsPerRope];
        _ropeMetaCpu = new RopeMetaGpu[PrimeFoamSolver.MaxRopes];
        _spokeSegsCpu = new SpokeSegGpu[_graph.SpokeVertices.Length + 8];
        _nodesCpu = new FoamNodeGpu[_graph.SpokeVertices.Length + PrimeFoamSolver.MaxJunctions + 8];

        // Start Live Genesis seeded through N = 15 so the opening frame already shows the first
        // glowing 3-cell around Origin (6 = 2*3, 10 = 2*5, 12 = 2^2*3, 14 = 2*7, 15 = 3*5)
        // and immediately continues growing live!
        _solver.Reset(FoamTopology.PlateauJunctions, targetMaxN: 540);
        FastForwardGenesisForCapture(3.2f);
    }

    internal int CurrentN => _solver.CurrentN;
    internal int ActiveRopeCount => _solver.ActiveRopeCount;
    internal int ActiveSpokeCount => _solver.ActiveSpokeCount;

    internal void FastForwardGenesisForCapture(float seconds) {
        const float step = 1f / 50f;
        int ticks = (int)MathF.Ceiling(seconds / step);
        float dome = ComputeDomeWeight();
        for (int i = 0; i < ticks; i++) {
            _solver.Step(step, _growthSpeed, _inflation, _chainRepulsion, dome, autoGrow: _formIndex == 0, audio: null);
        }
    }

    private FoamTopology CurrentTopology => _topologyIndex == 0
        ? FoamTopology.PlateauJunctions
        : FoamTopology.PairwiseRopes;

    private void SetFormIndex(int index) {
        _formIndex = Math.Clamp(index, 0, FormNames.Length - 1);
        ReconfigureMode();
    }

    private void SetTopologyIndex(int index) {
        _topologyIndex = Math.Clamp(index, 0, TopologyNames.Length - 1);
        ReconfigureMode();
    }

    private void ReconfigureMode() {
        FoamTopology topo = CurrentTopology;
        switch (_formIndex) {
            case 0: // Live Genesis (1 -> 540)
                _targetYaw = 0f;
                _targetPitch = 0f;
                _solver.Reset(topo, targetMaxN: 540);
                break;

            case 1: // Sparse Cells (N = 120)
                _targetYaw = 0f;
                _targetPitch = 0f;
                _solver.BuildSettled(topo, targetN: 120, _inflation, _chainRepulsion);
                break;

            case 2: // Rose Window (N = 360)
                _targetYaw = 0f;
                _targetPitch = 0f;
                _solver.BuildSettled(topo, targetN: 360, _inflation, _chainRepulsion);
                break;

            case 3: // Dense Lattice (N = 840)
                _targetYaw = 0f;
                _targetPitch = 0f;
                _solver.BuildSettled(topo, targetN: 840, _inflation, _chainRepulsion);
                break;

            case 4: // Vaulted Dome (3D)
                _targetYaw = 0.48f;
                _targetPitch = 0.98f;
                _camYaw = 0.48f;
                _camPitch = 0.98f;
                _solver.BuildSettled(topo, targetN: 360, _inflation, _chainRepulsion);
                for (int i = 0; i < 8; i++) {
                    _solver.Step(1f / 60f, _growthSpeed, _inflation, _chainRepulsion, domeWeight: 1.0f, autoGrow: false, audio: null);
                }
                break;
        }
    }

    private float ComputeDomeWeight() {
        if (_formIndex == 4) {
            return 1.0f;
        }
        float tilt = MathF.Sqrt(_camPitch * _camPitch + _camYaw * _camYaw * 0.25f);
        return Math.Clamp((tilt - 0.08f) / 0.55f, 0f, 1f);
    }

    public void Initialize(GpuContext ctx) {
        _device = ctx.Device;
        _context = ctx.Context;

        CompileShaders(ctx);
        CreateBuffers();
        CreatePipelineStates();
        CreateSizedResources(ctx);

        _audio.Synth.SetVolume(_soundVolume);
        _audio.Start();
    }

    private void CompileShaders(GpuContext ctx) {
        string src = SoapBubbleShaders.Source;
        byte[] mCs = ctx.Compile(src, "MoteSimCS", "cs_5_0", "SoapBubble");
        byte[] memVs = ctx.Compile(src, "MembraneVS", "vs_5_0", "SoapBubble");
        byte[] memPs = ctx.Compile(src, "MembranePS", "ps_5_0", "SoapBubble");
        byte[] rVs = ctx.Compile(src, "RopeVS", "vs_5_0", "SoapBubble");
        byte[] rPs = ctx.Compile(src, "RopePS", "ps_5_0", "SoapBubble");
        byte[] sVs = ctx.Compile(src, "SpokeVS", "vs_5_0", "SoapBubble");
        byte[] sPs = ctx.Compile(src, "SpokePS", "ps_5_0", "SoapBubble");
        byte[] nVs = ctx.Compile(src, "NodeVS", "vs_5_0", "SoapBubble");
        byte[] nPs = ctx.Compile(src, "NodePS", "ps_5_0", "SoapBubble");
        byte[] mvVs = ctx.Compile(src, "MoteVS", "vs_5_0", "SoapBubble");
        byte[] mvPs = ctx.Compile(src, "MotePS", "ps_5_0", "SoapBubble");
        byte[] fVs = ctx.Compile(src, "FullscreenVS", "vs_5_0", "SoapBubble");
        byte[] brPs = ctx.Compile(src, "BrightPS", "ps_5_0", "SoapBubble");
        byte[] bhPs = ctx.Compile(src, "BlurHPS", "ps_5_0", "SoapBubble");
        byte[] bvPs = ctx.Compile(src, "BlurVPS", "ps_5_0", "SoapBubble");
        byte[] tmPs = ctx.Compile(src, "TonemapPS", "ps_5_0", "SoapBubble");

        fixed (byte* p = mCs) SilkMarshal.ThrowHResult(_device.CreateComputeShader(p, (nuint)mCs.Length, (ID3D11ClassLinkage*)null, _moteCs.GetAddressOf()));
        fixed (byte* p = memVs) SilkMarshal.ThrowHResult(_device.CreateVertexShader(p, (nuint)memVs.Length, (ID3D11ClassLinkage*)null, _membraneVs.GetAddressOf()));
        fixed (byte* p = memPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)memPs.Length, (ID3D11ClassLinkage*)null, _membranePs.GetAddressOf()));
        fixed (byte* p = rVs) SilkMarshal.ThrowHResult(_device.CreateVertexShader(p, (nuint)rVs.Length, (ID3D11ClassLinkage*)null, _ropeVs.GetAddressOf()));
        fixed (byte* p = rPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)rPs.Length, (ID3D11ClassLinkage*)null, _ropePs.GetAddressOf()));
        fixed (byte* p = sVs) SilkMarshal.ThrowHResult(_device.CreateVertexShader(p, (nuint)sVs.Length, (ID3D11ClassLinkage*)null, _spokeVs.GetAddressOf()));
        fixed (byte* p = sPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)sPs.Length, (ID3D11ClassLinkage*)null, _spokePs.GetAddressOf()));
        fixed (byte* p = nVs) SilkMarshal.ThrowHResult(_device.CreateVertexShader(p, (nuint)nVs.Length, (ID3D11ClassLinkage*)null, _nodeVs.GetAddressOf()));
        fixed (byte* p = nPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)nPs.Length, (ID3D11ClassLinkage*)null, _nodePs.GetAddressOf()));
        fixed (byte* p = mvVs) SilkMarshal.ThrowHResult(_device.CreateVertexShader(p, (nuint)mvVs.Length, (ID3D11ClassLinkage*)null, _moteVs.GetAddressOf()));
        fixed (byte* p = mvPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)mvPs.Length, (ID3D11ClassLinkage*)null, _motePs.GetAddressOf()));
        fixed (byte* p = fVs) SilkMarshal.ThrowHResult(_device.CreateVertexShader(p, (nuint)fVs.Length, (ID3D11ClassLinkage*)null, _fullscreenVs.GetAddressOf()));
        fixed (byte* p = brPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)brPs.Length, (ID3D11ClassLinkage*)null, _brightPs.GetAddressOf()));
        fixed (byte* p = bhPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)bhPs.Length, (ID3D11ClassLinkage*)null, _blurHPs.GetAddressOf()));
        fixed (byte* p = bvPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)bvPs.Length, (ID3D11ClassLinkage*)null, _blurVPs.GetAddressOf()));
        fixed (byte* p = tmPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)tmPs.Length, (ID3D11ClassLinkage*)null, _tonemapPs.GetAddressOf()));
    }

    private void CreateBuffers() {
        BufferDesc cbDesc = new() {
            ByteWidth = (uint)((sizeof(SoapParams) + 15) & ~15),
            Usage = Usage.Dynamic,
            BindFlags = (uint)BindFlag.ConstantBuffer,
            CPUAccessFlags = (uint)CpuAccessFlag.Write,
        };
        SilkMarshal.ThrowHResult(_device.CreateBuffer(in cbDesc, (SubresourceData*)null, _cb.GetAddressOf()));

        CreateDynamicStructuredBuffer<RopePointGpu>(_ropePointsCpu.Length, out _ropePointBuf, out _ropePointSrv);
        CreateDynamicStructuredBuffer<RopeMetaGpu>(_ropeMetaCpu.Length, out _ropeMetaBuf, out _ropeMetaSrv);
        CreateDynamicStructuredBuffer<SpokeSegGpu>(_spokeSegsCpu.Length, out _spokeBuf, out _spokeSrv);
        CreateDynamicStructuredBuffer<FoamNodeGpu>(_nodesCpu.Length, out _nodeBuf, out _nodeSrv);

        // GPU-resident mote buffer (UAV + SRV)
        MoteGpu[] initMotes = new MoteGpu[MoteCount];
        uint rng = 0x51f15eed;
        for (int i = 0; i < MoteCount; i++) {
            rng ^= rng << 13;
            rng ^= rng >> 17;
            rng ^= rng << 5;
            float u = (rng & 0xffff) / 65536f;
            float s = ((rng >> 16) & 0x7fff) / 32768f;
            float dir = (i & 1) == 0 ? 1f : -1f;
            initMotes[i] = new MoteGpu {
                RopeIdx = (uint)(i % 64),
                U = u,
                Speed = dir * (0.08f + 0.16f * s),
                Seed = s,
            };
        }

        BufferDesc mDesc = new() {
            ByteWidth = (uint)(MoteCount * sizeof(MoteGpu)),
            Usage = Usage.Default,
            BindFlags = (uint)(BindFlag.ShaderResource | BindFlag.UnorderedAccess),
            MiscFlags = (uint)ResourceMiscFlag.BufferStructured,
            StructureByteStride = (uint)sizeof(MoteGpu),
        };
        fixed (MoteGpu* p = initMotes) {
            SubresourceData init = new() {
                PSysMem = p,
            };
            SilkMarshal.ThrowHResult(_device.CreateBuffer(in mDesc, in init, _moteBuf.GetAddressOf()));
        }

        ShaderResourceViewDesc srvDesc = new() {
            Format = Format.FormatUnknown,
            ViewDimension = D3DSrvDimension.D3DSrvDimensionBuffer,
            Anonymous = new ShaderResourceViewDescUnion {
                Buffer = new BufferSrv {
                    FirstElement = 0,
                    NumElements = MoteCount,
                },
            },
        };
        SilkMarshal.ThrowHResult(_device.CreateShaderResourceView((ID3D11Resource*)_moteBuf.Handle, in srvDesc, _moteSrv.GetAddressOf()));

        UnorderedAccessViewDesc uavDesc = new() {
            Format = Format.FormatUnknown,
            ViewDimension = UavDimension.Buffer,
            Anonymous = new UnorderedAccessViewDescUnion {
                Buffer = new BufferUav {
                    FirstElement = 0,
                    NumElements = MoteCount,
                },
            },
        };
        SilkMarshal.ThrowHResult(_device.CreateUnorderedAccessView((ID3D11Resource*)_moteBuf.Handle, in uavDesc, _moteUav.GetAddressOf()));
    }

    private void CreateDynamicStructuredBuffer<T>(
        int count,
        out ComPtr<ID3D11Buffer> buf,
        out ComPtr<ID3D11ShaderResourceView> srv) where T : unmanaged {
        buf = default;
        srv = default;

        BufferDesc desc = new() {
            ByteWidth = (uint)(count * sizeof(T)),
            Usage = Usage.Dynamic,
            BindFlags = (uint)BindFlag.ShaderResource,
            CPUAccessFlags = (uint)CpuAccessFlag.Write,
            MiscFlags = (uint)ResourceMiscFlag.BufferStructured,
            StructureByteStride = (uint)sizeof(T),
        };
        SilkMarshal.ThrowHResult(_device.CreateBuffer(in desc, (SubresourceData*)null, buf.GetAddressOf()));

        ShaderResourceViewDesc srvDesc = new() {
            Format = Format.FormatUnknown,
            ViewDimension = D3DSrvDimension.D3DSrvDimensionBuffer,
            Anonymous = new ShaderResourceViewDescUnion {
                Buffer = new BufferSrv {
                    FirstElement = 0,
                    NumElements = (uint)count,
                },
            },
        };
        SilkMarshal.ThrowHResult(_device.CreateShaderResourceView((ID3D11Resource*)buf.Handle, in srvDesc, srv.GetAddressOf()));
    }

    private void CreatePipelineStates() {
        BlendDesc bd = new() {
            AlphaToCoverageEnable = false,
            IndependentBlendEnable = false,
        };
        bd.RenderTarget[0] = new RenderTargetBlendDesc {
            BlendEnable = true,
            SrcBlend = Blend.One,
            DestBlend = Blend.One,
            BlendOp = BlendOp.Add,
            SrcBlendAlpha = Blend.One,
            DestBlendAlpha = Blend.One,
            BlendOpAlpha = BlendOp.Add,
            RenderTargetWriteMask = (byte)ColorWriteEnable.All,
        };
        SilkMarshal.ThrowHResult(_device.CreateBlendState(in bd, _additiveBlend.GetAddressOf()));

        BlendDesc pbd = new() {
            AlphaToCoverageEnable = false,
            IndependentBlendEnable = false,
        };
        pbd.RenderTarget[0] = new RenderTargetBlendDesc {
            BlendEnable = true,
            SrcBlend = Blend.One,
            DestBlend = Blend.InvSrcAlpha,
            BlendOp = BlendOp.Add,
            SrcBlendAlpha = Blend.One,
            DestBlendAlpha = Blend.InvSrcAlpha,
            BlendOpAlpha = BlendOp.Add,
            RenderTargetWriteMask = (byte)ColorWriteEnable.All,
        };
        SilkMarshal.ThrowHResult(_device.CreateBlendState(in pbd, _premulBlend.GetAddressOf()));

        RasterizerDesc rd = new() {
            FillMode = FillMode.Solid,
            CullMode = CullMode.None,
            DepthClipEnable = true,
        };
        SilkMarshal.ThrowHResult(_device.CreateRasterizerState(in rd, _rasterNoCull.GetAddressOf()));

        SamplerDesc sd = new() {
            Filter = Filter.MinMagMipLinear,
            AddressU = TextureAddressMode.Clamp,
            AddressV = TextureAddressMode.Clamp,
            AddressW = TextureAddressMode.Clamp,
            MaxLOD = float.MaxValue,
        };
        SilkMarshal.ThrowHResult(_device.CreateSamplerState(in sd, _linearClamp.GetAddressOf()));
    }

    private void CreateSizedResources(GpuContext ctx) {
        DisposeSizedResources();

        int w = Math.Max(1, ctx.Width);
        int h = Math.Max(1, ctx.Height);
        _lastWidth = w;
        _lastHeight = h;
        _bloomW = Math.Max(1, w / 2);
        _bloomH = Math.Max(1, h / 2);

        CreateRenderTexture(w, h, out _hdrTex, out _hdrRtv, out _hdrSrv);
        CreateRenderTexture(_bloomW, _bloomH, out _bloomTexA, out _bloomRtvA, out _bloomSrvA);
        CreateRenderTexture(_bloomW, _bloomH, out _bloomTexB, out _bloomRtvB, out _bloomSrvB);
    }

    private void CreateRenderTexture(
        int width,
        int height,
        out ComPtr<ID3D11Texture2D> tex,
        out ComPtr<ID3D11RenderTargetView> rtv,
        out ComPtr<ID3D11ShaderResourceView> srv) {
        tex = default;
        rtv = default;
        srv = default;

        Texture2DDesc td = new() {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.FormatR16G16B16A16Float,
            SampleDesc = new SampleDesc(1, 0),
            Usage = Usage.Default,
            BindFlags = (uint)(BindFlag.RenderTarget | BindFlag.ShaderResource),
        };
        SilkMarshal.ThrowHResult(_device.CreateTexture2D(in td, (SubresourceData*)null, tex.GetAddressOf()));
        SilkMarshal.ThrowHResult(_device.CreateRenderTargetView((ID3D11Resource*)tex.Handle, (RenderTargetViewDesc*)null, rtv.GetAddressOf()));
        SilkMarshal.ThrowHResult(_device.CreateShaderResourceView((ID3D11Resource*)tex.Handle, (ShaderResourceViewDesc*)null, srv.GetAddressOf()));
    }

    public void Resize(GpuContext ctx) {
        CreateSizedResources(ctx);
    }

    public void SetPaused(bool paused) {
        _paused = paused;
        _audio.Synth.SetPaused(paused);
    }

    public void Render(GpuContext ctx, FrameInfo frame) {
        float fdt = (float)Math.Clamp(frame.DeltaSeconds, 0.0005, 0.05);
        _elapsedTime = frame.TotalSeconds;
        if (!_paused) {
            if (!_pointerDown) {
                float ease = 1f - MathF.Exp(-fdt * 4.5f);
                if (_formIndex == 4) {
                    _targetYaw += fdt * 0.085f;
                }
                _camYaw += (_targetYaw - _camYaw) * ease;
                _camPitch += (_targetPitch - _camPitch) * ease;
            }

            float dome = ComputeDomeWeight();
            _solver.Step(
                fdt,
                _growthSpeed,
                _inflation,
                _chainRepulsion,
                dome,
                autoGrow: _formIndex == 0,
                audio: _audio.Synth);

            float energy = Math.Clamp(_solver.ActiveRopeCount / 360.0f, 0.15f, 1.0f);
            _audio.Synth.SetFoamEnergy(energy);
            _audio.Synth.NotifyFrameRendered();
        }

        _solver.PackGpuBuffers(
            _ropePointsCpu,
            _ropeMetaCpu,
            _spokeSegsCpu,
            out _activeSpokeSegs,
            _nodesCpu,
            out _activeNodes);

        int activeRopes = _solver.ActiveRopeCount;
        if (activeRopes > 0) {
            UploadDynamicBuffer(_ropePointBuf, _ropePointsCpu.AsSpan(0, activeRopes * PrimeFoamSolver.PointsPerRope));
            UploadDynamicBuffer(_ropeMetaBuf, _ropeMetaCpu.AsSpan(0, activeRopes));
        }
        if (_activeSpokeSegs > 0) {
            UploadDynamicBuffer(_spokeBuf, _spokeSegsCpu.AsSpan(0, _activeSpokeSegs));
        }
        if (_activeNodes > 0) {
            UploadDynamicBuffer(_nodeBuf, _nodesCpu.AsSpan(0, _activeNodes));
        }

        // Camera matrix: smooth perspective allowing both crisp overhead 2D foam & 3D vaulted dome orbit!
        int w = Math.Max(1, ctx.Width);
        int h = Math.Max(1, ctx.Height);
        float aspect = w / (float)h;
        float fovY = 0.62f;
        float viewR = _solver.SmoothedViewRadius / Math.Max(0.25f, _zoom);
        float camDist = viewR / MathF.Tan(fovY * 0.5f);

        float cosP = MathF.Cos(_camPitch);
        float sinP = MathF.Sin(_camPitch);
        float cosY = MathF.Cos(_camYaw);
        float sinY = MathF.Sin(_camYaw);

        // Pitch = 0 looks straight down +Z onto the XY plane; increasing pitch tilts toward the horizon!
        Vector3 eye = new Vector3(
            sinY * sinP * camDist,
            -cosY * sinP * camDist,
            cosP * camDist);
        float domeW = ComputeDomeWeight();
        Vector3 target = new Vector3(0f, 0f, domeW * 1.45f);
        Vector3 upGuess = new Vector3(sinY * cosP, cosY * cosP, sinP);
        if (upGuess.LengthSquared() < 1e-4f) {
            upGuess = Vector3.UnitY;
        } else {
            upGuess = Vector3.Normalize(upGuess);
        }

        Matrix4x4 view = Matrix4x4.CreateLookAt(eye, target, upGuess);
        Matrix4x4 proj = Matrix4x4.CreatePerspectiveFieldOfView(fovY, aspect, 0.25f, MathF.Max(250f, camDist * 4f));
        Matrix4x4 viewProj = view * proj;
        _lastViewProj = viewProj;

        Vector3 forward = Vector3.Normalize(target - eye);
        Vector3 camRight = Vector3.Normalize(Vector3.Cross(forward, upGuess));
        Vector3 camUp = Vector3.Cross(camRight, forward);

        SoapParams cbData = new() {
            ViewProj = viewProj,
            Resolution = new Vector2(w, h),
            Time = (float)_elapsedTime,
            Dt = _paused ? 0f : fdt,
            CamRight = camRight,
            ActiveRopes = (uint)activeRopes,
            CamUp = camUp,
            MoteCount = MoteCount,
            Palette = (uint)_paletteIndex,
            FilmLuminance = _filmLuminance,
            Exposure = 1.14f,
            BloomStrength = 0.36f,
            SanctuaryRadius = 1.45f,
            ShimmerSpeed = _paused ? 0f : 1.0f,
            CamDist = camDist,
            DomeWeight = domeW,
        };
        UploadConstantBuffer(in cbData);

        ID3D11Buffer* cbPtr = _cb.Handle;
        _context.CSSetConstantBuffers(0, 1, &cbPtr);
        _context.VSSetConstantBuffers(0, 1, &cbPtr);
        _context.PSSetConstantBuffers(0, 1, &cbPtr);

        // 1. Update drifting soap-film shimmer motes on GPU
        if (!_paused && activeRopes > 0) {
            ID3D11ShaderResourceView* nullSrv = null;
            _context.VSSetShaderResources(4, 1, &nullSrv);

            ID3D11UnorderedAccessView* uav = _moteUav.Handle;
            uint initCounts = 0;
            _context.CSSetShader(_moteCs.Handle, (ID3D11ClassInstance**)null, 0);
            _context.CSSetUnorderedAccessViews(0, 1, &uav, &initCounts);
            _context.Dispatch((MoteCount + ThreadGroupSize - 1) / ThreadGroupSize, 1, 1);

            ID3D11UnorderedAccessView* nullUav = null;
            _context.CSSetUnorderedAccessViews(0, 1, &nullUav, &initCounts);
        }

        // 2. Render HDR scene onto #000000
        float* black = stackalloc float[4] { 0f, 0f, 0f, 0f };
        _context.ClearRenderTargetView(_hdrRtv.Handle, black);

        ID3D11RenderTargetView* hdrRtv = _hdrRtv.Handle;
        _context.OMSetRenderTargets(1, &hdrRtv, (ID3D11DepthStencilView*)null);

        Viewport vp = new(0, 0, w, h, 0f, 1f);
        _context.RSSetViewports(1, in vp);
        _context.RSSetState(_rasterNoCull.Handle);

        float* blendFactor = stackalloc float[4] { 1f, 1f, 1f, 1f };
        _context.OMSetBlendState(_additiveBlend.Handle, blendFactor, 0xffffffff);
        _context.IASetPrimitiveTopology(D3DPrimitiveTopology.D3DPrimitiveTopologyTrianglelist);

        ID3D11ShaderResourceView** srvs = stackalloc ID3D11ShaderResourceView*[5] {
            _ropePointSrv.Handle,
            _ropeMetaSrv.Handle,
            _spokeSrv.Handle,
            _nodeSrv.Handle,
            _moteSrv.Handle,
        };
        _context.VSSetShaderResources(0, 5, srvs);

        // 2a. Translucent Fresnel thin-film soap lunettes (additive iridescence)
        if (activeRopes > 0) {
            _context.VSSetShader(_membraneVs.Handle, (ID3D11ClassInstance**)null, 0);
            _context.PSSetShader(_membranePs.Handle, (ID3D11ClassInstance**)null, 0);
            _context.Draw((uint)activeRopes * RopeSubdivs * 6u, 0);
        }

        // 2b. Crisp catenary soap-film rims
        if (activeRopes > 0) {
            _context.VSSetShader(_ropeVs.Handle, (ID3D11ClassInstance**)null, 0);
            _context.PSSetShader(_ropePs.Handle, (ID3D11ClassInstance**)null, 0);
            _context.Draw((uint)activeRopes * RopeSubdivs * 6u, 0);
        }

        // 2c. Drifting interference motes
        if (activeRopes > 0) {
            _context.VSSetShader(_moteVs.Handle, (ID3D11ClassInstance**)null, 0);
            _context.PSSetShader(_motePs.Handle, (ID3D11ClassInstance**)null, 0);
            _context.Draw(MoteCount * 6u, 0);
        }

        // 2d. Structural prime-power chains & ringed vertebrae (premultiplied-alpha velvet collar)
        _context.OMSetBlendState(_premulBlend.Handle, blendFactor, 0xffffffff);

        if (_activeSpokeSegs > 0) {
            _context.VSSetShader(_spokeVs.Handle, (ID3D11ClassInstance**)null, 0);
            _context.PSSetShader(_spokePs.Handle, (ID3D11ClassInstance**)null, 0);
            _context.Draw((uint)(_activeSpokeSegs * 6), 0);
        }

        if (_activeNodes > 0) {
            _context.VSSetShader(_nodeVs.Handle, (ID3D11ClassInstance**)null, 0);
            _context.PSSetShader(_nodePs.Handle, (ID3D11ClassInstance**)null, 0);
            _context.Draw((uint)(_activeNodes * 6), 0);
        }

        ID3D11ShaderResourceView** nullSrvs = stackalloc ID3D11ShaderResourceView*[5] {
            null,
            null,
            null,
            null,
            null,
        };
        _context.VSSetShaderResources(0, 5, nullSrvs);

        // 3. Bloom & Museum Tonemap Pass -> Backbuffer
        _context.OMSetBlendState((ID3D11BlendState*)null, blendFactor, 0xffffffff);
        ID3D11SamplerState* samp = _linearClamp.Handle;
        _context.PSSetSamplers(0, 1, &samp);
        _context.VSSetShader(_fullscreenVs.Handle, (ID3D11ClassInstance**)null, 0);

        Viewport bloomVp = new(0, 0, _bloomW, _bloomH, 0f, 1f);
        _context.RSSetViewports(1, in bloomVp);

        // Bright extract
        ID3D11RenderTargetView* bRtvA = _bloomRtvA.Handle;
        _context.OMSetRenderTargets(1, &bRtvA, (ID3D11DepthStencilView*)null);
        ID3D11ShaderResourceView* hdrSrv = _hdrSrv.Handle;
        _context.PSSetShaderResources(0, 1, &hdrSrv);
        _context.PSSetShader(_brightPs.Handle, (ID3D11ClassInstance**)null, 0);
        _context.Draw(3, 0);

        // Separable blur (2 passes for soft soap-film halo)
        ID3D11ShaderResourceView* nullPsSrv = null;
        for (int pass = 0; pass < 2; pass++) {
            _context.PSSetShaderResources(0, 1, &nullPsSrv);
            ID3D11RenderTargetView* bRtvB = _bloomRtvB.Handle;
            _context.OMSetRenderTargets(1, &bRtvB, (ID3D11DepthStencilView*)null);
            ID3D11ShaderResourceView* bSrvA = _bloomSrvA.Handle;
            _context.PSSetShaderResources(0, 1, &bSrvA);
            _context.PSSetShader(_blurHPs.Handle, (ID3D11ClassInstance**)null, 0);
            _context.Draw(3, 0);

            _context.PSSetShaderResources(0, 1, &nullPsSrv);
            _context.OMSetRenderTargets(1, &bRtvA, (ID3D11DepthStencilView*)null);
            ID3D11ShaderResourceView* bSrvB = _bloomSrvB.Handle;
            _context.PSSetShaderResources(0, 1, &bSrvB);
            _context.PSSetShader(_blurVPs.Handle, (ID3D11ClassInstance**)null, 0);
            _context.Draw(3, 0);
        }

        // Composite + tonemap onto swapchain backbuffer
        _context.PSSetShaderResources(0, 1, &nullPsSrv);
        ID3D11RenderTargetView* backRtv = ctx.BackbufferRtv.Handle;
        _context.OMSetRenderTargets(1, &backRtv, (ID3D11DepthStencilView*)null);
        _context.RSSetViewports(1, in vp);

        ID3D11ShaderResourceView** tmSrvs = stackalloc ID3D11ShaderResourceView*[2] {
            _hdrSrv.Handle,
            _bloomSrvA.Handle,
        };
        _context.PSSetShaderResources(0, 2, tmSrvs);
        _context.PSSetShader(_tonemapPs.Handle, (ID3D11ClassInstance**)null, 0);
        _context.Draw(3, 0);

        ID3D11ShaderResourceView** nullTm = stackalloc ID3D11ShaderResourceView*[2] {
            null,
            null,
        };
        _context.PSSetShaderResources(0, 2, nullTm);
    }

    private void UploadConstantBuffer(in SoapParams data) {
        MappedSubresource mapped = default;
        SilkMarshal.ThrowHResult(_context.Map((ID3D11Resource*)_cb.Handle, 0, Map.WriteDiscard, 0, ref mapped));
        *(SoapParams*)mapped.PData = data;
        _context.Unmap((ID3D11Resource*)_cb.Handle, 0);
    }

    private void UploadDynamicBuffer<T>(ComPtr<ID3D11Buffer> buf, ReadOnlySpan<T> data) where T : unmanaged {
        if (data.IsEmpty) {
            return;
        }
        MappedSubresource mapped = default;
        SilkMarshal.ThrowHResult(_context.Map((ID3D11Resource*)buf.Handle, 0, Map.WriteDiscard, 0, ref mapped));
        data.CopyTo(new Span<T>(mapped.PData, data.Length));
        _context.Unmap((ID3D11Resource*)buf.Handle, 0);
    }

    // =========================================================================
    // Pointer interaction: drag to tilt/orbit into 3D dome; click to pluck chord!
    // =========================================================================
    public void PointerDown(float x, float y, int width, int height) {
        _lastWidth = Math.Max(1, width);
        _lastHeight = Math.Max(1, height);
        _pointerDown = true;
        _pointerDragged = false;
        _downX = x;
        _downY = y;
        _lastX = x;
        _lastY = y;
    }

    public void PointerDrag(float x, float y, int width, int height) {
        _lastWidth = Math.Max(1, width);
        _lastHeight = Math.Max(1, height);
        if (!_pointerDown) {
            return;
        }
        float dx = x - _lastX;
        float dy = y - _lastY;
        _lastX = x;
        _lastY = y;

        float totalMove = MathF.Sqrt((x - _downX) * (x - _downX) + (y - _downY) * (y - _downY));
        if (totalMove > 5f) {
            _pointerDragged = true;
        }

        if (_pointerDragged) {
            _camYaw -= dx * 0.0065f;
            _camPitch = Math.Clamp(_camPitch + dy * 0.0065f, 0f, 1.32f);
            _targetYaw = _camYaw;
            _targetPitch = _camPitch;
        }
    }

    public void PointerUp() {
        bool wasClick = _pointerDown && !_pointerDragged;
        _pointerDown = false;

        if (wasClick && TryUnprojectToPlane(_lastX, _lastY, out Vector2 worldPt)) {
            _solver.TryPluckNearest(worldPt, _audio.Synth);
        }
    }

    private bool TryUnprojectToPlane(float screenX, float screenY, out Vector2 worldPt) {
        worldPt = Vector2.Zero;
        if (!Matrix4x4.Invert(_lastViewProj, out Matrix4x4 invVp)) {
            return false;
        }

        float ndcX = (screenX / Math.Max(1, _lastWidth)) * 2f - 1f;
        float ndcY = 1f - (screenY / Math.Max(1, _lastHeight)) * 2f;

        Vector4 nearH = Vector4.Transform(new Vector4(ndcX, ndcY, 0f, 1f), invVp);
        Vector4 farH = Vector4.Transform(new Vector4(ndcX, ndcY, 1f, 1f), invVp);
        if (MathF.Abs(nearH.W) < 1e-6f || MathF.Abs(farH.W) < 1e-6f) {
            return false;
        }

        Vector3 p0 = new Vector3(nearH.X, nearH.Y, nearH.Z) / nearH.W;
        Vector3 p1 = new Vector3(farH.X, farH.Y, farH.Z) / farH.W;
        Vector3 dir = p1 - p0;
        if (MathF.Abs(dir.Z) < 1e-5f) {
            return false;
        }

        float t = -p0.Z / dir.Z;
        if (t < 0f) {
            return false;
        }
        worldPt = new Vector2(p0.X + dir.X * t, p0.Y + dir.Y * t);
        return true;
    }

    private void DisposeSizedResources() {
        _hdrSrv.Dispose();
        _hdrSrv = default;
        _hdrRtv.Dispose();
        _hdrRtv = default;
        _hdrTex.Dispose();
        _hdrTex = default;
        _bloomSrvA.Dispose();
        _bloomSrvA = default;
        _bloomRtvA.Dispose();
        _bloomRtvA = default;
        _bloomTexA.Dispose();
        _bloomTexA = default;
        _bloomSrvB.Dispose();
        _bloomSrvB = default;
        _bloomRtvB.Dispose();
        _bloomRtvB = default;
        _bloomTexB.Dispose();
        _bloomTexB = default;
    }

    public void Dispose() {
        _audio.Dispose();
        DisposeSizedResources();

        _moteSrv.Dispose();
        _moteUav.Dispose();
        _moteBuf.Dispose();
        _nodeSrv.Dispose();
        _nodeBuf.Dispose();
        _spokeSrv.Dispose();
        _spokeBuf.Dispose();
        _ropeMetaSrv.Dispose();
        _ropeMetaBuf.Dispose();
        _ropePointSrv.Dispose();
        _ropePointBuf.Dispose();
        _cb.Dispose();

        _linearClamp.Dispose();
        _rasterNoCull.Dispose();
        _premulBlend.Dispose();
        _additiveBlend.Dispose();

        _tonemapPs.Dispose();
        _blurVPs.Dispose();
        _blurHPs.Dispose();
        _brightPs.Dispose();
        _fullscreenVs.Dispose();
        _motePs.Dispose();
        _moteVs.Dispose();
        _nodePs.Dispose();
        _nodeVs.Dispose();
        _spokePs.Dispose();
        _spokeVs.Dispose();
        _ropePs.Dispose();
        _ropeVs.Dispose();
        _membranePs.Dispose();
        _membraneVs.Dispose();
        _moteCs.Dispose();
    }
}
