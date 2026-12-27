using System.Numerics;
using System.Runtime.InteropServices;
using Kallista.Canvas;
using Kallista.Exhibits.GpuLeeward;
using Kallista.Gpu;
using Silk.NET.Core.Native;
using Silk.NET.Direct3D11;
using Silk.NET.DXGI;

namespace Kallista.Exhibits.GpuLittoral;

/// <summary>
/// Kallista · Littoral — the intertidal companion to Leeward.
/// Ocean wave sets advance up a sloped, erodible foreshore inside an austere #000000
/// wireframe vitrine, splitting around classical sculptures and dark-basalt polyhedra,
/// throwing cellular lace seafoam, darkening wet sand and stone, and retreating out to sea
/// while a persistent 5-arm starfish creeps uninterrupted across every tableau.
/// </summary>
public sealed unsafe class GpuLittoralSketch : IGpuSketch, IConfigurableSketch, IPointerSketch
{
    private const int NX = 256;
    private const int NZ = 200;
    private const int WaterSubsteps = 10;
    private const int SprayCount = 65_536;
    private const int ShadowMapSize = 1024;
    private const float StepDt = 0.016f;
    private const int ProbeCount = 16;
    private const int MaxDynVerts = 8192;
    private const int MaxDynIndices = 36864;

    private enum TableauPhase
    {
        FadeIn,
        Living,
        KingTideWash,
        EbbClear,
        BlackDip,
    }

    private static readonly string[] CycleNames = { "Tableau Cycle", "Brisk Cycle", "Single Tide", "King-Tide Now" };
    private static readonly string[] ClimateNames = { "Living Shore", "Heavy Swell", "Gentle Tide", "Steady Surf" };
    private static readonly string[] WitnessNames = { "All", "Starfish Only", "Chime & Flag", "None" };
    private static readonly string[] PaletteNames = { "Atlantic Slate", "Aegean Marble", "Volcanic Shore", "Pewter & Amber" };
    private static readonly string[] ReadingNames = { "Shoreline", "Wet & Dry", "Currents", "Bathymetry" };
    private static readonly string[] CameraNames = { "Slow Orbit", "Surf Quarter", "Alongshore", "High Shore" };

    public string Title => "Kallista · Littoral";
    public bool EnableLiveAudio { get; init; } = true;

    internal string ShoreSummary =>
        $"[{_phase}] {_swell.CurrentRegime} sea={_curSwell.SeaLevel:0.000} star=({_seaStar.PositionXZ.X:0.00},{_seaStar.PositionXZ.Y:0.00}) washY={_washoutCutY:0.00} fade={_sceneFade:0.00} chimes={_totalChimeStrikes}";

    internal LittoralSynth AudioSynth => _audio.Synth;

    private int _ensemble;
    private int _activeEnsemble;
    private int _cycleMode;
    private int _climateMode;
    private int _witnessMode; // 0=All, 1=Starfish Only, 2=Chime & Flag, 3=None
    private int _palette;
    private int _reading;
    private int _cameraMode;
    private int _seed = 1;
    private int _totalChimeStrikes;

    private TableauPhase _phase = TableauPhase.FadeIn;
    private float _phaseTimer;
    private float _washoutCutY = 2.0f;
    private float _prevWashoutCutY = 2.0f;
    private float _ebbSweep;
    private float _kingTideSurge;
    private float _sceneFade;

    private float _waveHeight = 1.00f;
    private float _setIntensity = 0.80f;
    private float _foamAmount = 1.00f;
    private float _scourStrength = 0.85f;
    private float _exposure = 1.04f;

    // Camera orbit (target.Y = 0.28 & dist = 4.72 frames all 12 wireframe vitrine borders with clean #000000 margin top & bottom!)
    private float _camYaw = -0.64f;
    private float _camPitch = 0.36f;
    private float _camDist = 4.72f;
    private bool _dragging;
    private float _lastMx, _lastMy;
    private bool _userMovedCam;

    private bool _needReset = true;
    private double _simTime;
    private double _sceneAge;
    private uint _frameIndex;

    private readonly LittoralScene _scene = new();
    private readonly SwellDirector _swell = new();
    private readonly SeaStar _seaStar = new();
    private readonly CoastalChime _chime = new();
    private readonly CoastalBanner _banner = new();
    private readonly LittoralAudioOutput _audio = new();
    private readonly List<GpuMeshVertex> _dynVerts = new(MaxDynVerts);
    private readonly List<uint> _dynIndices = new(MaxDynIndices);
    private readonly Vector4[] _latestProbes = new Vector4[ProbeCount];
    private SwellSnapshot _curSwell;

    private ComPtr<ID3D11Device> _device;
    private ComPtr<ID3D11DeviceContext> _context;

    // Compute shaders
    private ComPtr<ID3D11ComputeShader> _bakeSolidColsCs;
    private ComPtr<ID3D11ComputeShader> _initShoreCs;
    private ComPtr<ID3D11ComputeShader> _waterStepCs;
    private ComPtr<ID3D11ComputeShader> _surfAndBedCs;
    private ComPtr<ID3D11ComputeShader> _sampleShoreProbesCs;
    private ComPtr<ID3D11ComputeShader> _sprayInitCs;
    private ComPtr<ID3D11ComputeShader> _sprayStepCs;

    // Graphics shaders
    private ComPtr<ID3D11VertexShader> _meshVs;
    private ComPtr<ID3D11PixelShader> _meshPs;
    private ComPtr<ID3D11VertexShader> _shadowVs;
    private ComPtr<ID3D11PixelShader> _shadowPs;
    private ComPtr<ID3D11InputLayout> _meshLayout;
    private ComPtr<ID3D11VertexShader> _fullscreenVs;
    private ComPtr<ID3D11PixelShader> _shoreWaterRayPs;
    private ComPtr<ID3D11VertexShader> _sprayVs;
    private ComPtr<ID3D11PixelShader> _sprayPs;
    private ComPtr<ID3D11VertexShader> _boxVs;
    private ComPtr<ID3D11PixelShader> _boxPs;
    private ComPtr<ID3D11PixelShader> _brightPs;
    private ComPtr<ID3D11PixelShader> _blurHPs;
    private ComPtr<ID3D11PixelShader> _blurVPs;
    private ComPtr<ID3D11PixelShader> _tonemapPs;

    // Pipeline states & buffers
    private ComPtr<ID3D11Buffer> _cb;
    private ComPtr<ID3D11SamplerState> _linearClamp;
    private ComPtr<ID3D11RasterizerState> _rasterNoCull;
    private ComPtr<ID3D11DepthStencilState> _depthWrite;
    private ComPtr<ID3D11DepthStencilState> _depthReadOnly;
    private ComPtr<ID3D11DepthStencilState> _depthDisabled;
    private ComPtr<ID3D11BlendState> _alphaBlend;

    // 2D Hydro-Morphodynamic grids (384 x 304)
    private Grid2D _solidCols;
    private Grid2D _bedA, _bedB;
    private Grid2D _waterA, _waterB;
    private Grid2D _surfAuxA, _surfAuxB;
    private bool _waterIsA = true;
    private bool _bedIsA = true;

    // Sea-spray & GPU probe buffers
    private ComPtr<ID3D11Buffer> _sprayBuf;
    private ComPtr<ID3D11UnorderedAccessView> _sprayUav;
    private ComPtr<ID3D11ShaderResourceView> _spraySrv;

    private ComPtr<ID3D11Buffer> _probePtsBuf;
    private ComPtr<ID3D11ShaderResourceView> _probePtsSrv;
    private ComPtr<ID3D11Buffer> _probeResBuf;
    private ComPtr<ID3D11UnorderedAccessView> _probeResUav;
    private ComPtr<ID3D11Buffer> _probeStageA, _probeStageB;
    private bool _probeStageWriteA = true;
    private bool _probeStageReady;

    private ComPtr<ID3D11Buffer> _dynVb;
    private ComPtr<ID3D11Buffer> _dynIb;

    // Shadow map & screen render targets
    private ComPtr<ID3D11Texture2D> _shadowTex;
    private ComPtr<ID3D11RenderTargetView> _shadowRtv;
    private ComPtr<ID3D11ShaderResourceView> _shadowSrv;
    private ComPtr<ID3D11Texture2D> _shadowDepthTex;
    private ComPtr<ID3D11DepthStencilView> _shadowDsv;

    private ComPtr<ID3D11Texture2D> _sceneTex;
    private ComPtr<ID3D11RenderTargetView> _sceneRtv;
    private ComPtr<ID3D11ShaderResourceView> _sceneSrv;

    private ComPtr<ID3D11Texture2D> _meshColorCopyTex;
    private ComPtr<ID3D11ShaderResourceView> _meshColorCopySrv;

    private ComPtr<ID3D11Texture2D> _meshDistTex;
    private ComPtr<ID3D11RenderTargetView> _meshDistRtv;
    private ComPtr<ID3D11ShaderResourceView> _meshDistSrv;

    private ComPtr<ID3D11Texture2D> _depthTex;
    private ComPtr<ID3D11DepthStencilView> _depthDsv;

    private ComPtr<ID3D11Texture2D> _bloomTexA, _bloomTexB;
    private ComPtr<ID3D11RenderTargetView> _bloomRtvA, _bloomRtvB;
    private ComPtr<ID3D11ShaderResourceView> _bloomSrvA, _bloomSrvB;
    private int _bloomW, _bloomH;

    private struct Grid2D
    {
        public ComPtr<ID3D11Texture2D> Tex;
        public ComPtr<ID3D11ShaderResourceView> Srv;
        public ComPtr<ID3D11UnorderedAccessView> Uav;

