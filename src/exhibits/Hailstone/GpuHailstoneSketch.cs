using System.Numerics;
using System.Runtime.InteropServices;
using Kallista.Canvas;
using Kallista.Gpu;
using Silk.NET.Core.Native;
using Silk.NET.Direct3D11;
using Silk.NET.DXGI;

/// <summary>
/// Hailstone — the Collatz conjecture explored across six isomorphic, continuously
/// tweening discrete embeddings (including live concentric electrostatic genesis from 1)
/// plus Chamberland's holomorphic complex Fatou sea, voiced in 3:2 Pythagorean fifths.
/// </summary>
public sealed unsafe class GpuHailstoneSketch : IGpuSketch, IConfigurableSketch, IPointerSketch {
    private const int ParticleCount = 327_680;
    private const int ThreadGroupSize = 256;
    private const int MaxHoloArcs = 28;
    private const int FormAuto = 0;
    private const int FormGenesis = 1;
    private const int FormHolomorphic = 9;

    private static readonly string[] FormNames = {
        "Auto Metamorphosis",
        "Electrostatic (Grow)",
        "Electrostatic (Full)",
        "Concentric Rings",
        "Watershed",
        "Cyclone",
        "Altitude",
        "Dyadic",
        "Plume",
        "Holomorphic",
    };

    private static readonly EmbeddingKind[] AutoCycleOrder = {
        EmbeddingKind.Concentric,
        EmbeddingKind.Electrostatic,
        EmbeddingKind.Watershed,
        EmbeddingKind.Cyclone,
        EmbeddingKind.Altitude,
        EmbeddingKind.Dyadic,
        EmbeddingKind.Plume,
    };

    private static readonly string[] VoyageNames = {
        "Auto Cycle",
        "n = 27 (111 steps)",
        "n = 703 (170 steps)",
        "n = 9,663 (184 steps)",
        "n = 26,623 (307 steps)",
        "n = 77,031 (350 steps)",
        "n = 837,799 (524 steps)",
    };

    private static readonly string[] PaletteNames = {
        "Cumulonimbus",
        "Abyssal Coral",
        "Nocturne Ink",
        "Prism Fifths",
    };

    public string Title => "Kallista · Hailstone";

    private int _formIndex;
    private int _voyageMode;
    private int _paletteIndex;
    private float _morphDurationSec = 22.0f;
    private float _flowSpeed = 1.00f;
    private float _canopyGlow = 1.05f;
    private float _zoom = 1.00f;
    private float _soundVolume = 0.55f;
    private readonly float _exposure = 1.14f;