        public void Dispose()
        {
            Uav.Dispose(); Srv.Dispose(); Tex.Dispose();
            Uav = default; Srv = default; Tex = default;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PlacedObjectGpu
    {
        public Matrix4x4 World;
        public Matrix4x4 InvWorld;
        public Vector4 SdfMinAndScale;
        public Vector4 SdfInvSpanAndMat;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ShoreParams
    {
        public Matrix4x4 ViewProj;
        public Matrix4x4 InvViewProj;
        public Matrix4x4 LightViewProj;

        public Vector2 Resolution;
        public float Time;
        public float Dt;

        public Vector3 CameraPos;
        public float Exposure;

        public Vector3 KeyLightDir;
        public float SubDt;

        public Vector3 BreezeDir;
        public float BreezeSpeed;

        public uint PlacedCount;
        public uint ActiveObj;
        public uint Palette;
        public uint Reading;

        public float SeaLevel;
        public float FoamAmount;
        public float ScourStrength;
        public float Seed;

        public uint FrameIndex;
        public uint SprayCount;
        public float StarWetness;
        public float SceneFade;

        public Vector4 WaveTrain0;
        public Vector4 WaveTrain1;
        public Vector4 WashoutParams;
        public Vector4 KeyColorAndArc;

        public PlacedObjectGpu Obj0;
        public PlacedObjectGpu Obj1;
        public PlacedObjectGpu Obj2;
        public PlacedObjectGpu Obj3;
        public PlacedObjectGpu Obj4;
        public PlacedObjectGpu Obj5;
    }

    public IReadOnlyList<SketchOption> Options => new[]
    {
        new SketchOption
        {
            Name = "Ensemble",
            Choices = LittoralScene.EnsembleNames,
            DefaultIndex = 0,
            OnSelected = i => { _ensemble = i; _activeEnsemble = i; _seed++; _needReset = true; }
        },
        new SketchOption
        {
            Name = "Cycle",
            Choices = CycleNames,
            DefaultIndex = 0,
            OnSelected = i =>
            {
                _cycleMode = i;
                if (i == 3 && (_phase == TableauPhase.Living || _phase == TableauPhase.FadeIn))
                    BeginKingTide();
            }
        },
        new SketchOption
        {
            Name = "Tide",
            Choices = ClimateNames,
            DefaultIndex = 0,
            OnSelected = i => _climateMode = i
        },
        new SketchOption
        {
            Name = "Witness",
            Choices = WitnessNames,
            DefaultIndex = 0,
            OnSelected = i => _witnessMode = i
        },
        new SketchOption
        {
            Name = "Palette",
            Choices = PaletteNames,
            DefaultIndex = 0,
            OnSelected = i => { _palette = i; _needReset = true; }
        },
        new SketchOption
        {
            Name = "Reading",
            Choices = ReadingNames,
            DefaultIndex = 0,
            OnSelected = i => _reading = i
        },
        new SketchOption
        {
            Name = "Camera",
            Choices = CameraNames,
            DefaultIndex = 0,
            OnSelected = i => { _cameraMode = i; _userMovedCam = false; ApplyCameraPreset(i); }
        },
    };

    public IReadOnlyList<SketchSlider> Sliders => new[]
    {
        new SketchSlider { Name = "Waves",    Min = 0.25, Max = 1.75, Default = 1.00, Format = "0.00", OnChanged = v => _waveHeight = (float)v },
        new SketchSlider { Name = "Sets",     Min = 0.00, Max = 1.00, Default = 0.80, Format = "0.00", OnChanged = v => _setIntensity = (float)v },
        new SketchSlider { Name = "Foam",     Min = 0.20, Max = 1.80, Default = 1.00, Format = "0.00", OnChanged = v => _foamAmount = (float)v },
        new SketchSlider { Name = "Scour",    Min = 0.00, Max = 1.60, Default = 0.85, Format = "0.00", OnChanged = v => _scourStrength = (float)v },
        new SketchSlider { Name = "Exposure", Min = 0.60, Max = 2.00, Default = 1.04, Format = "0.00", OnChanged = v => _exposure = (float)v },
    };

    public void SetSeed(int seed)
    {
        _seed = seed;
        _needReset = true;
    }

    private void ApplyCameraPreset(int mode)
    {
        switch (mode)
        {
            case 1: _camYaw = -0.66f; _camPitch = 0.36f; _camDist = 4.72f; break;
            case 2: _camYaw =  0.02f; _camPitch = 0.24f; _camDist = 4.60f; break;
            case 3: _camYaw = -0.56f; _camPitch = 0.66f; _camDist = 4.85f; break;
            default: _camYaw = -0.64f; _camPitch = 0.36f; _camDist = 4.72f; break;
        }
    }

    public void PointerDown(float x, float y, int width, int height) { _dragging = true; _lastMx = x; _lastMy = y; }
    public void PointerUp() => _dragging = false;
    public void PointerDrag(float x, float y, int width, int height)
    {
        if (!_dragging) return;
        float dx = (x - _lastMx) / MathF.Max(1f, width);
        float dy = (y - _lastMy) / MathF.Max(1f, height);
        _lastMx = x; _lastMy = y;
        _camYaw += dx * 3.8f;
        _camPitch = Math.Clamp(_camPitch + dy * 2.4f, 0.06f, 1.32f);
        _userMovedCam = true;
    }

    public void Initialize(GpuContext ctx)
    {
        _device = ctx.Device;
        _context = ctx.Context;

        _scene.Initialize(_device);
        CompileShaders(ctx);
        CreateStatesAndBuffers();
        CreateSimulationGrids();
        CreateSizedResources(ctx);

        if (EnableLiveAudio)
            _audio.StartLive();
    }

    public void Resize(GpuContext ctx) => CreateSizedResources(ctx);

    private void CompileShaders(GpuContext ctx)
    {
        string src = LittoralShaders.Source;

        _bakeSolidColsCs     = MakeCs(ctx, src, "BakeSolidColumnsCS");
        _initShoreCs         = MakeCs(ctx, src, "InitShoreCS");
        _waterStepCs         = MakeCs(ctx, src, "WaterStepCS");
        _surfAndBedCs        = MakeCs(ctx, src, "SurfAndBedCS");
        _sampleShoreProbesCs = MakeCs(ctx, src, "SampleShoreProbesCS");
        _sprayInitCs         = MakeCs(ctx, src, "SprayInitCS");
        _sprayStepCs         = MakeCs(ctx, src, "SprayStepCS");

        byte[] meshVsBytes = ctx.Compile(src, "MeshVS", "vs_5_0", "littoral");
        fixed (byte* p = meshVsBytes)
            SilkMarshal.ThrowHResult(_device.CreateVertexShader(p, (nuint)meshVsBytes.Length, (ID3D11ClassLinkage*)null, _meshVs.GetAddressOf()));

        byte* semPos  = (byte*)SilkMarshal.StringToPtr("POSITION");
        byte* semTex  = (byte*)SilkMarshal.StringToPtr("TEXCOORD");
        byte* semNorm = (byte*)SilkMarshal.StringToPtr("NORMAL");
        try
        {
            InputElementDesc* elems = stackalloc InputElementDesc[4]
            {
                new InputElementDesc { SemanticName = semPos,  SemanticIndex = 0, Format = Format.FormatR32G32B32Float, InputSlot = 0, AlignedByteOffset = 0,  InputSlotClass = InputClassification.PerVertexData },
                new InputElementDesc { SemanticName = semTex,  SemanticIndex = 0, Format = Format.FormatR32Float,       InputSlot = 0, AlignedByteOffset = 12, InputSlotClass = InputClassification.PerVertexData },
                new InputElementDesc { SemanticName = semNorm, SemanticIndex = 0, Format = Format.FormatR32G32B32Float, InputSlot = 0, AlignedByteOffset = 16, InputSlotClass = InputClassification.PerVertexData },
                new InputElementDesc { SemanticName = semTex,  SemanticIndex = 1, Format = Format.FormatR32Float,       InputSlot = 0, AlignedByteOffset = 28, InputSlotClass = InputClassification.PerVertexData },
            };
            fixed (byte* pVs = meshVsBytes)
                SilkMarshal.ThrowHResult(_device.CreateInputLayout(elems, 4, pVs, (nuint)meshVsBytes.Length, _meshLayout.GetAddressOf()));
        }
        finally
        {
            SilkMarshal.Free((nint)semPos);
            SilkMarshal.Free((nint)semTex);
            SilkMarshal.Free((nint)semNorm);
        }

        _shadowVs     = MakeVs(ctx, src, "ShadowVS");
        _fullscreenVs = MakeVs(ctx, src, "FullscreenVS");
        _sprayVs      = MakeVs(ctx, src, "SprayVS");
        _boxVs        = MakeVs(ctx, src, "BoxVS");

        _meshPs          = MakePs(ctx, src, "MeshPS");
        _shadowPs        = MakePs(ctx, src, "ShadowPS");
        _shoreWaterRayPs = MakePs(ctx, src, "ShoreWaterRayPS");
        _sprayPs         = MakePs(ctx, src, "SprayPS");
        _boxPs           = MakePs(ctx, src, "BoxPS");
        _brightPs        = MakePs(ctx, src, "BrightPS");
        _blurHPs         = MakePs(ctx, src, "BlurHPS");
        _blurVPs         = MakePs(ctx, src, "BlurVPS");
        _tonemapPs       = MakePs(ctx, src, "TonemapPS");
    }

    private ComPtr<ID3D11ComputeShader> MakeCs(GpuContext ctx, string src, string entry)
    {
        byte[] code = ctx.Compile(src, entry, "cs_5_0", "littoral");
        ComPtr<ID3D11ComputeShader> s = default;
        fixed (byte* p = code)
            SilkMarshal.ThrowHResult(_device.CreateComputeShader(p, (nuint)code.Length, (ID3D11ClassLinkage*)null, s.GetAddressOf()));
        return s;
    }

    private ComPtr<ID3D11VertexShader> MakeVs(GpuContext ctx, string src, string entry)
    {
        byte[] code = ctx.Compile(src, entry, "vs_5_0", "littoral");
        ComPtr<ID3D11VertexShader> s = default;
        fixed (byte* p = code)
            SilkMarshal.ThrowHResult(_device.CreateVertexShader(p, (nuint)code.Length, (ID3D11ClassLinkage*)null, s.GetAddressOf()));
        return s;
    }

    private ComPtr<ID3D11PixelShader> MakePs(GpuContext ctx, string src, string entry)
    {
        byte[] code = ctx.Compile(src, entry, "ps_5_0", "littoral");
        ComPtr<ID3D11PixelShader> s = default;
        fixed (byte* p = code)
            SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)code.Length, (ID3D11ClassLinkage*)null, s.GetAddressOf()));
        return s;
    }

    private void CreateStatesAndBuffers()
    {
        var cbDesc = new BufferDesc
        {
            ByteWidth = (uint)((sizeof(ShoreParams) + 15) & ~15),
            Usage = Usage.Dynamic,
            BindFlags = (uint)BindFlag.ConstantBuffer,
            CPUAccessFlags = (uint)CpuAccessFlag.Write,
        };
        SilkMarshal.ThrowHResult(_device.CreateBuffer(&cbDesc, (SubresourceData*)null, _cb.GetAddressOf()));

        var samp = new SamplerDesc
        {
            Filter = Filter.MinMagMipLinear,
            AddressU = TextureAddressMode.Clamp,
            AddressV = TextureAddressMode.Clamp,
            AddressW = TextureAddressMode.Clamp,
            ComparisonFunc = ComparisonFunc.Never,
            MaxLOD = float.MaxValue,
        };
        SilkMarshal.ThrowHResult(_device.CreateSamplerState(&samp, _linearClamp.GetAddressOf()));

        var rsNoCull = new RasterizerDesc { FillMode = FillMode.Solid, CullMode = CullMode.None, FrontCounterClockwise = 1, DepthClipEnable = 1 };
        SilkMarshal.ThrowHResult(_device.CreateRasterizerState(&rsNoCull, _rasterNoCull.GetAddressOf()));

        var dsWrite = new DepthStencilDesc { DepthEnable = 1, DepthWriteMask = DepthWriteMask.All, DepthFunc = ComparisonFunc.LessEqual };
        SilkMarshal.ThrowHResult(_device.CreateDepthStencilState(&dsWrite, _depthWrite.GetAddressOf()));

        var dsRead = new DepthStencilDesc { DepthEnable = 1, DepthWriteMask = DepthWriteMask.Zero, DepthFunc = ComparisonFunc.LessEqual };
        SilkMarshal.ThrowHResult(_device.CreateDepthStencilState(&dsRead, _depthReadOnly.GetAddressOf()));

        var dsOff = new DepthStencilDesc { DepthEnable = 0, DepthWriteMask = DepthWriteMask.Zero, DepthFunc = ComparisonFunc.Always };
        SilkMarshal.ThrowHResult(_device.CreateDepthStencilState(&dsOff, _depthDisabled.GetAddressOf()));

        var bDesc = new BlendDesc();
        bDesc.RenderTarget[0] = new RenderTargetBlendDesc
        {
            BlendEnable = 1,
            SrcBlend = Blend.SrcAlpha,
            DestBlend = Blend.InvSrcAlpha,
            BlendOp = BlendOp.Add,
            SrcBlendAlpha = Blend.One,
            DestBlendAlpha = Blend.InvSrcAlpha,
            BlendOpAlpha = BlendOp.Add,
            RenderTargetWriteMask = (byte)ColorWriteEnable.All,
        };
        SilkMarshal.ThrowHResult(_device.CreateBlendState(&bDesc, _alphaBlend.GetAddressOf()));

        CreateStructuredBuffer(SprayCount, 32, out _sprayBuf, out _spraySrv, out _sprayUav);

        var pInDesc = new BufferDesc
        {
            ByteWidth = ProbeCount * 16,
            Usage = Usage.Dynamic,
            BindFlags = (uint)BindFlag.ShaderResource,
            CPUAccessFlags = (uint)CpuAccessFlag.Write,
            MiscFlags = (uint)ResourceMiscFlag.BufferStructured,
            StructureByteStride = 16,
        };
        SilkMarshal.ThrowHResult(_device.CreateBuffer(&pInDesc, (SubresourceData*)null, _probePtsBuf.GetAddressOf()));
        var pInSrv = new ShaderResourceViewDesc { Format = Format.FormatUnknown, ViewDimension = D3DSrvDimension.D3D11SrvDimensionBuffer };
        pInSrv.Anonymous.Buffer = new BufferSrv { FirstElement = 0, NumElements = ProbeCount };
        SilkMarshal.ThrowHResult(_device.CreateShaderResourceView((ID3D11Resource*)_probePtsBuf.Handle, &pInSrv, _probePtsSrv.GetAddressOf()));

        var pOutDesc = new BufferDesc
        {
            ByteWidth = ProbeCount * 16,
            Usage = Usage.Default,
            BindFlags = (uint)BindFlag.UnorderedAccess,
            MiscFlags = (uint)ResourceMiscFlag.BufferStructured,
            StructureByteStride = 16,
        };
        SilkMarshal.ThrowHResult(_device.CreateBuffer(&pOutDesc, (SubresourceData*)null, _probeResBuf.GetAddressOf()));
        var pOutUav = new UnorderedAccessViewDesc { Format = Format.FormatUnknown, ViewDimension = UavDimension.Buffer };
        pOutUav.Anonymous.Buffer = new BufferUav { FirstElement = 0, NumElements = ProbeCount };
        SilkMarshal.ThrowHResult(_device.CreateUnorderedAccessView((ID3D11Resource*)_probeResBuf.Handle, &pOutUav, _probeResUav.GetAddressOf()));

        var stageDesc = new BufferDesc { ByteWidth = ProbeCount * 16, Usage = Usage.Staging, CPUAccessFlags = (uint)CpuAccessFlag.Read };
        SilkMarshal.ThrowHResult(_device.CreateBuffer(&stageDesc, (SubresourceData*)null, _probeStageA.GetAddressOf()));
        SilkMarshal.ThrowHResult(_device.CreateBuffer(&stageDesc, (SubresourceData*)null, _probeStageB.GetAddressOf()));

        var dynVbDesc = new BufferDesc
        {
            ByteWidth = (uint)(MaxDynVerts * sizeof(GpuMeshVertex)),
            Usage = Usage.Dynamic,
            BindFlags = (uint)BindFlag.VertexBuffer,
            CPUAccessFlags = (uint)CpuAccessFlag.Write,
        };
        SilkMarshal.ThrowHResult(_device.CreateBuffer(&dynVbDesc, (SubresourceData*)null, _dynVb.GetAddressOf()));

        var dynIbDesc = new BufferDesc
        {
            ByteWidth = MaxDynIndices * sizeof(uint),
            Usage = Usage.Dynamic,
            BindFlags = (uint)BindFlag.IndexBuffer,
            CPUAccessFlags = (uint)CpuAccessFlag.Write,
        };
        SilkMarshal.ThrowHResult(_device.CreateBuffer(&dynIbDesc, (SubresourceData*)null, _dynIb.GetAddressOf()));
    }

    private void CreateStructuredBuffer(
        int count, int stride,
        out ComPtr<ID3D11Buffer> buf,
        out ComPtr<ID3D11ShaderResourceView> srv,
        out ComPtr<ID3D11UnorderedAccessView> uav)
    {
        buf = default; srv = default; uav = default;
        var desc = new BufferDesc
        {
            ByteWidth = (uint)(count * stride),
            Usage = Usage.Default,
            BindFlags = (uint)(BindFlag.ShaderResource | BindFlag.UnorderedAccess),
            MiscFlags = (uint)ResourceMiscFlag.BufferStructured,
            StructureByteStride = (uint)stride,
        };
        SilkMarshal.ThrowHResult(_device.CreateBuffer(&desc, (SubresourceData*)null, buf.GetAddressOf()));
        var uDesc = new UnorderedAccessViewDesc { Format = Format.FormatUnknown, ViewDimension = UavDimension.Buffer };
        uDesc.Anonymous.Buffer = new BufferUav { FirstElement = 0, NumElements = (uint)count };
        SilkMarshal.ThrowHResult(_device.CreateUnorderedAccessView((ID3D11Resource*)buf.Handle, &uDesc, uav.GetAddressOf()));
        var sDesc = new ShaderResourceViewDesc { Format = Format.FormatUnknown, ViewDimension = D3DSrvDimension.D3D11SrvDimensionBuffer };
        sDesc.Anonymous.Buffer = new BufferSrv { FirstElement = 0, NumElements = (uint)count };
        SilkMarshal.ThrowHResult(_device.CreateShaderResourceView((ID3D11Resource*)buf.Handle, &sDesc, srv.GetAddressOf()));
    }