    public IReadOnlyList<SketchOption> Options => new[] {
        new SketchOption {
            Name = "Form",
            Choices = FormNames,
            DefaultIndex = 0,
            OnSelected = SetFormIndex,
        },
        new SketchOption {
            Name = "Voyage",
            Choices = VoyageNames,
            DefaultIndex = 0,
            OnSelected = SetVoyageMode,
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
            Name = "Morph",
            Min = 2.0,
            Max = 45.0,
            Default = 22.0,
            Steps = 43,
            Format = "0s",
            OnChanged = v => _morphDurationSec = (float)v,
        },
        new SketchSlider {
            Name = "Flow",
            Min = 0.20,
            Max = 2.40,
            Default = 1.00,
            Format = "0.00",
            OnChanged = v => _flowSpeed = (float)v,
        },
        new SketchSlider {
            Name = "Canopy",
            Min = 0.25,
            Max = 2.20,
            Default = 1.05,
            Format = "0.00",
            OnChanged = v => _canopyGlow = (float)v,
        },
        new SketchSlider {
            Name = "Zoom",
            Min = 0.45,
            Max = 2.50,
            Default = 1.00,
            Format = "0.00",
            OnChanged = v => _zoom = (float)v,
        },
        new SketchSlider {
            Name = "Sound",
            Min = 0.00,
            Max = 1.00,
            Default = 0.55,
            Format = "0.00",
            OnChanged = v => {
                _soundVolume = (float)v;
                _audio.Synth.SetVolume(_soundVolume);
            },
        },
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct HailParams {
        public Matrix4x4 ViewProj;
        public Vector3 CamPos;
        public float Time;
        public Vector3 CamRight;
        public float Dt;
        public Vector3 CamUp;
        public uint NodeCount;
        public float MorphAlpha;
        public float FromIsCyclone;
        public float ToIsCyclone;
        public uint Palette;
        public Vector2 Resolution;
        public float FlowSpeed;
        public float CanopyGlow;
        public Vector3 CometPos;
        public float CometGlow;
        public Vector3 RootPos;
        public float RootPulse;
        public Vector2 HoloCenter;
        public float HoloScale;
        public float ConcentricGuideWeight;
        public float Exposure;
        public float BloomStrength;
        public uint ParticleCount;
        public float Aspect;
        public float DotProminence;
        public float RingNormScale;
        public float IsGenesis;
        public float PlanarRootMix;
        public float BranchDensityScale;
        public float SparkDensityScale;
        public float PadCb0;
        public float PadCb1;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GpuHailParticle {
        public uint NodeIdx;
        public float EdgeT;
        public float Speed;
        public float Energy;
        public float Seed;
        public Vector3 PrevPos;
    }

    private readonly CollatzGraph _graph;
    private readonly SpringMassGrower _grower;
    private readonly HailstoneAudio _audio = new();
    private readonly float[] _nodeGlowCpu;
    private readonly Vector4[] _posFromCpu;
    private readonly Vector4[] _posToCpu;
    private readonly Vector4[] _genesisPosCpu;
    private readonly Vector4[] _holoArcsCpu = new Vector4[MaxHoloArcs];
    private readonly Random _rng = new(1937);

    // Pairwise C2-quintic metamorphosis state
    private EmbeddingKind _fromKind = EmbeddingKind.Concentric;
    private EmbeddingKind _toKind = EmbeddingKind.Watershed;
    private int _autoCycleIdx;
    private float _morphProgress;
    private double _autoHoldTimer = 2.4;
    private bool _posBuffersDirty = true;

    // Camera orbit & pointer state
    private float _camYaw;
    private float _camPitch;
    private bool _pointerDown;
    private bool _pointerDragged;
    private float _downX;
    private float _downY;
    private float _lastX;
    private float _lastY;
    private double _manualOrbitCooldown;
    private Matrix4x4 _lastViewProj = Matrix4x4.Identity;

    // Holomorphic view pan state
    private Vector2 _holoPanOffset = Vector2.Zero;

    // Featured Hailstone spotlight state
    private int[] _activePath = Array.Empty<int>();
    private int _autoSeedCursor;
    private double _pathCursor;
    private int _lastAnnouncedStep = -1;
    private double _restTimer;
    private float _rootPulse;

    // Holomorphic small-integer hop state
    private readonly List<ulong> _holoOrbit = new(64);
    private int _holoSeedIdx;
    private double _holoStepCursor;
    private int _lastHoloAnnounced = -1;

    // D3D11 resources
    private ComPtr<ID3D11Device> _device;
    private ComPtr<ID3D11DeviceContext> _context;

    private ComPtr<ID3D11ComputeShader> _simCs;
    private ComPtr<ID3D11VertexShader> _branchVs;
    private ComPtr<ID3D11PixelShader> _branchPs;
    private ComPtr<ID3D11VertexShader> _sparkVs;
    private ComPtr<ID3D11PixelShader> _sparkPs;
    private ComPtr<ID3D11VertexShader> _nodeDotVs;
    private ComPtr<ID3D11VertexShader> _accentVs;
    private ComPtr<ID3D11PixelShader> _accentPs;
    private ComPtr<ID3D11VertexShader> _fullscreenVs;
    private ComPtr<ID3D11PixelShader> _holoPs;
    private ComPtr<ID3D11PixelShader> _brightPs;
    private ComPtr<ID3D11PixelShader> _blurHPs;
    private ComPtr<ID3D11PixelShader> _blurVPs;
    private ComPtr<ID3D11PixelShader> _tonemapPs;

    private ComPtr<ID3D11Buffer> _cb;
    private ComPtr<ID3D11Buffer> _nodeBuf;
    private ComPtr<ID3D11ShaderResourceView> _nodeSrv;
    private ComPtr<ID3D11Buffer> _posFromBuf;
    private ComPtr<ID3D11ShaderResourceView> _posFromSrv;
    private ComPtr<ID3D11Buffer> _posToBuf;
    private ComPtr<ID3D11ShaderResourceView> _posToSrv;
    private ComPtr<ID3D11Buffer> _glowBuf;
    private ComPtr<ID3D11ShaderResourceView> _glowSrv;
    private ComPtr<ID3D11Buffer> _particleBuf;
    private ComPtr<ID3D11UnorderedAccessView> _particleUav;
    private ComPtr<ID3D11ShaderResourceView> _particleSrv;
    private ComPtr<ID3D11Buffer> _holoArcBuf;
    private ComPtr<ID3D11ShaderResourceView> _holoArcSrv;

    private ComPtr<ID3D11BlendState> _additiveBlend;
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

    public GpuHailstoneSketch() {
        _graph = CollatzGraph.Build();
        _grower = new SpringMassGrower(_graph);

        int count = _graph.Nodes.Length;
        _nodeGlowCpu = new float[count];
        _posFromCpu = new Vector4[count];
        _posToCpu = new Vector4[count];
        _genesisPosCpu = new Vector4[count];

        // Begin Auto Metamorphosis poised on Concentric Rings so the very first slow transition
        // visibly unclamps the locked rings into the relaxed free-space Electrostatic nebula!
        Array.Copy(_graph.Embeddings[(int)EmbeddingKind.Concentric], _posFromCpu, count);
        Array.Copy(_graph.Embeddings[(int)EmbeddingKind.Concentric], _posToCpu, count);
        _fromKind = EmbeddingKind.Concentric;
        _toKind = EmbeddingKind.Concentric;
        _autoCycleIdx = 0;
        _morphProgress = 1.0f;
        _autoHoldTimer = 2.4;

        StartNextFeaturedVoyage(0);
        if (_activePath.Length > 40) {
            _pathCursor = 52.0;
            _lastAnnouncedStep = 52;
            for (int s = 0; s <= 52; s++) {
                _nodeGlowCpu[_activePath[s]] = 0.55f + 0.45f * (s / 52f);
            }
        }
        StartHoloVoyage(0);
    }

    public void SnapMorph() {
        _morphProgress = 1.0f;
        _fromKind = _toKind;
        Array.Copy(_posToCpu, _posFromCpu, _posToCpu.Length);
        Array.Clear(_nodeGlowCpu);
        _posBuffersDirty = true;

        if (IsPlanarKind(_toKind) || _formIndex == FormGenesis) {
            _camYaw = 0f;
            _camPitch = 0f;
        } else if (_toKind == EmbeddingKind.Cyclone) {
            _camYaw = 0.35f;
            _camPitch = 0.68f;
        } else if (_toKind == EmbeddingKind.Plume) {
            _camYaw = 0.08f;
            _camPitch = 0.14f;
        } else {
            _camYaw = 0.35f;
            _camPitch = 0.22f;
        }
    }

    internal void SetMorphMidpointForCapture(float progress, float yaw, float pitch) {
        _morphProgress = Math.Clamp(progress, 0f, 1f);
        _camYaw = yaw;
        _camPitch = pitch;
    }

    internal int GenesisAliveCount => _grower.AliveCount;

    internal void FastForwardGenesisForCapture(float totalSeconds) {
        const float step = 1f / 45f;
        int ticks = (int)MathF.Ceiling(totalSeconds / step);
        for (int i = 0; i < ticks; i++) {
            for (int g = 0; g < _nodeGlowCpu.Length; g++) {
                _nodeGlowCpu[g] *= 0.94f;
            }
            _grower.Step(step, 1.0f, _nodeGlowCpu, _audio.Synth, _genesisPosCpu, out _, out _);
        }
    }

    private static float QuinticEase(float u) {
        u = Math.Clamp(u, 0f, 1f);
        return u * u * u * (10f - 15f * u + 6f * u * u);
    }

    private static bool IsPlanarKind(EmbeddingKind kind) {
        return kind is EmbeddingKind.Concentric or EmbeddingKind.Electrostatic or EmbeddingKind.Altitude or EmbeddingKind.Dyadic;
    }

    private static float DotWeightForKind(EmbeddingKind kind) {
        return kind switch {
            EmbeddingKind.Concentric => 1.35f,
            EmbeddingKind.Electrostatic => 4.80f, // Starry jewel-like integer masses across the river-delta filaments!
            EmbeddingKind.Dyadic => 9.50f,
            EmbeddingKind.Altitude => 0.85f,
            _ => 0.22f,
        };
    }

    private static float BranchDensityForKind(EmbeddingKind kind) {
        return kind switch {
            EmbeddingKind.Concentric => 0.11f,
            EmbeddingKind.Electrostatic => 0.058f,
            EmbeddingKind.Dyadic => 0.0f,
            EmbeddingKind.Altitude => 0.10f,
            _ => 1.00f,
        };
    }

    private static float SparkDensityForKind(EmbeddingKind kind) {
        return kind switch {
            EmbeddingKind.Concentric => 0.14f,
            EmbeddingKind.Electrostatic => 0.05f,
            EmbeddingKind.Dyadic => 0.0f,
            EmbeddingKind.Altitude => 0.22f,
            _ => 1.00f,
        };
    }

    private static float GuideWeightForKind(EmbeddingKind kind) {
        return kind switch {
            EmbeddingKind.Concentric => 0.36f, // Only Concentric Rings displays hop-ring guides; Electrostatic is free-space!
            _ => 0.0f,
        };
    }

    private void BeginMorphTo(EmbeddingKind targetKind) {
        int count = _graph.Nodes.Length;
        float alpha = QuinticEase(_morphProgress);

        // Bake exact current in-flight positions into _posFromCpu so mid-morph switches never jump!
        for (int i = 0; i < count; i++) {
            _posFromCpu[i] = Vector4.Lerp(_posFromCpu[i], _posToCpu[i], alpha);
        }

        if (_morphProgress >= 0.5f) {
            _fromKind = _toKind;
        }
        _toKind = targetKind;
        Array.Copy(_graph.Embeddings[(int)targetKind], _posToCpu, count);
        _morphProgress = 0f;
        _posBuffersDirty = true;
    }

    private void SetFormIndex(int index) {
        int prevForm = _formIndex;
        _formIndex = Math.Clamp(index, 0, FormNames.Length - 1);

        if (_formIndex == FormGenesis) {
            Array.Clear(_genesisPosCpu);
            Array.Clear(_nodeGlowCpu);
            _grower.Reset();
            _fromKind = EmbeddingKind.Electrostatic;
            _toKind = EmbeddingKind.Electrostatic;
            _morphProgress = 0f;
            return;
        }

        // If transitioning out of Electrostatic (Grow), seed _posFromCpu from the live grown dots!
        if (prevForm == FormGenesis) {
            Array.Copy(_genesisPosCpu, _posFromCpu, _genesisPosCpu.Length);
            Array.Copy(_genesisPosCpu, _posToCpu, _genesisPosCpu.Length);
            _fromKind = EmbeddingKind.Electrostatic;
            _toKind = EmbeddingKind.Electrostatic;
            _morphProgress = 1f;
        }

        if (_formIndex == FormHolomorphic) {
            _holoPanOffset = Vector2.Zero;
            StartHoloVoyage(_holoSeedIdx);
            return;
        }

        if (_formIndex == FormAuto) {
            _autoHoldTimer = 0.4;
            return;
        }

        EmbeddingKind chosen = _formIndex switch {
            2 => EmbeddingKind.Electrostatic,
            3 => EmbeddingKind.Concentric,
            4 => EmbeddingKind.Watershed,
            5 => EmbeddingKind.Cyclone,
            6 => EmbeddingKind.Altitude,
            7 => EmbeddingKind.Dyadic,
            8 => EmbeddingKind.Plume,
            _ => EmbeddingKind.Watershed,
        };
        BeginMorphTo(chosen);
    }

    private void SetVoyageMode(int mode) {
        _voyageMode = Math.Clamp(mode, 0, VoyageNames.Length - 1);
        if (_voyageMode > 0 && _voyageMode - 1 < _graph.FeaturedSeeds.Count) {
            LaunchFeaturedPath(_graph.FeaturedSeeds[_voyageMode - 1].PathNodes);
        } else {
            StartNextFeaturedVoyage(_autoSeedCursor);
        }
    }

    private void StartNextFeaturedVoyage(int idx) {
        if (_graph.FeaturedSeeds.Count == 0) {
            return;
        }
        int safeIdx = ((idx % _graph.FeaturedSeeds.Count) + _graph.FeaturedSeeds.Count) % _graph.FeaturedSeeds.Count;
        _autoSeedCursor = safeIdx + 1;
        LaunchFeaturedPath(_graph.FeaturedSeeds[safeIdx].PathNodes);
    }

    private void LaunchFeaturedPath(int[] pathNodes) {
        _activePath = pathNodes;
        _pathCursor = 0.0;
        _lastAnnouncedStep = -1;
        _restTimer = 0.0;
    }

    private void StartHoloVoyage(int seedSlot) {
        // Showcase one clean pass around the fundamental attracting cycle 1 -> 4 -> 2 -> 1!
        _holoSeedIdx = seedSlot + 1;
        _holoOrbit.Clear();
        _holoOrbit.AddRange(new ulong[] { 1UL, 4UL, 2UL, 1UL });
        _holoStepCursor = 3.0;
        _lastHoloAnnounced = 3;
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
        string src = HailstoneShaders.Source;
        byte[] cs = ctx.Compile(src, "HailstoneSimCS", "cs_5_0", "Hailstone");
        byte[] bVs = ctx.Compile(src, "BranchVS", "vs_5_0", "Hailstone");
        byte[] bPs = ctx.Compile(src, "BranchPS", "ps_5_0", "Hailstone");
        byte[] sVs = ctx.Compile(src, "SparkVS", "vs_5_0", "Hailstone");
        byte[] sPs = ctx.Compile(src, "SparkPS", "ps_5_0", "Hailstone");
        byte[] ndVs = ctx.Compile(src, "NodeDotVS", "vs_5_0", "Hailstone");
        byte[] aVs = ctx.Compile(src, "AccentVS", "vs_5_0", "Hailstone");
        byte[] aPs = ctx.Compile(src, "AccentPS", "ps_5_0", "Hailstone");
        byte[] fVs = ctx.Compile(src, "FullscreenVS", "vs_5_0", "Hailstone");
        byte[] hPs = ctx.Compile(src, "ComplexCollatzPS", "ps_5_0", "Hailstone");
        byte[] brPs = ctx.Compile(src, "BrightPS", "ps_5_0", "Hailstone");
        byte[] bhPs = ctx.Compile(src, "BlurHPS", "ps_5_0", "Hailstone");
        byte[] bvPs = ctx.Compile(src, "BlurVPS", "ps_5_0", "Hailstone");
        byte[] tmPs = ctx.Compile(src, "TonemapPS", "ps_5_0", "Hailstone");

        fixed (byte* p = cs) SilkMarshal.ThrowHResult(_device.CreateComputeShader(p, (nuint)cs.Length, (ID3D11ClassLinkage*)null, _simCs.GetAddressOf()));
        fixed (byte* p = bVs) SilkMarshal.ThrowHResult(_device.CreateVertexShader(p, (nuint)bVs.Length, (ID3D11ClassLinkage*)null, _branchVs.GetAddressOf()));
        fixed (byte* p = bPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)bPs.Length, (ID3D11ClassLinkage*)null, _branchPs.GetAddressOf()));
        fixed (byte* p = sVs) SilkMarshal.ThrowHResult(_device.CreateVertexShader(p, (nuint)sVs.Length, (ID3D11ClassLinkage*)null, _sparkVs.GetAddressOf()));
        fixed (byte* p = sPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)sPs.Length, (ID3D11ClassLinkage*)null, _sparkPs.GetAddressOf()));
        fixed (byte* p = ndVs) SilkMarshal.ThrowHResult(_device.CreateVertexShader(p, (nuint)ndVs.Length, (ID3D11ClassLinkage*)null, _nodeDotVs.GetAddressOf()));
        fixed (byte* p = aVs) SilkMarshal.ThrowHResult(_device.CreateVertexShader(p, (nuint)aVs.Length, (ID3D11ClassLinkage*)null, _accentVs.GetAddressOf()));
        fixed (byte* p = aPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)aPs.Length, (ID3D11ClassLinkage*)null, _accentPs.GetAddressOf()));
        fixed (byte* p = fVs) SilkMarshal.ThrowHResult(_device.CreateVertexShader(p, (nuint)fVs.Length, (ID3D11ClassLinkage*)null, _fullscreenVs.GetAddressOf()));
        fixed (byte* p = hPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)hPs.Length, (ID3D11ClassLinkage*)null, _holoPs.GetAddressOf()));
        fixed (byte* p = brPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)brPs.Length, (ID3D11ClassLinkage*)null, _brightPs.GetAddressOf()));
        fixed (byte* p = bhPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)bhPs.Length, (ID3D11ClassLinkage*)null, _blurHPs.GetAddressOf()));
        fixed (byte* p = bvPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)bvPs.Length, (ID3D11ClassLinkage*)null, _blurVPs.GetAddressOf()));
        fixed (byte* p = tmPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)tmPs.Length, (ID3D11ClassLinkage*)null, _tonemapPs.GetAddressOf()));
    }

    private void CreateBuffers() {
        // 1. Constant buffer
        var cbDesc = new BufferDesc {
            ByteWidth = (uint)((sizeof(HailParams) + 15) & ~15),
            Usage = Usage.Dynamic,
            BindFlags = (uint)BindFlag.ConstantBuffer,
            CPUAccessFlags = (uint)CpuAccessFlag.Write,
        };
        SilkMarshal.ThrowHResult(_device.CreateBuffer(&cbDesc, (SubresourceData*)null, _cb.GetAddressOf()));

        // 2. Immutable Collatz tree nodes buffer
        int nodeCount = _graph.Nodes.Length;
        var nodeDesc = new BufferDesc {
            ByteWidth = (uint)(nodeCount * sizeof(GpuCollatzNode)),
            Usage = Usage.Immutable,
            BindFlags = (uint)BindFlag.ShaderResource,
            MiscFlags = (uint)ResourceMiscFlag.BufferStructured,
            StructureByteStride = (uint)sizeof(GpuCollatzNode),
        };
        fixed (GpuCollatzNode* pNodes = _graph.Nodes) {
            var init = new SubresourceData { PSysMem = pNodes };
            SilkMarshal.ThrowHResult(_device.CreateBuffer(&nodeDesc, &init, _nodeBuf.GetAddressOf()));
        }
        var nodeSrvDesc = new ShaderResourceViewDesc {
            Format = Format.FormatUnknown,
            ViewDimension = D3DSrvDimension.D3D11SrvDimensionBuffer,
        };
        nodeSrvDesc.Anonymous.Buffer = new BufferSrv { FirstElement = 0, NumElements = (uint)nodeCount };
        SilkMarshal.ThrowHResult(_device.CreateShaderResourceView((ID3D11Resource*)_nodeBuf.Handle, &nodeSrvDesc, _nodeSrv.GetAddressOf()));

        // 2b. Dynamic PosFrom and PosTo buffers (float4: x, y, z, visibility)
        var posDesc = new BufferDesc {
            ByteWidth = (uint)(nodeCount * sizeof(Vector4)),
            Usage = Usage.Dynamic,
            BindFlags = (uint)BindFlag.ShaderResource,
            CPUAccessFlags = (uint)CpuAccessFlag.Write,
            MiscFlags = (uint)ResourceMiscFlag.BufferStructured,
            StructureByteStride = (uint)sizeof(Vector4),
        };
        fixed (Vector4* pFrom = _posFromCpu) {
            var init = new SubresourceData { PSysMem = pFrom };
            SilkMarshal.ThrowHResult(_device.CreateBuffer(&posDesc, &init, _posFromBuf.GetAddressOf()));
        }
        fixed (Vector4* pTo = _posToCpu) {
            var init = new SubresourceData { PSysMem = pTo };
            SilkMarshal.ThrowHResult(_device.CreateBuffer(&posDesc, &init, _posToBuf.GetAddressOf()));
        }
        var posSrvDesc = new ShaderResourceViewDesc {
            Format = Format.FormatUnknown,
            ViewDimension = D3DSrvDimension.D3D11SrvDimensionBuffer,
        };
        posSrvDesc.Anonymous.Buffer = new BufferSrv { FirstElement = 0, NumElements = (uint)nodeCount };
        SilkMarshal.ThrowHResult(_device.CreateShaderResourceView((ID3D11Resource*)_posFromBuf.Handle, &posSrvDesc, _posFromSrv.GetAddressOf()));
        SilkMarshal.ThrowHResult(_device.CreateShaderResourceView((ID3D11Resource*)_posToBuf.Handle, &posSrvDesc, _posToSrv.GetAddressOf()));
        _posBuffersDirty = false;

        // 3. Dynamic per-node spotlight glow buffer
        var glowDesc = new BufferDesc {
            ByteWidth = (uint)(nodeCount * sizeof(float)),
            Usage = Usage.Dynamic,
            BindFlags = (uint)BindFlag.ShaderResource,
            CPUAccessFlags = (uint)CpuAccessFlag.Write,
            MiscFlags = (uint)ResourceMiscFlag.BufferStructured,
            StructureByteStride = sizeof(float),
        };
        fixed (float* pGlow = _nodeGlowCpu) {
            var init = new SubresourceData { PSysMem = pGlow };
            SilkMarshal.ThrowHResult(_device.CreateBuffer(&glowDesc, &init, _glowBuf.GetAddressOf()));
        }
        var glowSrvDesc = new ShaderResourceViewDesc {
            Format = Format.FormatUnknown,
            ViewDimension = D3DSrvDimension.D3D11SrvDimensionBuffer,
        };
        glowSrvDesc.Anonymous.Buffer = new BufferSrv { FirstElement = 0, NumElements = (uint)nodeCount };
        SilkMarshal.ThrowHResult(_device.CreateShaderResourceView((ID3D11Resource*)_glowBuf.Handle, &glowSrvDesc, _glowSrv.GetAddressOf()));

        // 4. 327,680 live GPU hailstones
        var initParticles = new GpuHailParticle[ParticleCount];
        int usableNodes = Math.Max(1, nodeCount - 1);
        for (int i = 0; i < ParticleCount; i++) {
            int nIdx = 1 + _rng.Next(usableNodes);
            bool isOdd = (_graph.Nodes[nIdx].Flags & 1u) != 0u;
            Vector4 p0 = _posFromCpu[nIdx];
            initParticles[i] = new GpuHailParticle {
                NodeIdx = (uint)nIdx,
                EdgeT = (float)_rng.NextDouble(),
                Speed = (float)_rng.NextDouble(),
                Energy = isOdd ? 0.85f : 0.18f,
                Seed = (float)_rng.NextDouble(),
                PrevPos = new Vector3(p0.X, p0.Y, p0.Z),
            };
        }
        var partDesc = new BufferDesc {
            ByteWidth = (uint)(ParticleCount * sizeof(GpuHailParticle)),
            Usage = Usage.Default,
            BindFlags = (uint)(BindFlag.ShaderResource | BindFlag.UnorderedAccess),
            MiscFlags = (uint)ResourceMiscFlag.BufferStructured,
            StructureByteStride = (uint)sizeof(GpuHailParticle),
        };
        fixed (GpuHailParticle* pPart = initParticles) {
            var init = new SubresourceData { PSysMem = pPart };
            SilkMarshal.ThrowHResult(_device.CreateBuffer(&partDesc, &init, _particleBuf.GetAddressOf()));
        }
        var pUavDesc = new UnorderedAccessViewDesc {
            Format = Format.FormatUnknown,
            ViewDimension = UavDimension.Buffer,
        };
        pUavDesc.Anonymous.Buffer = new BufferUav { FirstElement = 0, NumElements = ParticleCount };
        SilkMarshal.ThrowHResult(_device.CreateUnorderedAccessView((ID3D11Resource*)_particleBuf.Handle, &pUavDesc, _particleUav.GetAddressOf()));

        var pSrvDesc = new ShaderResourceViewDesc {
            Format = Format.FormatUnknown,
            ViewDimension = D3DSrvDimension.D3D11SrvDimensionBuffer,
        };
        pSrvDesc.Anonymous.Buffer = new BufferSrv { FirstElement = 0, NumElements = ParticleCount };
        SilkMarshal.ThrowHResult(_device.CreateShaderResourceView((ID3D11Resource*)_particleBuf.Handle, &pSrvDesc, _particleSrv.GetAddressOf()));

        // 5. Dynamic Holomorphic geodesic bridge buffer
        var arcDesc = new BufferDesc {
            ByteWidth = (uint)(MaxHoloArcs * sizeof(Vector4)),
            Usage = Usage.Dynamic,
            BindFlags = (uint)BindFlag.ShaderResource,
            CPUAccessFlags = (uint)CpuAccessFlag.Write,
            MiscFlags = (uint)ResourceMiscFlag.BufferStructured,
            StructureByteStride = (uint)sizeof(Vector4),
        };
        SilkMarshal.ThrowHResult(_device.CreateBuffer(&arcDesc, (SubresourceData*)null, _holoArcBuf.GetAddressOf()));
        var arcSrvDesc = new ShaderResourceViewDesc {
            Format = Format.FormatUnknown,
            ViewDimension = D3DSrvDimension.D3D11SrvDimensionBuffer,
        };
        arcSrvDesc.Anonymous.Buffer = new BufferSrv { FirstElement = 0, NumElements = MaxHoloArcs };
        SilkMarshal.ThrowHResult(_device.CreateShaderResourceView((ID3D11Resource*)_holoArcBuf.Handle, &arcSrvDesc, _holoArcSrv.GetAddressOf()));
    }

    private void CreatePipelineStates() {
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

        var rast = new RasterizerDesc {
            FillMode = FillMode.Solid,
            CullMode = CullMode.None,
            DepthClipEnable = 1,
        };
        SilkMarshal.ThrowHResult(_device.CreateRasterizerState(&rast, _rasterNoCull.GetAddressOf()));

        var samp = new SamplerDesc {
            Filter = Filter.MinMagMipLinear,
            AddressU = TextureAddressMode.Clamp,
            AddressV = TextureAddressMode.Clamp,
            AddressW = TextureAddressMode.Clamp,
            ComparisonFunc = ComparisonFunc.Never,
            MinLOD = 0,
            MaxLOD = float.MaxValue,
        };
        SilkMarshal.ThrowHResult(_device.CreateSamplerState(&samp, _linearClamp.GetAddressOf()));
    }

    public void Resize(GpuContext ctx) {
        CreateSizedResources(ctx);
    }

    private ComPtr<ID3D11Texture2D> CreateHdrTarget(
        int w,
        int h,
        out ComPtr<ID3D11RenderTargetView> rtv,
        out ComPtr<ID3D11ShaderResourceView> srv) {
        ComPtr<ID3D11Texture2D> tex = default;
        var desc = new Texture2DDesc {
            Width = (uint)Math.Max(1, w),
            Height = (uint)Math.Max(1, h),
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

    private void CreateSizedResources(GpuContext ctx) {
        DisposeSizedResources();

        int w = Math.Max(1, ctx.Width);
        int h = Math.Max(1, ctx.Height);
        _hdrTex = CreateHdrTarget(w, h, out _hdrRtv, out _hdrSrv);

        _bloomW = Math.Max(1, (w + 1) / 2);
        _bloomH = Math.Max(1, (h + 1) / 2);
        _bloomTexA = CreateHdrTarget(_bloomW, _bloomH, out _bloomRtvA, out _bloomSrvA);
        _bloomTexB = CreateHdrTarget(_bloomW, _bloomH, out _bloomRtvB, out _bloomSrvB);
    }

    private void DisposeSizedResources() {
        _hdrSrv.Dispose(); _hdrSrv = default;
        _hdrRtv.Dispose(); _hdrRtv = default;
        _hdrTex.Dispose(); _hdrTex = default;

        _bloomSrvA.Dispose(); _bloomSrvA = default;
        _bloomRtvA.Dispose(); _bloomRtvA = default;
        _bloomTexA.Dispose(); _bloomTexA = default;

        _bloomSrvB.Dispose(); _bloomSrvB = default;
        _bloomRtvB.Dispose(); _bloomRtvB = default;
        _bloomTexB.Dispose(); _bloomTexB = default;
    }

    public void PointerDown(float x, float y, int width, int height) {
        _pointerDown = true;
        _pointerDragged = false;
        _downX = x;
        _downY = y;
        _lastX = x;
        _lastY = y;
    }

    public void PointerDrag(float x, float y, int width, int height) {
        if (!_pointerDown) {
            return;
        }
        float dx = x - _lastX;
        float dy = y - _lastY;
        _lastX = x;
        _lastY = y;

        if (MathF.Abs(x - _downX) + MathF.Abs(y - _downY) > 5f) {
            _pointerDragged = true;
        }

        if (_formIndex == FormHolomorphic) {
            float scale = 3.8f / MathF.Max(0.25f, _zoom);
            float unitsPerPx = (scale * 2f) / Math.Max(1, height);
            _holoPanOffset.X -= dx * unitsPerPx;
            _holoPanOffset.Y += dy * unitsPerPx;
        } else {
            _camYaw -= dx * 0.0065f;
            _camPitch = Math.Clamp(_camPitch + dy * 0.0052f, -1.15f, 1.25f);
            _manualOrbitCooldown = 7.0;
        }
    }

    public void PointerUp() {
        if (_pointerDown && !_pointerDragged && _formIndex != FormHolomorphic && _formIndex != FormGenesis) {
            TryPickBranchAndLaunch(_downX, _downY);
        }
        _pointerDown = false;
    }

    private void TryPickBranchAndLaunch(float clickX, float clickY) {
        if (_hdrTex.Handle is null) {
            return;
        }
        Texture2DDesc desc = default;
        _hdrTex.GetDesc(ref desc);
        float w = Math.Max(1f, desc.Width);
        float h = Math.Max(1f, desc.Height);

        int bestIdx = -1;
        float bestDistSq = 28f * 28f;
        int count = _graph.Nodes.Length;
        float alpha = QuinticEase(_morphProgress);

        for (int i = 2; i < count; i += 3) {
            Vector3 wp = EvalCurrentPos(i, alpha);
            Vector4 clip = Vector4.Transform(new Vector4(wp, 1f), _lastViewProj);
            if (clip.W <= 0.05f) {
                continue;
            }
            float sx = (clip.X / clip.W * 0.5f + 0.5f) * w;
            float sy = (-clip.Y / clip.W * 0.5f + 0.5f) * h;
            float dx = sx - clickX;
            float dy = sy - clickY;
            float d2 = dx * dx + dy * dy;
            if (d2 < bestDistSq) {
                bestDistSq = d2;
                bestIdx = i;
            }
        }

        if (bestIdx > 0) {
            int[] pickedPath = _graph.BuildPathToRoot(bestIdx, out _);
            LaunchFeaturedPath(pickedPath);
        }
    }

    private Vector3 EvalCurrentPos(int idx, float alpha) {
        if (_formIndex == FormGenesis) {
            Vector4 gp = _genesisPosCpu[idx];
            return new Vector3(gp.X, gp.Y, gp.Z);
        }
        Vector4 v = Vector4.Lerp(_posFromCpu[idx], _posToCpu[idx], alpha);
        return new Vector3(v.X, v.Y, v.Z);
    }

    private static Vector3 EvalCylindricalArcCpu(Vector3 c0, Vector3 c2, bool isOdd, float t) {
        float r0 = MathF.Sqrt(c0.X * c0.X + c0.Z * c0.Z);
        float r2 = MathF.Sqrt(c2.X * c2.X + c2.Z * c2.Z);
        float y = c0.Y + (c2.Y - c0.Y) * t;
        if (r0 < 1e-4f && r2 < 1e-4f) {
            return new Vector3(0f, y, 0f);
        }
        float a0 = r0 >= 1e-4f ? MathF.Atan2(c0.Z, c0.X) : MathF.Atan2(c2.Z, c2.X);
        float a2 = r2 >= 1e-4f ? MathF.Atan2(c2.Z, c2.X) : a0;
        float dTheta = a2 - a0;
        while (dTheta > MathF.PI) dTheta -= MathF.Tau;
        while (dTheta < -MathF.PI) dTheta += MathF.Tau;
        if (r2 < 1e-4f && r0 >= 1e-4f) {
            dTheta = 0.85f * MathF.PI;
        } else if (isOdd && r0 >= 1e-4f && r2 >= 1e-4f && dTheta < 0f) {
            dTheta += MathF.Tau;
        }
        float tr = t * t * (3f - 2f * t);
        float r = r0 + (r2 - r0) * tr;
        float ang = a0 + dTheta * t;
        return new Vector3(r * MathF.Cos(ang), y, r * MathF.Sin(ang));
    }

    private Vector3 EvalEdgePointCpu(int u, float t, float alpha) {
        ref readonly GpuCollatzNode nu = ref _graph.Nodes[u];
        int p = (int)nu.ParentIdx;
        bool isOdd = (nu.Flags & 1u) != 0u;

        if (_formIndex == FormGenesis) {
            Vector4 g0 = _genesisPosCpu[u];
            Vector4 g2 = _genesisPosCpu[p];
            Vector4 g = Vector4.Lerp(g0, g2, t);
            return new Vector3(g.X, g.Y, g.Z);
        }

        Vector3 fU = new(_posFromCpu[u].X, _posFromCpu[u].Y, _posFromCpu[u].Z);
        Vector3 fP = new(_posFromCpu[p].X, _posFromCpu[p].Y, _posFromCpu[p].Z);
        Vector3 posA = _fromKind == EmbeddingKind.Cyclone
            ? EvalCylindricalArcCpu(fU, fP, isOdd, t)
            : Vector3.Lerp(fU, fP, t);

        Vector3 tU = new(_posToCpu[u].X, _posToCpu[u].Y, _posToCpu[u].Z);
        Vector3 tP = new(_posToCpu[p].X, _posToCpu[p].Y, _posToCpu[p].Z);
        Vector3 posB = _toKind == EmbeddingKind.Cyclone
            ? EvalCylindricalArcCpu(tU, tP, isOdd, t)
            : Vector3.Lerp(tU, tP, t);

        return Vector3.Lerp(posA, posB, alpha);
    }

    private void AdvanceSpotlightAndAudio(double dt, float morphAlpha, out Vector3 cometPos, out float cometGlow) {
        // Decay existing lightning glow across the canopy
        float decay = MathF.Exp(-(float)dt * (_formIndex == FormGenesis ? 1.85f : 0.72f));
        for (int i = 0; i < _nodeGlowCpu.Length; i++) {
            if (_nodeGlowCpu[i] > 0.0005f) {
                _nodeGlowCpu[i] *= decay;
            } else {
                _nodeGlowCpu[i] = 0f;
            }
        }

        _rootPulse = _rootPulse > 0f ? MathF.Min(1f, _rootPulse + (float)dt * 0.72f) : 0f;
        if (_rootPulse >= 1f) {
            _rootPulse = 0f;
        }

        if (_formIndex == FormHolomorphic) {
            cometPos = Vector3.Zero;
            cometGlow = 0f;
            AdvanceHolomorphicArcs(dt);
            return;
        }

        if (_formIndex == FormGenesis) {
            _grower.Step((float)dt, _flowSpeed, _nodeGlowCpu, _audio.Synth, _genesisPosCpu, out cometPos, out cometGlow);
            UploadGlowBuffer();
            UploadDynamicVector4Buffer(_posFromBuf, _genesisPosCpu);
            return;
        }

        if (_activePath.Length < 2) {
            cometPos = EvalCurrentPos(0, morphAlpha);
            cometGlow = 0f;
            return;
        }

        if (_restTimer > 0.0) {
            _restTimer -= dt;
            if (_restTimer <= 0.0) {
                if (_voyageMode == 0) {
                    StartNextFeaturedVoyage(_autoSeedCursor);
                } else {
                    LaunchFeaturedPath(_activePath);
                }
            }
            cometPos = EvalCurrentPos(0, morphAlpha);
            cometGlow = 0f;
            UploadGlowBuffer();
            return;
        }

        double stepsPerSec = Math.Clamp(9.5 + (_activePath.Length - 110) * 0.032, 8.5, 22.0) * _flowSpeed;
        _pathCursor += dt * stepsPerSec;

        int maxSeg = _activePath.Length - 1;
        int curStep = Math.Min(maxSeg, (int)_pathCursor);
        float segT = (float)Math.Clamp(_pathCursor - curStep, 0.0, 1.0);

        bool isDyadicTarget = _toKind == EmbeddingKind.Dyadic && morphAlpha > 0.4f;
        if (!isDyadicTarget) {
            int wakeLen = 64;
            int wakeStart = Math.Max(0, curStep - wakeLen);
            for (int s = wakeStart; s <= curStep; s++) {
                int nodeIdx = _activePath[s];
                float ageFrac = 1f - (curStep - s) / (float)(wakeLen + 1);
                _nodeGlowCpu[nodeIdx] = MathF.Max(_nodeGlowCpu[nodeIdx], 0.55f + 0.45f * ageFrac);
            }

            int lookAhead = Math.Min(maxSeg, curStep + 8);
            for (int s = curStep + 1; s <= lookAhead; s++) {
                int nodeIdx = _activePath[s];
                float aheadFrac = 1f - (s - curStep) / 9f;
                _nodeGlowCpu[nodeIdx] = MathF.Max(_nodeGlowCpu[nodeIdx], 0.22f * aheadFrac);
            }
        } else {
            // In Dyadic, highlight the active dots themselves with only a 3-hop chord whisper so petals stay pristine!
            int wakeStart = Math.Max(0, curStep - 3);
            for (int s = wakeStart; s <= curStep; s++) {
                int nodeIdx = _activePath[s];
                float ageFrac = 1f - (curStep - s) / 4f;
                _nodeGlowCpu[nodeIdx] = MathF.Max(_nodeGlowCpu[nodeIdx], 0.35f + 0.55f * ageFrac);
            }
        }

        while (_lastAnnouncedStep < curStep) {
            _lastAnnouncedStep++;
            int nodeIdx = _activePath[_lastAnnouncedStep];
            ulong val = _graph.Values[nodeIdx];
            bool wasOdd = _lastAnnouncedStep > 0 && (_graph.Values[_activePath[_lastAnnouncedStep - 1]] & 1UL) != 0UL;
            Vector3 wp = EvalCurrentPos(nodeIdx, morphAlpha);
            float pan = Math.Clamp(wp.X * 0.65f, -0.7f, 0.7f);

            if (stepsPerSec <= 13.0 || (_lastAnnouncedStep % 2 == 0) || val <= 16UL || wasOdd) {
                _audio.Synth.TriggerStep(val, wasOdd, pan);
            }
        }

        if (curStep >= maxSeg) {
            _rootPulse = 0.002f;
            _restTimer = 2.4;
            cometPos = EvalCurrentPos(0, morphAlpha);
            cometGlow = 0.35f;
        } else {
            cometPos = EvalEdgePointCpu(_activePath[curStep], segT, morphAlpha);
            cometGlow = 1.0f;
        }

        UploadGlowBuffer();
    }

    private void UploadGlowBuffer() {
        MappedSubresource mapped = default;
        if (HResult.IndicatesSuccess(_context.Map((ID3D11Resource*)_glowBuf.Handle, 0, Map.WriteDiscard, 0, ref mapped))) {
            fixed (float* src = _nodeGlowCpu) {
                Buffer.MemoryCopy(src, (void*)mapped.PData, _nodeGlowCpu.Length * sizeof(float), _nodeGlowCpu.Length * sizeof(float));
            }
            _context.Unmap((ID3D11Resource*)_glowBuf.Handle, 0);
        }
    }

    private void UploadDynamicVector4Buffer(ComPtr<ID3D11Buffer> buf, Vector4[] data) {
        MappedSubresource mapped = default;
        if (HResult.IndicatesSuccess(_context.Map((ID3D11Resource*)buf.Handle, 0, Map.WriteDiscard, 0, ref mapped))) {
            fixed (Vector4* src = data) {
                int bytes = data.Length * sizeof(Vector4);
                Buffer.MemoryCopy(src, (void*)mapped.PData, bytes, bytes);
            }
            _context.Unmap((ID3D11Resource*)buf.Handle, 0);
        }
    }

    private void AdvanceHolomorphicArcs(double dt) {
        Array.Clear(_holoArcsCpu);
        if (_holoOrbit.Count < 2) {
            StartHoloVoyage(_holoSeedIdx);
            return;
        }

        _holoStepCursor += dt * 4.2 * _flowSpeed;
        int totalSegs = _holoOrbit.Count - 1;
        int head = (int)_holoStepCursor;

        if (head >= totalSegs + 8) {
            StartHoloVoyage(_holoSeedIdx);
            return;
        }

        int clampedHead = Math.Min(totalSegs, head);
        while (_lastHoloAnnounced < clampedHead) {
            _lastHoloAnnounced++;
            ulong val = _holoOrbit[_lastHoloAnnounced];
            bool wasOdd = _lastHoloAnnounced > 0 && (_holoOrbit[_lastHoloAnnounced - 1] & 1UL) != 0UL;
            float pan = Math.Clamp(((float)val - 6f) * 0.08f, -0.65f, 0.65f);
            _audio.Synth.TriggerStep(val, wasOdd, pan);
        }

        int slot = 0;
        int firstSeg = Math.Max(0, clampedHead - (MaxHoloArcs - 1));
        for (int s = firstSeg; s < Math.Min(totalSegs, head + 1) && slot < MaxHoloArcs; s++) {
            ulong a = _holoOrbit[s];
            ulong b = _holoOrbit[s + 1];
            // Keep bridges focused on the visible [1 .. 5] heart when at default zoom
            if (a > 5UL || b > 5UL) {
                continue;
            }
            bool isOdd = (a & 1UL) != 0UL;
            float age = (float)(_holoStepCursor - s);
            float fade = Math.Clamp(1.15f - age * 0.085f, 0.08f, 1.0f);
            if (age < 1f) {
                fade = Math.Clamp(age, 0.15f, 1.0f) * 1.25f;
            }
            _holoArcsCpu[slot++] = new Vector4(a, b, isOdd ? 1f : 0f, fade);
        }

        MappedSubresource mapped = default;
        if (HResult.IndicatesSuccess(_context.Map((ID3D11Resource*)_holoArcBuf.Handle, 0, Map.WriteDiscard, 0, ref mapped))) {
            fixed (Vector4* src = _holoArcsCpu) {
                Buffer.MemoryCopy(src, (void*)mapped.PData, MaxHoloArcs * sizeof(Vector4), MaxHoloArcs * sizeof(Vector4));
            }
            _context.Unmap((ID3D11Resource*)_holoArcBuf.Handle, 0);
        }
    }

    public void Render(GpuContext ctx, FrameInfo frame) {
        float dt = (float)Math.Clamp(frame.DeltaSeconds, 0.0005, 0.05);
        float time = (float)frame.TotalSeconds;

        // 1. Advance slow, contemplative C2-quintic metamorphosis!
        float morphAlpha;
        if (_formIndex == FormGenesis) {
            morphAlpha = 0f;
        } else {
            if (_morphProgress < 1f) {
                float dur = MathF.Max(1.5f, _morphDurationSec);
                _morphProgress = MathF.Min(1f, _morphProgress + dt / dur);
                if (_morphProgress >= 1f && _formIndex == FormAuto) {
                    // Spend ~80% of gallery time inside slow, meaningful transitions and ~20% poised on arrival!
                    _autoHoldTimer = Math.Clamp(_morphDurationSec * 0.24, 2.5, 6.5);
                }
            } else if (_formIndex == FormAuto) {
                _autoHoldTimer -= dt;
                if (_autoHoldTimer <= 0.0) {
                    _autoCycleIdx = (_autoCycleIdx + 1) % AutoCycleOrder.Length;
                    BeginMorphTo(AutoCycleOrder[_autoCycleIdx]);
                }
            }
            morphAlpha = QuinticEase(_morphProgress);

            if (_posBuffersDirty) {
                UploadDynamicVector4Buffer(_posFromBuf, _posFromCpu);
                UploadDynamicVector4Buffer(_posToBuf, _posToCpu);
                _posBuffersDirty = false;
            }
        }

        float fromPlanar = IsPlanarKind(_fromKind) ? 1f : 0f;
        float toPlanar = IsPlanarKind(_toKind) ? 1f : 0f;
        float planarMix = _formIndex == FormGenesis ? 1f : (fromPlanar + (toPlanar - fromPlanar) * morphAlpha);

        // 2. Smoothly glide camera between face-on 2-D orientation (for Concentric/Altitude/Dyadic) and 3-D orbit!
        if (!_pointerDown && _formIndex != FormHolomorphic) {
            if (_manualOrbitCooldown > 0) {
                _manualOrbitCooldown -= dt;
            } else {
                float orbitWeight = 1f - planarMix;
                _camYaw += dt * 0.085f * orbitWeight;

                if (planarMix > 0.02f) {
                    // Gently ease yaw toward nearest face-on multiple of 2*pi so 2-D disks present squarely!
                    float nearestFrontYaw = _camYaw - ConcentricGrower.WrapSigned(_camYaw);
                    float yawPull = 1f - MathF.Exp(-dt * (0.45f + 2.4f * planarMix));
                    _camYaw += (nearestFrontYaw - _camYaw) * yawPull * planarMix;
                }

                float pitchFrom = _fromKind == EmbeddingKind.Cyclone ? 0.68f : (_fromKind == EmbeddingKind.Plume ? 0.14f : (IsPlanarKind(_fromKind) ? 0f : 0.22f));
                float pitchTo = _toKind == EmbeddingKind.Cyclone ? 0.68f : (_toKind == EmbeddingKind.Plume ? 0.14f : (IsPlanarKind(_toKind) ? 0f : 0.22f));
                float targetPitch = _formIndex == FormGenesis
                    ? 0f
                    : (pitchFrom + (pitchTo - pitchFrom) * morphAlpha + 0.035f * orbitWeight * MathF.Sin(time * 0.17f));
                _camPitch += (targetPitch - _camPitch) * (1f - MathF.Exp(-dt * 1.8f));
            }
        }

        AdvanceSpotlightAndAudio(dt, morphAlpha, out Vector3 cometPos, out float cometGlow);
        _audio.Synth.SetStormEnergy(Math.Clamp(_flowSpeed * 0.45f, 0f, 1f));

        int w = Math.Max(1, ctx.Width);
        int h = Math.Max(1, ctx.Height);
        float aspect = (float)w / h;

        float aspectFit = MathF.Max(1.0f, 1.52f / MathF.Max(0.75f, aspect));
        float baseDist = _formIndex == FormGenesis ? 2.68f : (3.18f - 0.36f * planarMix);
        float camDist = (baseDist / MathF.Max(0.35f, _zoom)) * aspectFit;
        Vector3 target = new(0f, -0.02f * (1f - planarMix), 0f);

        float cp = MathF.Cos(_camPitch);
        float sp = MathF.Sin(_camPitch);
        float cy = MathF.Cos(_camYaw);
        float sy = MathF.Sin(_camYaw);
        Vector3 camPos = target + new Vector3(cp * sy, sp, cp * cy) * camDist;

        Matrix4x4 view = Matrix4x4.CreateLookAt(camPos, target, Vector3.UnitY);
        Matrix4x4 proj = Matrix4x4.CreatePerspectiveFieldOfView(40f * MathF.PI / 180f, aspect, 0.08f, 32f);
        Matrix4x4 viewProj = view * proj;
        _lastViewProj = viewProj;

        Vector3 forward = Vector3.Normalize(target - camPos);
        Vector3 camRight = Vector3.Normalize(Vector3.Cross(forward, Vector3.UnitY));
        Vector3 camUp = Vector3.Normalize(Vector3.Cross(camRight, forward));

        Vector2 holoDefault = new(2.62f + 0.14f * MathF.Sin(time * 0.08f), -0.02f + 0.02f * MathF.Cos(time * 0.11f));
        Vector2 holoCenter = holoDefault + _holoPanOffset;
        float holoScale = (1.52f / MathF.Max(0.20f, _zoom)) * MathF.Max(1.0f, 1.55f / MathF.Max(0.8f, aspect));

        float dotProm = _formIndex == FormGenesis
            ? 1.55f
            : (DotWeightForKind(_fromKind) + (DotWeightForKind(_toKind) - DotWeightForKind(_fromKind)) * morphAlpha);
        float gFrom = GuideWeightForKind(_fromKind);
        float gTo = GuideWeightForKind(_toKind);
        float rawGuide = _formIndex == FormGenesis
            ? 0.0f
            : MathF.Pow(MathF.Max(0f, gFrom + (gTo - gFrom) * morphAlpha) / 0.36f, 2.2f) * 0.36f;
        float guideWeight = rawGuide * MathF.Pow(planarMix, 6.0f);
        float branchScale = _formIndex == FormGenesis
            ? 0.54f
            : (BranchDensityForKind(_fromKind) + (BranchDensityForKind(_toKind) - BranchDensityForKind(_fromKind)) * morphAlpha);
        float sparkScale = _formIndex == FormGenesis
            ? 0.08f
            : (SparkDensityForKind(_fromKind) + (SparkDensityForKind(_toKind) - SparkDensityForKind(_fromKind)) * morphAlpha);
        float ringScale = _graph.MaxStoppingTime;

        var cbData = new HailParams {
            ViewProj = viewProj,
            CamPos = camPos,
            Time = time,
            CamRight = camRight,
            Dt = dt,
            CamUp = camUp,
            NodeCount = (uint)_graph.Nodes.Length,
            MorphAlpha = morphAlpha,
            FromIsCyclone = (_formIndex != FormGenesis && _fromKind == EmbeddingKind.Cyclone) ? 1f : 0f,
            ToIsCyclone = (_formIndex != FormGenesis && _toKind == EmbeddingKind.Cyclone) ? 1f : 0f,
            Palette = (uint)_paletteIndex,
            Resolution = new Vector2(w, h),
            FlowSpeed = _flowSpeed,
            CanopyGlow = _canopyGlow,
            CometPos = cometPos,
            CometGlow = cometGlow,
            RootPos = EvalCurrentPos(0, morphAlpha),
            RootPulse = _rootPulse,
            HoloCenter = holoCenter,
            HoloScale = holoScale,
            ConcentricGuideWeight = guideWeight,
            Exposure = _exposure,
            BloomStrength = _formIndex == FormHolomorphic ? 0.18f : 0.22f,
            ParticleCount = ParticleCount,
            Aspect = aspect,
            DotProminence = dotProm,
            RingNormScale = ringScale,
            IsGenesis = _formIndex == FormGenesis ? 1f : 0f,
            PlanarRootMix = planarMix,
            BranchDensityScale = branchScale,
            SparkDensityScale = sparkScale,
            PadCb0 = 0f,
            PadCb1 = 0f,
        };

        MappedSubresource cbMap = default;
        SilkMarshal.ThrowHResult(_context.Map((ID3D11Resource*)_cb.Handle, 0, Map.WriteDiscard, 0, ref cbMap));
        *(HailParams*)cbMap.PData = cbData;
        _context.Unmap((ID3D11Resource*)_cb.Handle, 0);

        ID3D11Buffer* pCb = _cb.Handle;
        _context.CSSetConstantBuffers(0, 1, &pCb);
        _context.VSSetConstantBuffers(0, 1, &pCb);
        _context.PSSetConstantBuffers(0, 1, &pCb);

        float* black = stackalloc float[4] { 0f, 0f, 0f, 1f };
        _context.ClearRenderTargetView(_hdrRtv.Handle, black);

        var fullVp = new Viewport(0, 0, w, h, 0, 1);
        _context.RSSetViewports(1, &fullVp);
        _context.RSSetState(_rasterNoCull.Handle);

        ID3D11SamplerState* pSamp = _linearClamp.Handle;
        _context.PSSetSamplers(0, 1, &pSamp);

        if (_formIndex == FormHolomorphic) {
            _context.OMSetBlendState((ID3D11BlendState*)null, (float*)null, 0xFFFFFFFFu);
            ID3D11RenderTargetView* pHdr = _hdrRtv.Handle;
            _context.OMSetRenderTargets(1, &pHdr, (ID3D11DepthStencilView*)null);

            ID3D11ShaderResourceView* pArcSrv = _holoArcSrv.Handle;
            _context.PSSetShaderResources(3, 1, &pArcSrv);

            _context.IASetPrimitiveTopology(D3DPrimitiveTopology.D3D11PrimitiveTopologyTrianglelist);
            _context.VSSetShader(_fullscreenVs.Handle, (ID3D11ClassInstance**)null, 0);
            _context.PSSetShader(_holoPs.Handle, (ID3D11ClassInstance**)null, 0);
            _context.Draw(3, 0);

            ID3D11ShaderResourceView* nullSrv = null;
            _context.PSSetShaderResources(3, 1, &nullSrv);
        } else {
            // 1. Ensure VS SRV slot 2 is unbound before CS UAV simulation
            ID3D11ShaderResourceView* nullSrv = null;
            _context.VSSetShaderResources(2, 1, &nullSrv);

            ID3D11ShaderResourceView* pFromSrv = _posFromSrv.Handle;
            ID3D11ShaderResourceView* pToSrv = (_formIndex == FormGenesis ? _posFromSrv : _posToSrv).Handle;

            ID3D11ShaderResourceView** csSrvs = stackalloc ID3D11ShaderResourceView*[6] {
                _nodeSrv.Handle,
                null,
                null,
                null,
                pFromSrv,
                pToSrv,
            };
            _context.CSSetShaderResources(0, 6, csSrvs);

            ID3D11UnorderedAccessView* pUav = _particleUav.Handle;
            _context.CSSetUnorderedAccessViews(0, 1, &pUav, (uint*)null);
            _context.CSSetShader(_simCs.Handle, (ID3D11ClassInstance**)null, 0);
            _context.Dispatch((ParticleCount + ThreadGroupSize - 1) / ThreadGroupSize, 1, 1);

            ID3D11UnorderedAccessView* nullUav = null;
            _context.CSSetUnorderedAccessViews(0, 1, &nullUav, (uint*)null);

            // 2. Render HDR additive branches + live hailstones + discrete node dots + concentric rings & comet star
            float* blendFactor = stackalloc float[4] { 1f, 1f, 1f, 1f };
            _context.OMSetBlendState(_additiveBlend.Handle, blendFactor, 0xFFFFFFFFu);
            ID3D11RenderTargetView* pHdr = _hdrRtv.Handle;
            _context.OMSetRenderTargets(1, &pHdr, (ID3D11DepthStencilView*)null);
            _context.IASetPrimitiveTopology(D3DPrimitiveTopology.D3D11PrimitiveTopologyTrianglelist);

            ID3D11ShaderResourceView** vsSrvs = stackalloc ID3D11ShaderResourceView*[6] {
                _nodeSrv.Handle,
                _glowSrv.Handle,
                _particleSrv.Handle,
                null,
                pFromSrv,
                pToSrv,
            };
            _context.VSSetShaderResources(0, 6, vsSrvs);

            // 2a. Concentric hop-ring guides, root-1 ring, arrival pulse & featured comet head (9 items = 54 verts)
            _context.VSSetShader(_accentVs.Handle, (ID3D11ClassInstance**)null, 0);
            _context.PSSetShader(_accentPs.Handle, (ID3D11ClassInstance**)null, 0);
            _context.Draw(54u, 0);

            // 2b. Anti-aliased cubic/helical drainage branches (20 sub-segments = 120 verts per edge)
            uint branchVerts = (uint)(Math.Max(0, _graph.Nodes.Length - 1) * 120);
            _context.VSSetShader(_branchVs.Handle, (ID3D11ClassInstance**)null, 0);
            _context.PSSetShader(_branchPs.Handle, (ID3D11ClassInstance**)null, 0);
            _context.Draw(branchVerts, 0);

            // 2c. Discrete integer node dots (jewel-clear on concentric hop-rings & Genesis!)
            uint dotVerts = (uint)(_graph.Nodes.Length * 6);
            _context.VSSetShader(_nodeDotVs.Handle, (ID3D11ClassInstance**)null, 0);
            _context.PSSetShader(_sparkPs.Handle, (ID3D11ClassInstance**)null, 0);
            _context.Draw(dotVerts, 0);

            // 2d. 327,680 velocity-stretched live hailstones
            _context.VSSetShader(_sparkVs.Handle, (ID3D11ClassInstance**)null, 0);
            _context.PSSetShader(_sparkPs.Handle, (ID3D11ClassInstance**)null, 0);
            _context.Draw(ParticleCount * 6u, 0);

            ID3D11ShaderResourceView** clearVs = stackalloc ID3D11ShaderResourceView*[6] { null, null, null, null, null, null };
            _context.VSSetShaderResources(0, 6, clearVs);
            _context.CSSetShaderResources(0, 6, clearVs);
        }

        // 3. Half-resolution BrightPass + separable Gaussian Bloom + ACES Tonemap to swapchain backbuffer
        _context.OMSetBlendState((ID3D11BlendState*)null, (float*)null, 0xFFFFFFFFu);
        _context.IASetPrimitiveTopology(D3DPrimitiveTopology.D3D11PrimitiveTopologyTrianglelist);
        _context.VSSetShader(_fullscreenVs.Handle, (ID3D11ClassInstance**)null, 0);

        var bloomVp = new Viewport(0, 0, _bloomW, _bloomH, 0, 1);
        _context.RSSetViewports(1, &bloomVp);

        // Bright pass: HdrSrv -> BloomRtvA
        ID3D11RenderTargetView* pBloomA = _bloomRtvA.Handle;
        _context.OMSetRenderTargets(1, &pBloomA, (ID3D11DepthStencilView*)null);
        ID3D11ShaderResourceView* pHdrSrv = _hdrSrv.Handle;
        _context.PSSetShaderResources(0, 1, &pHdrSrv);
        _context.PSSetShader(_brightPs.Handle, (ID3D11ClassInstance**)null, 0);
        _context.Draw(3, 0);

        // Blur H: BloomSrvA -> BloomRtvB
        ID3D11ShaderResourceView* nullPsSrv = null;
        _context.PSSetShaderResources(0, 1, &nullPsSrv);
        ID3D11RenderTargetView* pBloomB = _bloomRtvB.Handle;
        _context.OMSetRenderTargets(1, &pBloomB, (ID3D11DepthStencilView*)null);
        ID3D11ShaderResourceView* pBloomASrv = _bloomSrvA.Handle;
        _context.PSSetShaderResources(0, 1, &pBloomASrv);
        _context.PSSetShader(_blurHPs.Handle, (ID3D11ClassInstance**)null, 0);
        _context.Draw(3, 0);

        // Blur V: BloomSrvB -> BloomRtvA
        _context.PSSetShaderResources(0, 1, &nullPsSrv);
        _context.OMSetRenderTargets(1, &pBloomA, (ID3D11DepthStencilView*)null);
        ID3D11ShaderResourceView* pBloomBSrv = _bloomSrvB.Handle;
        _context.PSSetShaderResources(0, 1, &pBloomBSrv);
        _context.PSSetShader(_blurVPs.Handle, (ID3D11ClassInstance**)null, 0);
        _context.Draw(3, 0);

        // Final ACES Tonemap: HdrSrv + BloomSrvA -> BackbufferRtv
        _context.PSSetShaderResources(0, 1, &nullPsSrv);
        _context.RSSetViewports(1, &fullVp);
        ID3D11RenderTargetView* pBack = ctx.BackbufferRtv.Handle;
        _context.OMSetRenderTargets(1, &pBack, (ID3D11DepthStencilView*)null);

        ID3D11ShaderResourceView** tmSrvs = stackalloc ID3D11ShaderResourceView*[2] {
            _hdrSrv.Handle,
            _bloomSrvA.Handle,
        };
        _context.PSSetShaderResources(0, 2, tmSrvs);
        _context.PSSetShader(_tonemapPs.Handle, (ID3D11ClassInstance**)null, 0);
        _context.Draw(3, 0);

        ID3D11ShaderResourceView** clearPs = stackalloc ID3D11ShaderResourceView*[2] { null, null };
        _context.PSSetShaderResources(0, 2, clearPs);
    }

    public void Dispose() {
        _audio.Dispose();
        DisposeSizedResources();

        _linearClamp.Dispose();
        _rasterNoCull.Dispose();
        _additiveBlend.Dispose();

        _holoArcSrv.Dispose();
        _holoArcBuf.Dispose();
        _particleSrv.Dispose();
        _particleUav.Dispose();
        _particleBuf.Dispose();
        _glowSrv.Dispose();
        _glowBuf.Dispose();
        _posToSrv.Dispose();
        _posToBuf.Dispose();
        _posFromSrv.Dispose();
        _posFromBuf.Dispose();
        _nodeSrv.Dispose();
        _nodeBuf.Dispose();
        _cb.Dispose();

        _tonemapPs.Dispose();
        _blurVPs.Dispose();
        _blurHPs.Dispose();
        _brightPs.Dispose();
        _holoPs.Dispose();
        _fullscreenVs.Dispose();
        _accentPs.Dispose();
        _accentVs.Dispose();
        _nodeDotVs.Dispose();
        _sparkPs.Dispose();
        _sparkVs.Dispose();
        _branchPs.Dispose();
        _branchVs.Dispose();
        _simCs.Dispose();
    }
}