    private void CreateSimulationGrids()
    {
        _solidCols = CreateGrid2D(Format.FormatR16G16B16A16Float);
        _bedA      = CreateGrid2D(Format.FormatR32G32B32A32Float);
        _bedB      = CreateGrid2D(Format.FormatR32G32B32A32Float);
        _waterA    = CreateGrid2D(Format.FormatR32G32B32A32Float);
        _waterB    = CreateGrid2D(Format.FormatR32G32B32A32Float);
        _surfAuxA  = CreateGrid2D(Format.FormatR16G16B16A16Float);
        _surfAuxB  = CreateGrid2D(Format.FormatR16G16B16A16Float);

        _shadowTex = CreateTex2D(ShadowMapSize, ShadowMapSize, Format.FormatR32G32Float, out _shadowRtv, out _shadowSrv);
        var sdDesc = new Texture2DDesc
        {
            Width = ShadowMapSize, Height = ShadowMapSize, MipLevels = 1, ArraySize = 1,
            Format = Format.FormatD32Float,
            SampleDesc = new SampleDesc(1, 0),
            Usage = Usage.Default,
            BindFlags = (uint)BindFlag.DepthStencil,
        };
        SilkMarshal.ThrowHResult(_device.CreateTexture2D(&sdDesc, (SubresourceData*)null, _shadowDepthTex.GetAddressOf()));
        SilkMarshal.ThrowHResult(_device.CreateDepthStencilView((ID3D11Resource*)_shadowDepthTex.Handle, (DepthStencilViewDesc*)null, _shadowDsv.GetAddressOf()));
    }

    private Grid2D CreateGrid2D(Format fmt)
    {
        var g = new Grid2D();
        var desc = new Texture2DDesc
        {
            Width = NX, Height = NZ, MipLevels = 1, ArraySize = 1,
            Format = fmt,
            SampleDesc = new SampleDesc(1, 0),
            Usage = Usage.Default,
            BindFlags = (uint)(BindFlag.ShaderResource | BindFlag.UnorderedAccess),
        };
        SilkMarshal.ThrowHResult(_device.CreateTexture2D(&desc, (SubresourceData*)null, g.Tex.GetAddressOf()));
        SilkMarshal.ThrowHResult(_device.CreateShaderResourceView((ID3D11Resource*)g.Tex.Handle, (ShaderResourceViewDesc*)null, g.Srv.GetAddressOf()));
        SilkMarshal.ThrowHResult(_device.CreateUnorderedAccessView((ID3D11Resource*)g.Tex.Handle, (UnorderedAccessViewDesc*)null, g.Uav.GetAddressOf()));
        return g;
    }

    private void CreateSizedResources(GpuContext ctx)
    {
        DisposeSizedResources();
        int w = Math.Max(1, ctx.Width);
        int h = Math.Max(1, ctx.Height);

        _sceneTex = CreateTex2D(w, h, Format.FormatR16G16B16A16Float, out _sceneRtv, out _sceneSrv);
        _meshDistTex = CreateTex2D(w, h, Format.FormatR32Float, out _meshDistRtv, out _meshDistSrv);

        var copyDesc = new Texture2DDesc
        {
            Width = (uint)w, Height = (uint)h, MipLevels = 1, ArraySize = 1,
            Format = Format.FormatR16G16B16A16Float,
            SampleDesc = new SampleDesc(1, 0),
            Usage = Usage.Default,
            BindFlags = (uint)BindFlag.ShaderResource,
        };
        SilkMarshal.ThrowHResult(_device.CreateTexture2D(&copyDesc, (SubresourceData*)null, _meshColorCopyTex.GetAddressOf()));
        SilkMarshal.ThrowHResult(_device.CreateShaderResourceView((ID3D11Resource*)_meshColorCopyTex.Handle, (ShaderResourceViewDesc*)null, _meshColorCopySrv.GetAddressOf()));

        var dDesc = new Texture2DDesc
        {
            Width = (uint)w, Height = (uint)h, MipLevels = 1, ArraySize = 1,
            Format = Format.FormatD32Float,
            SampleDesc = new SampleDesc(1, 0),
            Usage = Usage.Default,
            BindFlags = (uint)BindFlag.DepthStencil,
        };
        SilkMarshal.ThrowHResult(_device.CreateTexture2D(&dDesc, (SubresourceData*)null, _depthTex.GetAddressOf()));
        SilkMarshal.ThrowHResult(_device.CreateDepthStencilView((ID3D11Resource*)_depthTex.Handle, (DepthStencilViewDesc*)null, _depthDsv.GetAddressOf()));

        _bloomW = Math.Max(1, (w + 1) / 2);
        _bloomH = Math.Max(1, (h + 1) / 2);
        _bloomTexA = CreateTex2D(_bloomW, _bloomH, Format.FormatR16G16B16A16Float, out _bloomRtvA, out _bloomSrvA);
        _bloomTexB = CreateTex2D(_bloomW, _bloomH, Format.FormatR16G16B16A16Float, out _bloomRtvB, out _bloomSrvB);
    }

    private ComPtr<ID3D11Texture2D> CreateTex2D(
        int w, int h, Format fmt,
        out ComPtr<ID3D11RenderTargetView> rtv,
        out ComPtr<ID3D11ShaderResourceView> srv)
    {
        ComPtr<ID3D11Texture2D> tex = default;
        var desc = new Texture2DDesc
        {
            Width = (uint)w, Height = (uint)h, MipLevels = 1, ArraySize = 1,
            Format = fmt,
            SampleDesc = new SampleDesc(1, 0),
            Usage = Usage.Default,
            BindFlags = (uint)(BindFlag.RenderTarget | BindFlag.ShaderResource),
        };
        SilkMarshal.ThrowHResult(_device.CreateTexture2D(&desc, (SubresourceData*)null, tex.GetAddressOf()));
        rtv = default; srv = default;
        SilkMarshal.ThrowHResult(_device.CreateRenderTargetView((ID3D11Resource*)tex.Handle, (RenderTargetViewDesc*)null, rtv.GetAddressOf()));
        SilkMarshal.ThrowHResult(_device.CreateShaderResourceView((ID3D11Resource*)tex.Handle, (ShaderResourceViewDesc*)null, srv.GetAddressOf()));
        return tex;
    }

    private bool HasStarfish => _witnessMode == 0 || _witnessMode == 1;
    private bool HasChimeAndBanner => _witnessMode == 0 || _witnessMode == 2;
    private bool HasStaticMeshes => _phase != TableauPhase.EbbClear && _phase != TableauPhase.BlackDip;

    public void Render(GpuContext ctx, FrameInfo frame)
    {
        _simTime += StepDt;
        _sceneAge += StepDt;
        _frameIndex++;

        if (_cameraMode == 0 && !_userMovedCam && !_dragging)
        {
            _camYaw = -0.66f + MathF.Sin((float)(_simTime * 0.050)) * 0.38f + (float)(_simTime * 0.015);
            _camPitch = 0.36f + MathF.Sin((float)(_simTime * 0.038)) * 0.06f;
        }

        ID3D11SamplerState* samp = _linearClamp.Handle;
        _context.CSSetSamplers(0, 1, &samp);
        _context.VSSetSamplers(0, 1, &samp);
        _context.PSSetSamplers(0, 1, &samp);

        if (_needReset)
        {
            ResetScene(ctx, fullInit: true);
            _needReset = false;
        }

        _curSwell = _swell.Step(StepDt, _simTime, _waveHeight, _setIntensity, _climateMode);
        StepTableauLifecycle(ctx);

        UpdateConstantBuffer(ctx, activeObj: 0);
        BindConstantBufferAllStages();

        StepShoreSimulation();
        SampleProbesAndStepWitnesses();
        StepSeaSpray();

        RenderScene3D(ctx);
        RenderPostProcess(ctx);
    }

    private void BeginKingTide()
    {
        _phase = TableauPhase.KingTideWash;
        _phaseTimer = 0f;
        _washoutCutY = 0.96f;
        _prevWashoutCutY = 0.96f;
        _ebbSweep = 0f;
        _kingTideSurge = 0f;
        _sceneFade = 1.0f;
    }

    private void StepTableauLifecycle(GpuContext ctx)
    {
        _phaseTimer += StepDt;

        switch (_phase)
        {
            case TableauPhase.FadeIn:
                _washoutCutY = 2.0f;
                _prevWashoutCutY = 2.0f;
                _ebbSweep = 0f;
                _kingTideSurge = 0f;
                float uIn = Math.Clamp((_phaseTimer - 0.06f) / 0.50f, 0f, 1f);
                _sceneFade = uIn * uIn * (3f - 2f * uIn);
                if (_phaseTimer >= 0.56f)
                {
                    _sceneFade = 1.0f;
                    _phase = TableauPhase.Living;
                    _phaseTimer = 0f;
                }
                break;

            case TableauPhase.Living:
                _washoutCutY = 2.0f;
                _prevWashoutCutY = 2.0f;
                _ebbSweep = 0f;
                _kingTideSurge = 0f;
                _sceneFade = 1.0f;
                if (_cycleMode == 0 || _cycleMode == 1 || _cycleMode == 3)
                {
                    float holdSecs = _cycleMode == 1 ? 18.0f : (_cycleMode == 3 ? 0.2f : 58.0f);
                    if (_phaseTimer >= holdSecs)
                    {
                        if (_cycleMode == 3) _cycleMode = 0;
                        BeginKingTide();
                    }
                }
                break;

            case TableauPhase.KingTideWash:
                _prevWashoutCutY = _washoutCutY;
                _washoutCutY -= StepDt * 0.102f; // ~9.8s King-Tide slumping into solid-colored wet sand mounds!
                _sceneFade = 1.0f;
                float washFrac = Math.Clamp((0.96f - _washoutCutY) / 1.00f, 0f, 1f);
                _kingTideSurge = MathF.Sin(washFrac * MathF.PI * 0.85f) * 0.85f + 0.15f;
                // Modest +3.8 cm king-tide setup so waves lap around the slumping marble & basalt sand mounds without submerging them in teal walls!
                _curSwell.SeaLevel = MathF.Min(0.185f, _curSwell.SeaLevel + 0.038f * _kingTideSurge);
                _curSwell.BreezeSpeed = MathF.Max(_curSwell.BreezeSpeed, 2.35f);
                _ebbSweep = 0f;

                if (_washoutCutY <= -0.02f)
                {
                    _washoutCutY = -0.05f;
                    _phase = TableauPhase.EbbClear;
                    _phaseTimer = 0f;
                }
                break;

            case TableauPhase.EbbClear:
                // Deep seaward drawdown pulls the slumped marble & basalt sand bars cleanly out to sea (-X)!
                _prevWashoutCutY = -0.05f;
                _washoutCutY = -0.05f;
                _kingTideSurge = 0f;
                _sceneFade = 1.0f;
                _ebbSweep = Math.Clamp(_phaseTimer / 5.4f, 0.15f, 1.0f);

                if (_phaseTimer >= 5.6f)
                {
                    _phase = TableauPhase.BlackDip;
                    _phaseTimer = 0f;
                }
                break;

            case TableauPhase.BlackDip:
                _ebbSweep = 1.0f;
                _kingTideSurge = 0f;
                float uOut = Math.Clamp((_phaseTimer - 0.55f) / 0.40f, 0f, 1f);
                _sceneFade = 1.0f - uOut * uOut * (3f - 2f * uOut);

                if (_phaseTimer >= 1.10f)
                {
                    _seed++;
                    _activeEnsemble = (_activeEnsemble + 1) % 5;
                    ResetScene(ctx, fullInit: false);
                }
                break;
        }
    }

    private void ResetScene(GpuContext ctx, bool fullInit)
    {
        if (fullInit) _activeEnsemble = _ensemble;

        // Ensure the persistent starfish is initialized ONCE and NEVER reset across tableaux!
        _seaStar.EnsureInitialized(_seed);

        _scene.Compose(_activeEnsemble, _seed, _seaStar.PositionXZ);
        _swell.Reset(_seed);
        _curSwell = _swell.Step(StepDt, _simTime, _waveHeight, _setIntensity, _climateMode);

        var rng = new Random(_seed * 31337 + 29);
        _chime.Reset(_scene.Placed, rng);
        _banner.Reset(_scene.Placed, _seed);
        if (fullInit) _totalChimeStrikes = 0;

        _sceneAge = 0.0;
        _phase = TableauPhase.FadeIn;
        _phaseTimer = 0f;
        _washoutCutY = 2.0f;
        _prevWashoutCutY = 2.0f;
        _ebbSweep = 0f;
        _kingTideSurge = 0f;
        _sceneFade = 0f;
        _waterIsA = true;
        _bedIsA = true;

        UpdateConstantBuffer(ctx, activeObj: 0);
        BindConstantBufferAllStages();

        // 1. Bake 384x304 Solid Columns from 64^3 object SDFs
        UnbindAllCompute();
        ID3D11ShaderResourceView** objSrvs = stackalloc ID3D11ShaderResourceView*[6];
        for (int i = 0; i < 6; i++)
            objSrvs[i] = i < _scene.Placed.Count ? _scene.Placed[i].Model.SdfSrv.Handle : _scene.DummySdfSrv.Handle;
        ID3D11UnorderedAccessView* solUav = _solidCols.Uav.Handle;
        _context.CSSetShader(_bakeSolidColsCs, (ID3D11ClassInstance**)null, 0);
        _context.CSSetShaderResources(0, 6, objSrvs);
        _context.CSSetUnorderedAccessViews(0, 1, &solUav, (uint*)null);
        _context.Dispatch((NX + 15) / 16, (NZ + 15) / 16, 1);
        UnbindAllCompute();

        // 2. Initialize foreshore bed, calm nearshore water (zero inside solid footprints!) & capillary dampness
        ID3D11ShaderResourceView* solSrv = _solidCols.Srv.Handle;
        ID3D11UnorderedAccessView** initUavs = stackalloc ID3D11UnorderedAccessView*[4]
        {
            null, _bedA.Uav.Handle, _waterA.Uav.Handle, _surfAuxA.Uav.Handle
        };
        _context.CSSetShader(_initShoreCs, (ID3D11ClassInstance**)null, 0);
        _context.CSSetShaderResources(6, 1, &solSrv);
        _context.CSSetUnorderedAccessViews(0, 4, initUavs, (uint*)null);
        _context.Dispatch((NX + 15) / 16, (NZ + 15) / 16, 1);
        UnbindAllCompute();

        // 3. Clear sea-spray droplets
        ID3D11UnorderedAccessView* spUav = _sprayUav.Handle;
        _context.CSSetShader(_sprayInitCs, (ID3D11ClassInstance**)null, 0);
        _context.CSSetUnorderedAccessViews(0, 1, &spUav, (uint*)null);
        _context.Dispatch((SprayCount + 255) / 256, 1, 1);
        UnbindAllCompute();

        // 4. Pre-warm 42 frames of incoming wave sets in black space so the first wave is already curling ashore at fade-in!
        for (int w = 0; w < 42; w++)
        {
            _simTime += StepDt;
            _frameIndex++;
            _curSwell = _swell.Step(StepDt, _simTime, _waveHeight, _setIntensity, _climateMode);
            UpdateConstantBuffer(ctx, activeObj: 0);
            StepShoreSimulation();
        }
    }

    private void StepShoreSimulation()
    {
        uint gx = (NX + 15) / 16;
        uint gz = (NZ + 15) / 16;

        // 1. Substepped well-balanced shallow-water & breaking-roller solver
        _context.CSSetShader(_waterStepCs, (ID3D11ClassInstance**)null, 0);
        ID3D11ShaderResourceView** wSrvs = stackalloc ID3D11ShaderResourceView*[3];
        ID3D11UnorderedAccessView** wUavs = stackalloc ID3D11UnorderedAccessView*[3] { null, null, null };
        for (int sub = 0; sub < WaterSubsteps; sub++)
        {
            ref Grid2D bedCurr = ref (_bedIsA ? ref _bedA : ref _bedB);
            ref Grid2D watIn   = ref (_waterIsA ? ref _waterA : ref _waterB);
            ref Grid2D watOut  = ref (_waterIsA ? ref _waterB : ref _waterA);

            wSrvs[0] = _solidCols.Srv.Handle;
            wSrvs[1] = bedCurr.Srv.Handle;
            wSrvs[2] = watIn.Srv.Handle;
            wUavs[2] = watOut.Uav.Handle;

            _context.CSSetShaderResources(6, 3, wSrvs);
            _context.CSSetUnorderedAccessViews(0, 3, wUavs, (uint*)null);
            _context.Dispatch(gx, gz, 1);
            UnbindAllCompute();
            _waterIsA = !_waterIsA;
        }

        // 2. Advect cellular seafoam, update capillary sand/stone wetness & evolve erodible foreshore bed
        {
            ref Grid2D watCurr = ref (_waterIsA ? ref _waterA : ref _waterB);
            ref Grid2D bedIn   = ref (_bedIsA ? ref _bedA : ref _bedB);
            ref Grid2D bedOut  = ref (_bedIsA ? ref _bedB : ref _bedA);
            ref Grid2D auxIn   = ref (_bedIsA ? ref _surfAuxA : ref _surfAuxB);
            ref Grid2D auxOut  = ref (_bedIsA ? ref _surfAuxB : ref _surfAuxA);

            ID3D11ShaderResourceView** srvs = stackalloc ID3D11ShaderResourceView*[4]
            {
                _solidCols.Srv.Handle, bedIn.Srv.Handle, watCurr.Srv.Handle, auxIn.Srv.Handle
            };
            ID3D11UnorderedAccessView** uavs = stackalloc ID3D11UnorderedAccessView*[4]
            {
                null, bedOut.Uav.Handle, null, auxOut.Uav.Handle
            };

            _context.CSSetShader(_surfAndBedCs, (ID3D11ClassInstance**)null, 0);
            _context.CSSetShaderResources(6, 4, srvs);
            _context.CSSetUnorderedAccessViews(0, 4, uavs, (uint*)null);
            _context.Dispatch(gx, gz, 1);
            UnbindAllCompute();
            _bedIsA = !_bedIsA;
        }
    }

    private void SampleProbesAndStepWitnesses()
    {
        MappedSubresource mapIn = default;
        SilkMarshal.ThrowHResult(_context.Map((ID3D11Resource*)_probePtsBuf.Handle, 0, Map.WriteDiscard, 0, &mapIn));
        Span<Vector4> pts = new(mapIn.PData, ProbeCount);
        _seaStar.FillProbePoints(pts.Slice(0, 6));
        for (int i = 6; i < ProbeCount; i++) pts[i] = Vector4.Zero;
        _context.Unmap((ID3D11Resource*)_probePtsBuf.Handle, 0);

        ref Grid2D bedCurr = ref (_bedIsA ? ref _bedA : ref _bedB);
        ref Grid2D watCurr = ref (_waterIsA ? ref _waterA : ref _waterB);
        ref Grid2D auxCurr = ref (_bedIsA ? ref _surfAuxA : ref _surfAuxB);

        ID3D11ShaderResourceView** srvs = stackalloc ID3D11ShaderResourceView*[5]
        {
            _solidCols.Srv.Handle, bedCurr.Srv.Handle, watCurr.Srv.Handle, auxCurr.Srv.Handle, _probePtsSrv.Handle
        };
        ID3D11UnorderedAccessView* pUav = _probeResUav.Handle;

        _context.CSSetShader(_sampleShoreProbesCs, (ID3D11ClassInstance**)null, 0);
        _context.CSSetShaderResources(6, 5, srvs);
        _context.CSSetUnorderedAccessViews(4, 1, &pUav, (uint*)null);
        _context.Dispatch(1, 1, 1);
        UnbindAllCompute();

        ComPtr<ID3D11Buffer> writeStage = _probeStageWriteA ? _probeStageA : _probeStageB;
        ComPtr<ID3D11Buffer> readStage  = _probeStageWriteA ? _probeStageB : _probeStageA;
        _context.CopyResource((ID3D11Resource*)writeStage.Handle, (ID3D11Resource*)_probeResBuf.Handle);

        if (_probeStageReady)
        {
            const uint D3D11MapFlagDoNotWait = 0x100000u;
            MappedSubresource mapOut = default;
            int hr = _context.Map((ID3D11Resource*)readStage.Handle, 0, Map.Read, D3D11MapFlagDoNotWait, &mapOut);
            if (HResult.IndicatesSuccess(hr) && mapOut.PData is not null)
            {
                Vector4* src = (Vector4*)mapOut.PData;
                for (int i = 0; i < ProbeCount; i++) _latestProbes[i] = src[i];
                _context.Unmap((ID3D11Resource*)readStage.Handle, 0);
            }
        }
        _probeStageWriteA = !_probeStageWriteA;
        _probeStageReady = true;

        // 1. Always step the persistent starfish so its slow intertidal journey continues seamlessly!
        if (HasStarfish)
        {
            var activeObstacles = HasStaticMeshes ? _scene.Placed : Array.Empty<PlacedInstance>();
            _seaStar.Step(StepDt, _latestProbes.AsSpan(0, 6), activeObstacles);
        }

        // 2. Step coastal sea-chimes & backshore marker pennant
        if (HasChimeAndBanner)
        {
            Vector3 breeze = _curSwell.BreezeDir * _curSwell.BreezeSpeed;
            _chime.Step(StepDt, breeze, _curSwell.BreezeTurbulence,
                (tube, spd, pan) =>
                {
                    _totalChimeStrikes++;
                    _audio.Synth.TriggerStrike(tube, spd, pan);
                });
            _banner.Step(StepDt, _curSwell.BreezeDir, _curSwell.BreezeSpeed, _curSwell.BreezeTurbulence);
        }

        // 3. Aggregate 10 GPU shoreline audio transects into surf roar, backwash drawdown & foam fizz!
        float surfSum = 0f, backSum = 0f, foamSum = 0f, panWeighted = 0f;
        for (int i = 6; i < ProbeCount; i++)
        {
            Vector4 pr = _latestProbes[i];
            surfSum += pr.X;
            backSum += pr.Y;
            foamSum += pr.Z;
            panWeighted += pr.X * pr.W;
        }
        float surfBreak = Math.Clamp(surfSum * 0.42f, 0f, 1.5f);
        float backwash  = Math.Clamp(backSum * 0.65f, 0f, 1.5f);
        float foamFizz  = Math.Clamp(foamSum * 0.35f, 0f, 1.5f);
        float surfPan   = surfSum > 0.02f ? Math.Clamp((panWeighted / surfSum) * 0.45f, -0.6f, 0.6f) : -0.2f;

        _audio.Synth.SetShoreState(
            surfBreak,
            backwash,
            foamFizz,
            surfPan,
            _curSwell.BreezeSpeed,
            chimePresent: HasChimeAndBanner,
            enabled: _witnessMode != 3);
    }

    private void StepSeaSpray()
    {
        ref Grid2D bedCurr = ref (_bedIsA ? ref _bedA : ref _bedB);
        ref Grid2D watCurr = ref (_waterIsA ? ref _waterA : ref _waterB);

        ID3D11ShaderResourceView** srvs = stackalloc ID3D11ShaderResourceView*[2]
        {
            bedCurr.Srv.Handle, watCurr.Srv.Handle
        };
        ID3D11UnorderedAccessView* uav = _sprayUav.Handle;

        _context.CSSetShader(_sprayStepCs, (ID3D11ClassInstance**)null, 0);
        _context.CSSetShaderResources(7, 2, srvs);
        _context.CSSetUnorderedAccessViews(0, 1, &uav, (uint*)null);
        _context.Dispatch((SprayCount + 255) / 256, 1, 1);
        UnbindAllCompute();
    }

    private void RenderScene3D(GpuContext ctx)
    {
        UnbindAllPixelSrvs();
        ID3D11ShaderResourceView** nullVs14 = stackalloc ID3D11ShaderResourceView*[14];
        for (int i = 0; i < 14; i++) nullVs14[i] = null;
        _context.VSSetShaderResources(0, 14, nullVs14);

        // Build dynamic witness batches once up front: Chime+Staff (6), Cloth (7/8), Persistent Starfish (9)!
        _dynVerts.Clear();
        _dynIndices.Clear();

        if (HasChimeAndBanner)
        {
            _chime.AppendMesh(_dynVerts, _dynIndices);
            _banner.AppendStaffMesh(_dynVerts, _dynIndices);
        }
        int hardwareCount = _dynIndices.Count;

        if (HasChimeAndBanner)
            _banner.AppendClothMesh(_dynVerts, _dynIndices);
        int clothEnd = _dynIndices.Count;
        int clothCount = clothEnd - hardwareCount;

        if (HasStarfish)
            _seaStar.AppendMesh(_dynVerts, _dynIndices);
        int starCount = _dynIndices.Count - clothEnd;

        if (_dynVerts.Count > 0 && _dynVerts.Count <= MaxDynVerts && _dynIndices.Count <= MaxDynIndices)
        {
            var vSpan = CollectionsMarshal.AsSpan(_dynVerts);
            var iSpan = CollectionsMarshal.AsSpan(_dynIndices);

            MappedSubresource mv = default;
            SilkMarshal.ThrowHResult(_context.Map((ID3D11Resource*)_dynVb.Handle, 0, Map.WriteDiscard, 0, &mv));
            vSpan.CopyTo(new Span<GpuMeshVertex>(mv.PData, vSpan.Length));
            _context.Unmap((ID3D11Resource*)_dynVb.Handle, 0);

            MappedSubresource mi = default;
            SilkMarshal.ThrowHResult(_context.Map((ID3D11Resource*)_dynIb.Handle, 0, Map.WriteDiscard, 0, &mi));
            iSpan.CopyTo(new Span<uint>(mi.PData, iSpan.Length));
            _context.Unmap((ID3D11Resource*)_dynIb.Handle, 0);
        }
        else
        {
            hardwareCount = clothCount = starCount = 0;
        }

        uint stride = (uint)sizeof(GpuMeshVertex);
        uint offset = 0;

        ref Grid2D bedCurr = ref (_bedIsA ? ref _bedA : ref _bedB);
        ref Grid2D watCurr = ref (_waterIsA ? ref _waterA : ref _waterB);
        ref Grid2D auxCurr = ref (_bedIsA ? ref _surfAuxA : ref _surfAuxB);
        ID3D11ShaderResourceView* bedVsSrv = bedCurr.Srv.Handle;

        // 0. 1024x1024 Light-Space Shadow Map (sculptures, basalt polyhedra, chimes, pennant & starfish!)
        {
            SetViewport(ShadowMapSize, ShadowMapSize);
            float* clearShadow = stackalloc float[4] { 1f, 0f, 0f, 0f };
            _context.ClearRenderTargetView(_shadowRtv, clearShadow);
            _context.ClearDepthStencilView(_shadowDsv, (uint)ClearFlag.Depth, 1.0f, 0);

            ID3D11RenderTargetView* sRtv = _shadowRtv.Handle;
            _context.OMSetRenderTargets(1, &sRtv, _shadowDsv);
            _context.OMSetDepthStencilState(_depthWrite, 0);
            _context.OMSetBlendState((ID3D11BlendState*)null, (float*)null, 0xffffffff);
            _context.RSSetState(_rasterNoCull);
            _context.IASetInputLayout(_meshLayout);
            _context.IASetPrimitiveTopology(D3DPrimitiveTopology.D3D11PrimitiveTopologyTrianglelist);
            _context.VSSetShaderResources(7, 1, &bedVsSrv);
            _context.VSSetShader(_shadowVs, (ID3D11ClassInstance**)null, 0);
            _context.PSSetShader(_shadowPs, (ID3D11ClassInstance**)null, 0);

            DrawAllMeshBatches(ctx, stride, offset, hardwareCount, clothCount, clothEnd, starCount);
            _context.OMSetRenderTargets(0, (ID3D11RenderTargetView**)null, (ID3D11DepthStencilView*)null);
        }

        SetViewport(ctx.Width, ctx.Height);
        float* black = stackalloc float[4] { 0f, 0f, 0f, 1f };
        float* farDist = stackalloc float[4] { 1e6f, 1e6f, 1e6f, 1e6f };
        _context.ClearRenderTargetView(_sceneRtv, black);
        _context.ClearRenderTargetView(_meshDistRtv, farDist);
        _context.ClearDepthStencilView(_depthDsv, (uint)ClearFlag.Depth, 1.0f, 0);

        // 1. Opaque Pass: Sculptures, Basalt Solids & Persistent Starfish/Witnesses (with capillary wet-stone & caustics!)
        {
            ID3D11RenderTargetView** rtvs = stackalloc ID3D11RenderTargetView*[2] { _sceneRtv.Handle, _meshDistRtv.Handle };
            _context.OMSetRenderTargets(2, rtvs, _depthDsv);
            _context.OMSetDepthStencilState(_depthWrite, 0);
            _context.OMSetBlendState((ID3D11BlendState*)null, (float*)null, 0xffffffff);
            _context.RSSetState(_rasterNoCull);

            ID3D11ShaderResourceView** psSrvs = stackalloc ID3D11ShaderResourceView*[12]
            {
                null, null, null, null, null, null,
                _solidCols.Srv.Handle, bedCurr.Srv.Handle, watCurr.Srv.Handle, auxCurr.Srv.Handle,
                null, _shadowSrv.Handle
            };
            _context.VSSetShaderResources(7, 1, &bedVsSrv);
            _context.PSSetShaderResources(0, 12, psSrvs);

            _context.IASetInputLayout(_meshLayout);
            _context.IASetPrimitiveTopology(D3DPrimitiveTopology.D3D11PrimitiveTopologyTrianglelist);
            _context.VSSetShader(_meshVs, (ID3D11ClassInstance**)null, 0);
            _context.PSSetShader(_meshPs, (ID3D11ClassInstance**)null, 0);

            DrawAllMeshBatches(ctx, stride, offset, hardwareCount, clothCount, clothEnd, starCount);
            _context.VSSetShaderResources(0, 14, nullVs14);
            UnbindAllPixelSrvs();
        }

        // Snapshot opaque mesh color so water refracts submerged starfish/plinths & wet sand reflects statues!
        _context.CopyResource((ID3D11Resource*)_meshColorCopyTex.Handle, (ID3D11Resource*)_sceneTex.Handle);

        // 2. Foreshore Sand & Refractive/Reflective Surf Raymarcher (writes Scene HDR + SV_Depth!)
        {
            ID3D11RenderTargetView* sceneRtv = _sceneRtv.Handle;
            _context.OMSetRenderTargets(1, &sceneRtv, _depthDsv);
            _context.OMSetDepthStencilState(_depthWrite, 0);
            _context.OMSetBlendState((ID3D11BlendState*)null, (float*)null, 0xffffffff);

            ID3D11ShaderResourceView** psSrvs = stackalloc ID3D11ShaderResourceView*[15]
            {
                null, null, null, null, null, null,
                _solidCols.Srv.Handle, bedCurr.Srv.Handle, watCurr.Srv.Handle, auxCurr.Srv.Handle,
                null, _shadowSrv.Handle, null, _meshDistSrv.Handle, _meshColorCopySrv.Handle
            };
            _context.PSSetShaderResources(0, 15, psSrvs);

            _context.IASetInputLayout((ID3D11InputLayout*)null);
            _context.IASetPrimitiveTopology(D3DPrimitiveTopology.D3D11PrimitiveTopologyTrianglelist);
            _context.VSSetShader(_fullscreenVs, (ID3D11ClassInstance**)null, 0);
            _context.PSSetShader(_shoreWaterRayPs, (ID3D11ClassInstance**)null, 0);
            _context.Draw(3, 0);
            UnbindAllPixelSrvs();
        }

        // 3. Forward Vitrine Wireframe & Ballistic Sea-Spray Spindrift
        {
            ID3D11RenderTargetView* sceneRtv = _sceneRtv.Handle;
            _context.OMSetRenderTargets(1, &sceneRtv, _depthDsv);
            _context.OMSetDepthStencilState(_depthReadOnly, 0);
            _context.OMSetBlendState(_alphaBlend, (float*)null, 0xffffffff);
            _context.IASetInputLayout((ID3D11InputLayout*)null);
            _context.IASetPrimitiveTopology(D3DPrimitiveTopology.D3D11PrimitiveTopologyTrianglelist);

            _context.VSSetShader(_boxVs, (ID3D11ClassInstance**)null, 0);
            _context.PSSetShader(_boxPs, (ID3D11ClassInstance**)null, 0);
            _context.Draw(12 * 6, 0);

            ID3D11ShaderResourceView** vsSrvs = stackalloc ID3D11ShaderResourceView*[2]
            {
                _shadowSrv.Handle, _spraySrv.Handle
            };
            _context.VSSetShaderResources(11, 2, vsSrvs);
            _context.VSSetShader(_sprayVs, (ID3D11ClassInstance**)null, 0);
            _context.PSSetShader(_sprayPs, (ID3D11ClassInstance**)null, 0);
            _context.Draw(SprayCount * 6, 0);

            _context.VSSetShaderResources(0, 14, nullVs14);
        }

        UnbindAllPixelSrvs();
    }

    private void DrawAllMeshBatches(GpuContext ctx, uint stride, uint offset, int hardwareCount, int clothCount, int clothEnd, int starCount)
    {
        for (int i = 0; HasStaticMeshes && i < _scene.Placed.Count; i++)
        {
            UpdateConstantBuffer(ctx, activeObj: (uint)i);
            var inst = _scene.Placed[i];
            ID3D11Buffer* vb = inst.Model.VertexBuffer.Handle;
            _context.IASetVertexBuffers(0, 1, &vb, &stride, &offset);
            _context.IASetIndexBuffer(inst.Model.IndexBuffer, Format.FormatR32Uint, 0);
            _context.DrawIndexed((uint)inst.Model.IndexCount, 0, 0);
        }

        if (hardwareCount > 0 || clothCount > 0 || starCount > 0)
        {
            ID3D11Buffer* dvb = _dynVb.Handle;
            _context.IASetVertexBuffers(0, 1, &dvb, &stride, &offset);
            _context.IASetIndexBuffer(_dynIb, Format.FormatR32Uint, 0);

            if (hardwareCount > 0)
            {
                UpdateConstantBuffer(ctx, activeObj: 6u);
                _context.DrawIndexed((uint)hardwareCount, 0, 0);
            }
            if (clothCount > 0)
            {
                uint clothObj = _banner.Style == ShoreBannerStyle.Vexillum ? 7u : 8u;
                UpdateConstantBuffer(ctx, activeObj: clothObj);
                _context.DrawIndexed((uint)clothCount, (uint)hardwareCount, 0);
            }
            if (starCount > 0)
            {
                UpdateConstantBuffer(ctx, activeObj: 9u);
                _context.DrawIndexed((uint)starCount, (uint)clothEnd, 0);
            }
        }
    }

    private void RenderPostProcess(GpuContext ctx)
    {
        _context.OMSetDepthStencilState(_depthDisabled, 0);
        _context.OMSetBlendState((ID3D11BlendState*)null, (float*)null, 0xffffffff);
        _context.IASetInputLayout((ID3D11InputLayout*)null);
        _context.IASetPrimitiveTopology(D3DPrimitiveTopology.D3D11PrimitiveTopologyTrianglelist);
        _context.VSSetShader(_fullscreenVs, (ID3D11ClassInstance**)null, 0);

        SetViewport(_bloomW, _bloomH);
        DrawFullscreenPass(_bloomRtvA, _brightPs, _sceneSrv.Handle, null);
        DrawFullscreenPass(_bloomRtvB, _blurHPs, _bloomSrvA.Handle, null);
        DrawFullscreenPass(_bloomRtvA, _blurVPs, _bloomSrvB.Handle, null);

        SetViewport(ctx.Width, ctx.Height);
        DrawFullscreenPass(ctx.BackbufferRtv, _tonemapPs, _sceneSrv.Handle, _bloomSrvA.Handle);
    }

    private void DrawFullscreenPass(
        ComPtr<ID3D11RenderTargetView> rtv,
        ComPtr<ID3D11PixelShader> ps,
        ID3D11ShaderResourceView* srv0,
        ID3D11ShaderResourceView* srv1)
    {
        ID3D11RenderTargetView* pRtv = rtv.Handle;
        _context.OMSetRenderTargets(1, &pRtv, (ID3D11DepthStencilView*)null);
        ID3D11ShaderResourceView** srvs = stackalloc ID3D11ShaderResourceView*[2] { srv0, srv1 };
        _context.PSSetShaderResources(0, 2, srvs);
        _context.PSSetShader(ps, (ID3D11ClassInstance**)null, 0);
        _context.Draw(3, 0);
        UnbindAllPixelSrvs();
    }

    private float ComputeLightArc()
    {
        return _phase switch
        {
            TableauPhase.FadeIn => 0f,
            TableauPhase.Living => _cycleMode == 2
                ? (0.48f - 0.48f * MathF.Cos((float)(_sceneAge * 2.0 * Math.PI / 96.0)))
                : (0.68f * Math.Clamp(_phaseTimer / (_cycleMode == 1 ? 18.0f : 58.0f), 0f, 1f)),
            TableauPhase.KingTideWash => 0.68f + 0.24f * Math.Clamp((0.96f - _washoutCutY) / 1.00f, 0f, 1f),
            _ => 0.96f,
        };
    }

    private void UpdateConstantBuffer(GpuContext ctx, uint activeObj)
    {
        Vector3 target = new(0.0f, 0.28f, 0.0f);
        float cp = MathF.Cos(_camPitch), sp = MathF.Sin(_camPitch);
        float cy = MathF.Cos(_camYaw), sy = MathF.Sin(_camYaw);
        Vector3 camPos = target + new Vector3(cp * sy, sp, -cp * cy) * _camDist;

        float aspect = (float)Math.Max(1, ctx.Width) / Math.Max(1, ctx.Height);
        BuildCameraMatrices(camPos, target, Vector3.UnitY, 36f * MathF.PI / 180f, aspect, 0.15f, 20.0f,
            out Matrix4x4 viewProj, out Matrix4x4 invViewProj);

        float lightArc = ComputeLightArc();
        float elev = (43.0f - 17.5f * lightArc) * (MathF.PI / 180f);
        float azim = -2.50f + 0.46f * lightArc;
        Vector3 keyLight = Vector3.Normalize(new Vector3(
            MathF.Cos(elev) * MathF.Cos(azim),
            MathF.Sin(elev),
            MathF.Cos(elev) * MathF.Sin(azim)));

        Vector3 coolMorning = new(1.00f, 1.00f, 1.03f);
        Vector3 midDay      = new(1.05f, 0.99f, 0.92f);
        Vector3 lateAmber   = new(1.16f, 0.89f, 0.68f);
        Vector3 keyColor = lightArc < 0.55f
            ? Vector3.Lerp(coolMorning, midDay, lightArc / 0.55f)
            : Vector3.Lerp(midDay, lateAmber, (lightArc - 0.55f) / 0.45f);

        Vector3 lightTarget = new(0.0f, 0.44f, 0.0f);
        Vector3 lightEye = lightTarget + keyLight * 3.1f;
        Matrix4x4 lightViewProj = BuildOrthoMatrix(lightEye, lightTarget, Vector3.UnitY, 3.80f, 2.80f, 0.8f, 5.4f);

        var p = new ShoreParams
        {
            ViewProj = viewProj,
            InvViewProj = invViewProj,
            LightViewProj = lightViewProj,
            Resolution = new Vector2(ctx.Width, ctx.Height),
            Time = (float)_simTime,
            Dt = StepDt,
            CameraPos = camPos,
            Exposure = _exposure,
            KeyLightDir = keyLight,
            SubDt = StepDt / WaterSubsteps,
            BreezeDir = _curSwell.BreezeDir,
            BreezeSpeed = _curSwell.BreezeSpeed,
            PlacedCount = (uint)_scene.Placed.Count,
            ActiveObj = activeObj,
            Palette = (uint)_palette,
            Reading = (uint)_reading,
            SeaLevel = _curSwell.SeaLevel,
            FoamAmount = _foamAmount,
            ScourStrength = _scourStrength * _curSwell.ScourBoost,
            Seed = _seed * 1.37f,
            FrameIndex = _frameIndex,
            SprayCount = SprayCount,
            StarWetness = _seaStar.Wetness,
            SceneFade = _sceneFade,
            WaveTrain0 = _curSwell.WaveTrain0,
            WaveTrain1 = _curSwell.WaveTrain1,
            WashoutParams = new Vector4(_washoutCutY, _prevWashoutCutY, _ebbSweep, _kingTideSurge),
            KeyColorAndArc = new Vector4(keyColor, lightArc),
        };

        PlacedObjectGpu* dst = &p.Obj0;
        for (int i = 0; i < LittoralScene.MaxPlaced; i++)
        {
            if (i < _scene.Placed.Count)
            {
                var inst = _scene.Placed[i];
                var a = inst.Model.Asset;
                Vector3 span = Vector3.Max(a.SdfMax - a.SdfMin, new Vector3(1e-4f));
                dst[i] = new PlacedObjectGpu
                {
                    World = inst.World,
                    InvWorld = inst.InvWorld,
                    SdfMinAndScale = new Vector4(a.SdfMin, inst.Scale),
                    SdfInvSpanAndMat = new Vector4(1f / span.X, 1f / span.Y, 1f / span.Z, inst.MaterialKind),
                };
            }
            else
            {
                dst[i] = new PlacedObjectGpu
                {
                    World = Matrix4x4.Identity,
                    InvWorld = Matrix4x4.Identity,
                    SdfMinAndScale = new Vector4(0, 0, 0, 1),
                    SdfInvSpanAndMat = new Vector4(1, 1, 1, 0),
                };
            }
        }

        MappedSubresource mapped = default;
        SilkMarshal.ThrowHResult(_context.Map((ID3D11Resource*)_cb.Handle, 0, Map.WriteDiscard, 0, &mapped));
        *(ShoreParams*)mapped.PData = p;
        _context.Unmap((ID3D11Resource*)_cb.Handle, 0);
    }

    private void BindConstantBufferAllStages()
    {
        ID3D11Buffer* cb = _cb.Handle;
        _context.CSSetConstantBuffers(0, 1, &cb);
        _context.VSSetConstantBuffers(0, 1, &cb);
        _context.PSSetConstantBuffers(0, 1, &cb);
    }

    private static void BuildCameraMatrices(
        Vector3 eye, Vector3 target, Vector3 up,
        float fovY, float aspect, float zn, float zf,
        out Matrix4x4 viewProj, out Matrix4x4 invViewProj)
    {
        Vector3 zAxis = Vector3.Normalize(target - eye);
        Vector3 xAxis = Vector3.Normalize(Vector3.Cross(up, zAxis));
        Vector3 yAxis = Vector3.Cross(zAxis, xAxis);

        var view = new Matrix4x4(
            xAxis.X, yAxis.X, zAxis.X, 0f,
            xAxis.Y, yAxis.Y, zAxis.Y, 0f,
            xAxis.Z, yAxis.Z, zAxis.Z, 0f,
            -Vector3.Dot(xAxis, eye), -Vector3.Dot(yAxis, eye), -Vector3.Dot(zAxis, eye), 1f);

        float yScale = 1f / MathF.Tan(fovY * 0.5f);
        float xScale = yScale / aspect;
        float q = zf / (zf - zn);

        var proj = new Matrix4x4(
            xScale, 0f, 0f, 0f,
            0f, yScale, 0f, 0f,
            0f, 0f, q, 1f,
            0f, 0f, -q * zn, 0f);

        viewProj = view * proj;
        if (!Matrix4x4.Invert(viewProj, out invViewProj))
            invViewProj = Matrix4x4.Identity;
    }

    private static Matrix4x4 BuildOrthoMatrix(Vector3 eye, Vector3 target, Vector3 up, float width, float height, float zn, float zf)
    {
        Vector3 zAxis = Vector3.Normalize(target - eye);
        Vector3 xAxis = Vector3.Normalize(Vector3.Cross(up, zAxis));
        Vector3 yAxis = Vector3.Cross(zAxis, xAxis);

        var view = new Matrix4x4(
            xAxis.X, yAxis.X, zAxis.X, 0f,
            xAxis.Y, yAxis.Y, zAxis.Y, 0f,
            xAxis.Z, yAxis.Z, zAxis.Z, 0f,
            -Vector3.Dot(xAxis, eye), -Vector3.Dot(yAxis, eye), -Vector3.Dot(zAxis, eye), 1f);

        float invZ = 1f / (zf - zn);
        var proj = new Matrix4x4(
            2f / width, 0f, 0f, 0f,
            0f, 2f / height, 0f, 0f,
            0f, 0f, invZ, 0f,
            0f, 0f, -zn * invZ, 1f);
        return view * proj;
    }

    private void SetViewport(int w, int h)
    {
        var vp = new Viewport(0, 0, w, h, 0f, 1f);
        _context.RSSetViewports(1, &vp);
    }

    private void UnbindAllCompute()
    {
        ID3D11UnorderedAccessView** nullUavs = stackalloc ID3D11UnorderedAccessView*[8] { null, null, null, null, null, null, null, null };
        ID3D11ShaderResourceView** nullSrvs = stackalloc ID3D11ShaderResourceView*[16];
        for (int i = 0; i < 16; i++) nullSrvs[i] = null;
        _context.CSSetUnorderedAccessViews(0, 8, nullUavs, (uint*)null);
        _context.CSSetShaderResources(0, 16, nullSrvs);
    }

    private void UnbindAllPixelSrvs()
    {
        ID3D11ShaderResourceView** nullSrvs = stackalloc ID3D11ShaderResourceView*[16];
        for (int i = 0; i < 16; i++) nullSrvs[i] = null;
        _context.PSSetShaderResources(0, 16, nullSrvs);
    }

    private void DisposeSizedResources()
    {
        _sceneSrv.Dispose(); _sceneSrv = default;
        _sceneRtv.Dispose(); _sceneRtv = default;
        _sceneTex.Dispose(); _sceneTex = default;

        _meshColorCopySrv.Dispose(); _meshColorCopySrv = default;
        _meshColorCopyTex.Dispose(); _meshColorCopyTex = default;

        _meshDistSrv.Dispose(); _meshDistSrv = default;
        _meshDistRtv.Dispose(); _meshDistRtv = default;
        _meshDistTex.Dispose(); _meshDistTex = default;

        _depthDsv.Dispose(); _depthDsv = default;
        _depthTex.Dispose(); _depthTex = default;

        _bloomSrvA.Dispose(); _bloomSrvA = default;
        _bloomRtvA.Dispose(); _bloomRtvA = default;
        _bloomTexA.Dispose(); _bloomTexA = default;

        _bloomSrvB.Dispose(); _bloomSrvB = default;
        _bloomRtvB.Dispose(); _bloomRtvB = default;
        _bloomTexB.Dispose(); _bloomTexB = default;
    }

    public void Dispose()
    {
        _audio.Dispose();
        DisposeSizedResources();

        _solidCols.Dispose();
        _bedA.Dispose(); _bedB.Dispose();
        _waterA.Dispose(); _waterB.Dispose();
        _surfAuxA.Dispose(); _surfAuxB.Dispose();

        _shadowSrv.Dispose(); _shadowRtv.Dispose(); _shadowTex.Dispose();
        _shadowDsv.Dispose(); _shadowDepthTex.Dispose();

        _spraySrv.Dispose(); _sprayUav.Dispose(); _sprayBuf.Dispose();
        _probePtsSrv.Dispose(); _probePtsBuf.Dispose();
        _probeResUav.Dispose(); _probeResBuf.Dispose();
        _probeStageA.Dispose(); _probeStageB.Dispose();
        _dynVb.Dispose(); _dynIb.Dispose();

        _cb.Dispose();
        _linearClamp.Dispose();
        _rasterNoCull.Dispose();
        _depthWrite.Dispose(); _depthReadOnly.Dispose(); _depthDisabled.Dispose();
        _alphaBlend.Dispose();
        _meshLayout.Dispose();

        _bakeSolidColsCs.Dispose();
        _initShoreCs.Dispose();
        _waterStepCs.Dispose();
        _surfAndBedCs.Dispose();
        _sampleShoreProbesCs.Dispose();
        _sprayInitCs.Dispose();
        _sprayStepCs.Dispose();

        _meshVs.Dispose(); _meshPs.Dispose();
        _shadowVs.Dispose(); _shadowPs.Dispose();
        _fullscreenVs.Dispose(); _shoreWaterRayPs.Dispose();
        _sprayVs.Dispose(); _sprayPs.Dispose();
        _boxVs.Dispose(); _boxPs.Dispose();
        _brightPs.Dispose(); _blurHPs.Dispose(); _blurVPs.Dispose(); _tonemapPs.Dispose();

        _scene.Dispose();
    }
}
