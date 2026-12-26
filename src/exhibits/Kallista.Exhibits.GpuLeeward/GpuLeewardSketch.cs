using System.Numerics;
using System.Runtime.InteropServices;
using Kallista.Canvas;
using Kallista.Gpu;
using Silk.NET.Core.Native;
using Silk.NET.Direct3D11;
using Silk.NET.DXGI;

namespace Kallista.Exhibits.GpuLeeward;

/// <summary>
/// Leeward — what the wind puts down.
///
/// An artificial wind-tunnel vitrine floating in black space, framed only by twelve
/// hair-thin medium-gray border lines. Inside it sit randomly placed 3-D forms —
/// procedural Platonic solids alongside scanned museum sculptures (Julius Caesar,
/// Rodin's The Thinker, Saint Louis's Striding Eagle, Socrates &amp; Seneca, Florence's
/// Medici Horse Head).
///
/// A 3-D immersed-boundary Navier-Stokes fluid solver blows variable, gusting wind
/// through the volume with vorticity confinement and sparse contour filaments. Sand
/// enters on the wind, saltates across hard surfaces, falls out where the flow slows
/// in leeward wakes and concave recesses, and piles into 3-D drifts governed by
/// hysteretic angle-of-repose avalanches that reshape the wind in turn.
/// </summary>
public sealed unsafe class GpuLeewardSketch : IGpuSketch, IConfigurableSketch, IPointerSketch
{
    private const int GX = 160;
    private const int GY = 80;
    private const int GZ = 128;

    private const int GrainCount = 131_072;
    private const int ContourCount = 64;
    private const int ContourLen = 44;
    private const float StepDt = 0.016f;
    private const int JacobiIters = 14;

    private static readonly string[] PaletteNames = { "Silica & Marble", "Ochre & Slate", "Volcanic Basalt", "Bone & Ash" };
    private static readonly string[] WeatherNames = { "Living World", "Squall & Scour", "Calm & Gusts", "Steady Tunnel" };
    private static readonly string[] WitnessNames = { "Both", "Chime", "Flag", "None" };
    private static readonly string[] ReadingNames = { "Vitrine", "Wind Shear", "Avalanche" };
    private static readonly string[] CameraNames = { "Slow Orbit", "Three-Quarter", "Crosswind", "High Study" };

    public string Title => "Kallista · Leeward";
    public bool EnableLiveAudio { get; init; } = true;

    internal string WeatherSummary =>
        $"{_weather.CurrentRegime} spd={_curWeather.EffectiveWindSpeed:0.00} yaw={MathF.Atan2(_curWeather.WindDir.Z, _curWeather.WindDir.X) * 180f / MathF.PI:+0.0;-0.0}° turb={_curWeather.Turbulence:0.00} extSand={_curWeather.ExternalSandMult:0.00} scour={_curWeather.ScourIntensity:0.00} strikes={_totalChimeStrikes}";

    private int _ensemble;
    private int _palette;
    private int _weatherMode;
    private int _witnessMode; // 0=Both, 1=Chime, 2=Flag, 3=None
    private int _reading;
    private int _cameraMode;
    private int _seed = 1;
    private int _totalChimeStrikes;

    private float _windSpeed = 1.95f;
    private float _gustiness = 0.78f;
    private float _sandRate = 1.25f;
    private float _contourAmt = 0.50f;
    private float _exposure = 1.08f;

    // Camera orbit state
    private float _camYaw = -0.62f;
    private float _camPitch = 0.34f;
    private float _camDist = 3.45f;
    private bool _dragging;
    private float _lastMx, _lastMy;
    private bool _userMovedCam;

    private bool _needReset = true;
    private double _simTime;
    private double _sceneAge;
    private uint _frameIndex;

    private readonly LeewardScene _scene = new();
    private readonly WeatherDirector _weather = new();
    private readonly WindChime _chime = new();
    private readonly WindBanner _banner = new();
    private readonly LeewardAudioOutput _audio = new();
    private readonly List<GpuMeshVertex> _dynVerts = new(4096);
    private readonly List<uint> _dynIndices = new(16384);
    private readonly Vector3[] _latestProbeVel = new Vector3[16];
    private WeatherSnapshot _curWeather;
    private Vector2 _prevailingRippleDir = new(1f, 0f);

    private ComPtr<ID3D11Device> _device;
    private ComPtr<ID3D11DeviceContext> _context;

    // Compute shaders
    private ComPtr<ID3D11ComputeShader> _bakeSolidSdfCs;
    private ComPtr<ID3D11ComputeShader> _fluidInitCs;
    private ComPtr<ID3D11ComputeShader> _fluidAdvectVortCs;
    private ComPtr<ID3D11ComputeShader> _fluidDivCs;
    private ComPtr<ID3D11ComputeShader> _fluidJacobiCs;
    private ComPtr<ID3D11ComputeShader> _fluidProjectCs;
    private ComPtr<ID3D11ComputeShader> _contourInitCs;
    private ComPtr<ID3D11ComputeShader> _contourStepCs;
    private ComPtr<ID3D11ComputeShader> _grainInitCs;
    private ComPtr<ID3D11ComputeShader> _grainStepCs;
    private ComPtr<ID3D11ComputeShader> _sandClearCs;
    private ComPtr<ID3D11ComputeShader> _sandColumnPackCs;
    private ComPtr<ID3D11ComputeShader> _sandSlumpFluxCs;
    private ComPtr<ID3D11ComputeShader> _sandApplyFluxCs;
    private ComPtr<ID3D11ComputeShader> _sandBuildSdfCs;
    private ComPtr<ID3D11ComputeShader> _sandSmoothSdfCs;
    private ComPtr<ID3D11ComputeShader> _sampleWindProbesCs;

    // Graphics shaders
    private ComPtr<ID3D11VertexShader> _meshVs;
    private ComPtr<ID3D11PixelShader> _meshPs;
    private ComPtr<ID3D11InputLayout> _meshLayout;
    private ComPtr<ID3D11VertexShader> _fullscreenVs;
    private ComPtr<ID3D11PixelShader> _sandRayPs;
    private ComPtr<ID3D11VertexShader> _grainVs;
    private ComPtr<ID3D11PixelShader> _grainPs;
    private ComPtr<ID3D11VertexShader> _contourVs;
    private ComPtr<ID3D11PixelShader> _contourPs;
    private ComPtr<ID3D11VertexShader> _boxVs;
    private ComPtr<ID3D11PixelShader> _boxPs;
    private ComPtr<ID3D11PixelShader> _brightPs;
    private ComPtr<ID3D11PixelShader> _blurHPs;
    private ComPtr<ID3D11PixelShader> _blurVPs;
    private ComPtr<ID3D11PixelShader> _tonemapPs;

    // Pipeline states
    private ComPtr<ID3D11Buffer> _cb;
    private ComPtr<ID3D11SamplerState> _linearClamp;
    private ComPtr<ID3D11RasterizerState> _rasterSolid;
    private ComPtr<ID3D11RasterizerState> _rasterNoCull;
    private ComPtr<ID3D11DepthStencilState> _depthWrite;
    private ComPtr<ID3D11DepthStencilState> _depthReadOnly;
    private ComPtr<ID3D11DepthStencilState> _depthDisabled;
    private ComPtr<ID3D11BlendState> _alphaBlend;

    // 3D simulation volumes
    private Volume3D _solidSdf;
    private Volume3D _velA, _velB;
    private Volume3D _div;
    private Volume3D _presA, _presB;
    private Volume3D _sandVolA, _sandVolB;
    private Volume3D _depositGrid;
    private Volume3D _erodeGrid;
    private Volume3D _fluxCard, _fluxDiag;
    private Volume3D _sandSdfRaw, _sandSdfSmooth;
    private bool _velIsA = true;
    private bool _presIsA = true;
    private bool _sandIsA = true;

    // Structured buffers for airborne sand & wind contours
    private ComPtr<ID3D11Buffer> _grainBuf;
    private ComPtr<ID3D11UnorderedAccessView> _grainUav;
    private ComPtr<ID3D11ShaderResourceView> _grainSrv;

    private ComPtr<ID3D11Buffer> _contourBuf;
    private ComPtr<ID3D11UnorderedAccessView> _contourUav;
    private ComPtr<ID3D11ShaderResourceView> _contourSrv;

    // 16-point 3D fluid velocity probe buffers (non-stalling double-buffered staging readback)
    private const int ProbeCount = 16;
    private const int MaxDynVerts = 8192;
    private const int MaxDynIndices = 24576;
    private ComPtr<ID3D11Buffer> _probePtsBuf;
    private ComPtr<ID3D11ShaderResourceView> _probePtsSrv;
    private ComPtr<ID3D11Buffer> _probeVelBuf;
    private ComPtr<ID3D11UnorderedAccessView> _probeVelUav;
    private ComPtr<ID3D11Buffer> _probeStageA, _probeStageB;
    private bool _probeStageWriteA = true;
    private bool _probeStageReady;

    // Dynamic vertex & index buffers for Wind-Chime & Cloth Banner
    private ComPtr<ID3D11Buffer> _dynVb;
    private ComPtr<ID3D11Buffer> _dynIb;

    // Screen-sized render targets
    private ComPtr<ID3D11Texture2D> _sceneTex;
    private ComPtr<ID3D11RenderTargetView> _sceneRtv;
    private ComPtr<ID3D11ShaderResourceView> _sceneSrv;

    private ComPtr<ID3D11Texture2D> _meshDistTex;
    private ComPtr<ID3D11RenderTargetView> _meshDistRtv;
    private ComPtr<ID3D11ShaderResourceView> _meshDistSrv;

    private ComPtr<ID3D11Texture2D> _depthTex;
    private ComPtr<ID3D11DepthStencilView> _depthDsv;

    private ComPtr<ID3D11Texture2D> _bloomTexA, _bloomTexB;
    private ComPtr<ID3D11RenderTargetView> _bloomRtvA, _bloomRtvB;
    private ComPtr<ID3D11ShaderResourceView> _bloomSrvA, _bloomSrvB;
    private int _bloomW, _bloomH;

    private struct Volume3D
    {
        public ComPtr<ID3D11Texture3D> Tex;
        public ComPtr<ID3D11ShaderResourceView> Srv;
        public ComPtr<ID3D11UnorderedAccessView> Uav;

        public void Dispose()
        {
            Uav.Dispose(); Srv.Dispose(); Tex.Dispose();
            Uav = default; Srv = default; Tex = default;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SimParams
    {
        public Matrix4x4 ViewProj;
        public Matrix4x4 InvViewProj;

        public Vector2 Resolution;
        public float Time;
        public float Dt;

        public Vector3 CameraPos;
        public float Exposure;

        public Vector3 WindDir;
        public float WindSpeed;

        public Vector3 KeyLightDir;
        public float Turbulence;

        public uint PlacedCount;
        public uint ActiveObj;
        public uint Palette;
        public uint Reading;

        public float SandRate;
        public float ContourAmount;
        public float ReposeStaticTan;
        public float ReposeDynamicTan;

        public float VorticityConf;
        public float BloomStrength;
        public float BloomThreshold;
        public float Seed;

        public uint FrameIndex;
        public uint GrainCount;
        public uint ContourCount;
        public uint ContourLen;

        public Vector4 GustJet0;
        public Vector4 GustJet1;
        public Vector4 SandPlume0;
        public Vector4 SandPlume1;
        public Vector4 WeatherExtra; // .x = ScourIntensity, .y = BaseWindSpeed, .zw = prevailing ripple XZ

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
            Choices = LeewardScene.EnsembleNames,
            DefaultIndex = 0,
            OnSelected = i => { _ensemble = i; _seed++; _needReset = true; }
        },
        new SketchOption
        {
            Name = "Weather",
            Choices = WeatherNames,
            DefaultIndex = 0,
            OnSelected = i => _weatherMode = i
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
            OnSelected = i => _palette = i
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
        new SketchSlider { Name = "Wind",     Min = 0.4, Max = 3.2, Default = 1.95, Format = "0.00", OnChanged = v => _windSpeed = (float)v },
        new SketchSlider { Name = "Gusts",    Min = 0.0, Max = 1.0, Default = 0.78, Format = "0.00", OnChanged = v => _gustiness = (float)v },
        new SketchSlider { Name = "Sand",     Min = 0.0, Max = 2.5, Default = 1.25, Format = "0.00", OnChanged = v => _sandRate = (float)v },
        new SketchSlider { Name = "Contours", Min = 0.0, Max = 1.0, Default = 0.50, Format = "0.00", OnChanged = v => _contourAmt = (float)v },
        new SketchSlider { Name = "Exposure", Min = 0.5, Max = 2.2, Default = 1.08, Format = "0.00", OnChanged = v => _exposure = (float)v },
    };

    public void SetSeed(int seed)
    {
        _seed = seed;
        _needReset = true;
    }

    public void SetCameraAngles(float yawRad, float pitchRad, float dist = 3.45f)
    {
        _camYaw = yawRad;
        _camPitch = pitchRad;
        _camDist = dist;
        _userMovedCam = true;
    }

    private void ApplyCameraPreset(int mode)
    {
        switch (mode)
        {
            case 1: // Three-Quarter
                _camYaw = -0.66f; _camPitch = 0.34f; _camDist = 3.40f;
                break;
            case 2: // Crosswind profile (looking perpendicular to wind along +Z -> -Z)
                _camYaw = 0.0f; _camPitch = 0.16f; _camDist = 3.35f;
                break;
            case 3: // High Study (elevated architectural view)
                _camYaw = -0.52f; _camPitch = 0.68f; _camDist = 3.65f;
                break;
            default:
                _camYaw = -0.64f; _camPitch = 0.33f; _camDist = 3.45f;
                break;
        }
    }

    public void PointerDown(float x, float y, int width, int height)
    {
        _dragging = true;
        _lastMx = x;
        _lastMy = y;
    }

    public void PointerDrag(float x, float y, int width, int height)
    {
        if (!_dragging) return;
        float dx = (x - _lastMx) / MathF.Max(1f, width);
        float dy = (y - _lastMy) / MathF.Max(1f, height);
        _lastMx = x;
        _lastMy = y;

        _camYaw += dx * 3.8f;
        _camPitch = Math.Clamp(_camPitch + dy * 2.4f, 0.04f, 1.32f);
        _userMovedCam = true;
    }

    public void PointerUp() => _dragging = false;

    public void Initialize(GpuContext ctx)
    {
        _device = ctx.Device;
        _context = ctx.Context;

        _scene.Initialize(_device);
        CompileShaders(ctx);
        CreateStatesAndBuffers();
        CreateSimulationVolumes();
        CreateSizedResources(ctx);

        if (EnableLiveAudio)
            _audio.StartLive();
    }

    public void Resize(GpuContext ctx) => CreateSizedResources(ctx);

    private void CompileShaders(GpuContext ctx)
    {
        string src = LeewardShaders.Source;

        _bakeSolidSdfCs   = MakeCs(ctx, src, "BakeSolidSdfCS");
        _fluidInitCs      = MakeCs(ctx, src, "FluidInitCS");
        _fluidAdvectVortCs= MakeCs(ctx, src, "FluidAdvectVortCS");
        _fluidDivCs       = MakeCs(ctx, src, "FluidDivCS");
        _fluidJacobiCs    = MakeCs(ctx, src, "FluidJacobiCS");
        _fluidProjectCs   = MakeCs(ctx, src, "FluidProjectCS");
        _contourInitCs    = MakeCs(ctx, src, "ContourInitCS");
        _contourStepCs    = MakeCs(ctx, src, "ContourStepCS");
        _grainInitCs      = MakeCs(ctx, src, "GrainInitCS");
        _grainStepCs      = MakeCs(ctx, src, "GrainStepCS");
        _sandClearCs      = MakeCs(ctx, src, "SandClearCS");
        _sandColumnPackCs = MakeCs(ctx, src, "SandColumnPackCS");
        _sandSlumpFluxCs  = MakeCs(ctx, src, "SandSlumpFluxCS");
        _sandApplyFluxCs  = MakeCs(ctx, src, "SandApplyFluxCS");
        _sandBuildSdfCs      = MakeCs(ctx, src, "SandBuildSdfCS");
        _sandSmoothSdfCs     = MakeCs(ctx, src, "SandSmoothSdfCS");
        _sampleWindProbesCs  = MakeCs(ctx, src, "SampleWindProbesCS");

        byte[] meshVsBytes = ctx.Compile(src, "MeshVS", "vs_5_0", "leeward");
        fixed (byte* p = meshVsBytes)
            SilkMarshal.ThrowHResult(_device.CreateVertexShader(p, (nuint)meshVsBytes.Length, (ID3D11ClassLinkage*)null, _meshVs.GetAddressOf()));

        // Input layout for GpuMeshVertex: POSITION (float3), TEXCOORD0 (float), NORMAL (float3), TEXCOORD1 (float)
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

        _fullscreenVs = MakeVs(ctx, src, "FullscreenVS");
        _grainVs      = MakeVs(ctx, src, "GrainVS");
        _contourVs    = MakeVs(ctx, src, "ContourVS");
        _boxVs        = MakeVs(ctx, src, "BoxVS");

        _meshPs    = MakePs(ctx, src, "MeshPS");
        _sandRayPs = MakePs(ctx, src, "SandRayPS");
        _grainPs   = MakePs(ctx, src, "GrainPS");
        _contourPs = MakePs(ctx, src, "ContourPS");
        _boxPs     = MakePs(ctx, src, "BoxPS");
        _brightPs  = MakePs(ctx, src, "BrightPS");
        _blurHPs   = MakePs(ctx, src, "BlurHPS");
        _blurVPs   = MakePs(ctx, src, "BlurVPS");
        _tonemapPs = MakePs(ctx, src, "TonemapPS");
    }

    private ComPtr<ID3D11ComputeShader> MakeCs(GpuContext ctx, string src, string entry)
    {
        byte[] code = ctx.Compile(src, entry, "cs_5_0", "leeward");
        ComPtr<ID3D11ComputeShader> s = default;
        fixed (byte* p = code)
            SilkMarshal.ThrowHResult(_device.CreateComputeShader(p, (nuint)code.Length, (ID3D11ClassLinkage*)null, s.GetAddressOf()));
        return s;
    }

    private ComPtr<ID3D11VertexShader> MakeVs(GpuContext ctx, string src, string entry)
    {
        byte[] code = ctx.Compile(src, entry, "vs_5_0", "leeward");
        ComPtr<ID3D11VertexShader> s = default;
        fixed (byte* p = code)
            SilkMarshal.ThrowHResult(_device.CreateVertexShader(p, (nuint)code.Length, (ID3D11ClassLinkage*)null, s.GetAddressOf()));
        return s;
    }

    private ComPtr<ID3D11PixelShader> MakePs(GpuContext ctx, string src, string entry)
    {
        byte[] code = ctx.Compile(src, entry, "ps_5_0", "leeward");
        ComPtr<ID3D11PixelShader> s = default;
        fixed (byte* p = code)
            SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)code.Length, (ID3D11ClassLinkage*)null, s.GetAddressOf()));
        return s;
    }

    private void CreateStatesAndBuffers()
    {
        var cbDesc = new BufferDesc
        {
            ByteWidth = (uint)((sizeof(SimParams) + 15) & ~15),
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

        // Note: No backface cull on meshes so any thin statue shells or double-sided folds render cleanly
        var rsSolid = new RasterizerDesc
        {
            FillMode = FillMode.Solid,
            CullMode = CullMode.Back,
            FrontCounterClockwise = 1,
            DepthClipEnable = 1,
        };
        SilkMarshal.ThrowHResult(_device.CreateRasterizerState(&rsSolid, _rasterSolid.GetAddressOf()));

        var rsNoCull = rsSolid;
        rsNoCull.CullMode = CullMode.None;
        SilkMarshal.ThrowHResult(_device.CreateRasterizerState(&rsNoCull, _rasterNoCull.GetAddressOf()));

        var dsWrite = new DepthStencilDesc
        {
            DepthEnable = 1,
            DepthWriteMask = DepthWriteMask.All,
            DepthFunc = ComparisonFunc.LessEqual,
        };
        SilkMarshal.ThrowHResult(_device.CreateDepthStencilState(&dsWrite, _depthWrite.GetAddressOf()));

        var dsRead = dsWrite;
        dsRead.DepthWriteMask = DepthWriteMask.Zero;
        SilkMarshal.ThrowHResult(_device.CreateDepthStencilState(&dsRead, _depthReadOnly.GetAddressOf()));

        var dsOff = new DepthStencilDesc { DepthEnable = 0 };
        SilkMarshal.ThrowHResult(_device.CreateDepthStencilState(&dsOff, _depthDisabled.GetAddressOf()));

        var blend = new BlendDesc();
        blend.RenderTarget[0].BlendEnable = 1;
        blend.RenderTarget[0].SrcBlend = Blend.SrcAlpha;
        blend.RenderTarget[0].DestBlend = Blend.InvSrcAlpha;
        blend.RenderTarget[0].BlendOp = BlendOp.Add;
        blend.RenderTarget[0].SrcBlendAlpha = Blend.One;
        blend.RenderTarget[0].DestBlendAlpha = Blend.InvSrcAlpha;
        blend.RenderTarget[0].BlendOpAlpha = BlendOp.Add;
        blend.RenderTarget[0].RenderTargetWriteMask = (byte)ColorWriteEnable.All;
        SilkMarshal.ThrowHResult(_device.CreateBlendState(&blend, _alphaBlend.GetAddressOf()));

        // Structured buffers: Grains (32 bytes each) and Contours (16 bytes each)
        CreateStructuredBuffer(GrainCount, 32, out _grainBuf, out _grainSrv, out _grainUav);
        CreateStructuredBuffer(ContourCount * ContourLen, 16, out _contourBuf, out _contourSrv, out _contourUav);

        // 16-point 3D fluid velocity probe buffers (dynamic input SRV -> GPU UAV -> double-buffered staging)
        var probeInDesc = new BufferDesc
        {
            ByteWidth = ProbeCount * 16,
            Usage = Usage.Dynamic,
            BindFlags = (uint)BindFlag.ShaderResource,
            CPUAccessFlags = (uint)CpuAccessFlag.Write,
            MiscFlags = (uint)ResourceMiscFlag.BufferStructured,
            StructureByteStride = 16,
        };
        SilkMarshal.ThrowHResult(_device.CreateBuffer(&probeInDesc, (SubresourceData*)null, _probePtsBuf.GetAddressOf()));
        var pSrvDesc = new ShaderResourceViewDesc { Format = Format.FormatUnknown, ViewDimension = D3DSrvDimension.D3D11SrvDimensionBuffer };
        pSrvDesc.Anonymous.Buffer = new BufferSrv { FirstElement = 0, NumElements = ProbeCount };
        SilkMarshal.ThrowHResult(_device.CreateShaderResourceView((ID3D11Resource*)_probePtsBuf.Handle, &pSrvDesc, _probePtsSrv.GetAddressOf()));

        CreateStructuredBuffer(ProbeCount, 16, out _probeVelBuf, out var unusedProbeSrv, out _probeVelUav);
        unusedProbeSrv.Dispose();

        var stageDesc = new BufferDesc
        {
            ByteWidth = ProbeCount * 16,
            Usage = Usage.Staging,
            CPUAccessFlags = (uint)CpuAccessFlag.Read,
        };
        SilkMarshal.ThrowHResult(_device.CreateBuffer(&stageDesc, (SubresourceData*)null, _probeStageA.GetAddressOf()));
        SilkMarshal.ThrowHResult(_device.CreateBuffer(&stageDesc, (SubresourceData*)null, _probeStageB.GetAddressOf()));

        // Dynamic vertex & index buffers for Wind-Chime & Cloth Banner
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

    private void CreateSimulationVolumes()
    {
        _solidSdf      = CreateVol(Format.FormatR16Float);
        _velA          = CreateVol(Format.FormatR16G16B16A16Float);
        _velB          = CreateVol(Format.FormatR16G16B16A16Float);
        _div           = CreateVol(Format.FormatR16Float);
        _presA         = CreateVol(Format.FormatR16Float);
        _presB         = CreateVol(Format.FormatR16Float);
        _sandVolA      = CreateVol(Format.FormatR16G16Float);
        _sandVolB      = CreateVol(Format.FormatR16G16Float);
        _depositGrid   = CreateVol(Format.FormatR32Uint);
        _erodeGrid     = CreateVol(Format.FormatR32Uint);
        _fluxCard      = CreateVol(Format.FormatR16G16B16A16Float);
        _fluxDiag      = CreateVol(Format.FormatR16G16B16A16Float);
        _sandSdfRaw    = CreateVol(Format.FormatR16Float);
        _sandSdfSmooth = CreateVol(Format.FormatR16Float);
    }

    private Volume3D CreateVol(Format fmt)
    {
        var v = new Volume3D();
        var desc = new Texture3DDesc
        {
            Width = GX, Height = GY, Depth = GZ,
            MipLevels = 1,
            Format = fmt,
            Usage = Usage.Default,
            BindFlags = (uint)(BindFlag.ShaderResource | BindFlag.UnorderedAccess),
        };
        SilkMarshal.ThrowHResult(_device.CreateTexture3D(&desc, (SubresourceData*)null, v.Tex.GetAddressOf()));
        SilkMarshal.ThrowHResult(_device.CreateShaderResourceView((ID3D11Resource*)v.Tex.Handle, (ShaderResourceViewDesc*)null, v.Srv.GetAddressOf()));
        SilkMarshal.ThrowHResult(_device.CreateUnorderedAccessView((ID3D11Resource*)v.Tex.Handle, (UnorderedAccessViewDesc*)null, v.Uav.GetAddressOf()));
        return v;
    }

    private void CreateSizedResources(GpuContext ctx)
    {
        DisposeSizedResources();
        int w = Math.Max(1, ctx.Width);
        int h = Math.Max(1, ctx.Height);

        _sceneTex = CreateTex2D(w, h, Format.FormatR16G16B16A16Float, out _sceneRtv, out _sceneSrv);
        _meshDistTex = CreateTex2D(w, h, Format.FormatR32Float, out _meshDistRtv, out _meshDistSrv);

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

    public void Render(GpuContext ctx, FrameInfo frame)
    {
        _simTime += StepDt;
        _sceneAge += StepDt;
        _frameIndex++;

        if (_cameraMode == 0 && !_userMovedCam && !_dragging)
        {
            _camYaw = -0.64f + MathF.Sin((float)(_simTime * 0.055)) * 0.42f + (float)(_simTime * 0.018);
            _camPitch = 0.32f + MathF.Sin((float)(_simTime * 0.041)) * 0.07f;
        }

        ID3D11SamplerState* samp = _linearClamp.Handle;
        _context.CSSetSamplers(0, 1, &samp);
        _context.VSSetSamplers(0, 1, &samp);
        _context.PSSetSamplers(0, 1, &samp);

        if (_needReset)
        {
            ResetScene(ctx);
            _needReset = false;
        }

        _curWeather = _weather.Step(StepDt, _simTime, _windSpeed, _gustiness, _weatherMode);
        // Prevailing ripple axis slowly slews toward active wind direction when wind is strong enough to move grains
        if (_curWeather.EffectiveWindSpeed > 1.35f)
        {
            Vector2 w2 = Vector2.Normalize(new Vector2(_curWeather.WindDir.X, _curWeather.WindDir.Z) + new Vector2(1e-5f, 0f));
            _prevailingRippleDir = Vector2.Normalize(Vector2.Lerp(_prevailingRippleDir, w2, StepDt * 0.45f));
        }

        UpdateConstantBuffer(ctx, activeObj: 0, sandRamp: SmoothSandEntryRamp());
        BindConstantBufferAllStages();

        StepFluid();
        SampleAndStepWitnesses( !frame.DeltaSeconds.Equals(0.0) );
        StepContours();
        StepGrainsAndSand();

        RenderScene3D(ctx);
        RenderPostProcess(ctx);
    }

    internal LeewardSynth AudioSynth => _audio.Synth;

    private bool HasChime => _witnessMode == 0 || _witnessMode == 1;
    private bool HasBanner => _witnessMode == 0 || _witnessMode == 2;

    private void SampleAndStepWitnesses(bool _)
    {
        // 1. Upload 16 world probe positions (2 chime + 12 banner) & dispatch SampleWindProbesCS
        Span<Vector3> bannerPts = stackalloc Vector3[12];
        _banner.FillFluidProbePoints(bannerPts);

        MappedSubresource mapIn = default;
        SilkMarshal.ThrowHResult(_context.Map((ID3D11Resource*)_probePtsBuf.Handle, 0, Map.WriteDiscard, 0, &mapIn));
        Vector4* dstPts = (Vector4*)mapIn.PData;
        dstPts[0] = new Vector4(_chime.SailProbeWorldPos, 0f);
        dstPts[1] = new Vector4(_chime.RingProbeWorldPos, 0f);
        for (int i = 0; i < 12; i++)
            dstPts[2 + i] = new Vector4(bannerPts[i], 0f);
        dstPts[14] = Vector4.Zero;
        dstPts[15] = Vector4.Zero;
        _context.Unmap((ID3D11Resource*)_probePtsBuf.Handle, 0);

        ref Volume3D velCurr = ref (_velIsA ? ref _velA : ref _velB);
        ID3D11ShaderResourceView* velSrv = velCurr.Srv.Handle;
        ID3D11ShaderResourceView* ptsSrv = _probePtsSrv.Handle;
        ID3D11UnorderedAccessView* pUav = _probeVelUav.Handle;

        _context.CSSetShader(_sampleWindProbesCs, (ID3D11ClassInstance**)null, 0);
        _context.CSSetShaderResources(2, 1, &velSrv);
        _context.CSSetShaderResources(13, 1, &ptsSrv);
        _context.CSSetUnorderedAccessViews(6, 1, &pUav, (uint*)null);
        _context.Dispatch(1, 1, 1);

        ID3D11ShaderResourceView* nullSrv = null;
        ID3D11UnorderedAccessView* nullUav = null;
        _context.CSSetShaderResources(2, 1, &nullSrv);
        _context.CSSetShaderResources(13, 1, &nullSrv);
        _context.CSSetUnorderedAccessViews(6, 1, &nullUav, (uint*)null);

        // Double-buffered async staging readback (zero GPU stall via DoNotWait!)
        ComPtr<ID3D11Buffer> writeStage = _probeStageWriteA ? _probeStageA : _probeStageB;
        ComPtr<ID3D11Buffer> readStage  = _probeStageWriteA ? _probeStageB : _probeStageA;
        _context.CopyResource((ID3D11Resource*)writeStage.Handle, (ID3D11Resource*)_probeVelBuf.Handle);

        if (_probeStageReady)
        {
            const uint D3D11MapFlagDoNotWait = 0x100000u;
            MappedSubresource mapOut = default;
            int hr = _context.Map((ID3D11Resource*)readStage.Handle, 0, Map.Read, D3D11MapFlagDoNotWait, &mapOut);
            if (HResult.IndicatesSuccess(hr) && mapOut.PData is not null)
            {
                Vector4* srcVel = (Vector4*)mapOut.PData;
                for (int i = 0; i < ProbeCount; i++)
                    _latestProbeVel[i] = new Vector3(srcVel[i].X, srcVel[i].Y, srcVel[i].Z);
                _context.Unmap((ID3D11Resource*)readStage.Handle, 0);
            }
        }
        _probeStageWriteA = !_probeStageWriteA;
        _probeStageReady = true;

        // 2. Step Wind-Chime pendulum mechanics + modal strike synthesis
        if (HasChime)
        {
            _chime.Step(StepDt, _latestProbeVel[0], _latestProbeVel[1], _curWeather.Turbulence,
                (tube, impactSpd, pan) =>
                {
                    _totalChimeStrikes++;
                    _audio.Synth.TriggerStrike(tube, impactSpd, pan);
                });
        }

        // 3. Step XPBD Cloth Banner (Roman Vexillum or Minimalist Pennant)
        if (HasBanner)
        {
            ReadOnlySpan<Vector3> clothWind = _latestProbeVel.AsSpan(2, 12);
            _banner.Step(StepDt, clothWind, _curWeather.Turbulence);
        }

        // 4. Update subtle wind breath & silica grain whisper on the synthesizer
        float sandActivity = Math.Clamp(
            SmoothSandEntryRamp() * (_curWeather.ExternalSandMult * 0.7f + _curWeather.ScourIntensity * 0.55f) * (_sandRate / 1.25f),
            0f, 1.5f);
        _audio.Synth.SetAtmosphere(
            _curWeather.EffectiveWindSpeed,
            _curWeather.Turbulence,
            sandActivity,
            enabled: _witnessMode != 3);
    }

    private float SmoothSandEntryRamp()
    {
        // First ~1.2s lets wind & contour lines establish around the bare sculptures before sand blows in
        return Math.Clamp((float)((_sceneAge - 0.9) / 1.4), 0f, 1f);
    }

    private void ResetScene(GpuContext ctx)
    {
        _scene.Compose(_ensemble, _seed);
        _weather.Reset(_seed);
        _curWeather = _weather.Step(StepDt, _simTime, _windSpeed, _gustiness, _weatherMode);
        _prevailingRippleDir = Vector2.Normalize(new Vector2(_curWeather.WindDir.X, _curWeather.WindDir.Z) + new Vector2(1e-5f, 0f));

        var placementRng = new Random(_seed * 31337 + 19);
        _chime.Reset(_scene.Placed, placementRng);
        _banner.Reset(_scene.Placed, _chime.CeilingAnchor, placementRng);
        _totalChimeStrikes = 0;
        _probeStageReady = false;
        Vector3 initWind = _curWeather.WindDir * _curWeather.EffectiveWindSpeed;
        Array.Fill(_latestProbeVel, initWind);

        _sceneAge = 0.0;
        _velIsA = true;
        _presIsA = true;
        _sandIsA = true;

        UpdateConstantBuffer(ctx, activeObj: 0, sandRamp: 0f);
        BindConstantBufferAllStages();

        // 1. Clear sand volumes
        UnbindAllCompute();
        ID3D11UnorderedAccessView** clearUavs = stackalloc ID3D11UnorderedAccessView*[6]
        {
            _sandVolA.Uav.Handle, _depositGrid.Uav.Handle, null, null, _sandSdfSmooth.Uav.Handle, _erodeGrid.Uav.Handle
        };
        _context.CSSetShader(_sandClearCs, (ID3D11ClassInstance**)null, 0);
        _context.CSSetUnorderedAccessViews(0, 6, clearUavs, (uint*)null);
        _context.Dispatch(GX / 8, GY / 8, GZ / 8);

        clearUavs[0] = _sandVolB.Uav.Handle;
        clearUavs[4] = _sandSdfRaw.Uav.Handle;
        _context.CSSetUnorderedAccessViews(0, 6, clearUavs, (uint*)null);
        _context.Dispatch(GX / 8, GY / 8, GZ / 8);
        UnbindAllCompute();

        // 2. Bake global 160x80x128 solid SDF from placed sculptures & Platonic solids
        ID3D11ShaderResourceView** objSrvs = stackalloc ID3D11ShaderResourceView*[6];
        for (int i = 0; i < 6; i++)
        {
            objSrvs[i] = i < _scene.Placed.Count
                ? _scene.Placed[i].Model.SdfSrv.Handle
                : _scene.DummySdfSrv.Handle;
        }
        ID3D11UnorderedAccessView* solidUav = _solidSdf.Uav.Handle;
        _context.CSSetShader(_bakeSolidSdfCs, (ID3D11ClassInstance**)null, 0);
        _context.CSSetShaderResources(0, 6, objSrvs);
        _context.CSSetUnorderedAccessViews(0, 1, &solidUav, (uint*)null);
        _context.Dispatch(GX / 8, GY / 8, GZ / 8);
        UnbindAllCompute();

        // 3. Initialize wind field, grains, and contour filaments
        ID3D11ShaderResourceView** initSrvs = stackalloc ID3D11ShaderResourceView*[2]
        {
            _solidSdf.Srv.Handle, _sandVolA.Srv.Handle
        };
        ID3D11UnorderedAccessView** initUavs = stackalloc ID3D11UnorderedAccessView*[3]
        {
            _velA.Uav.Handle, null, _presA.Uav.Handle
        };
        _context.CSSetShader(_fluidInitCs, (ID3D11ClassInstance**)null, 0);
        _context.CSSetShaderResources(0, 2, initSrvs);
        _context.CSSetUnorderedAccessViews(0, 3, initUavs, (uint*)null);
        _context.Dispatch(GX / 8, GY / 8, GZ / 8);
        UnbindAllCompute();

        ID3D11UnorderedAccessView* gUav = _grainUav.Handle;
        _context.CSSetShader(_grainInitCs, (ID3D11ClassInstance**)null, 0);
        _context.CSSetUnorderedAccessViews(0, 1, &gUav, (uint*)null);
        _context.Dispatch((GrainCount + 255) / 256, 1, 1);

        ID3D11UnorderedAccessView* cUav = _contourUav.Handle;
        _context.CSSetShader(_contourInitCs, (ID3D11ClassInstance**)null, 0);
        _context.CSSetUnorderedAccessViews(0, 1, &cUav, (uint*)null);
        _context.Dispatch((ContourCount + 63) / 64, 1, 1);
        UnbindAllCompute();

        // 4. Pre-warm wind solver & contour streamlines for 24 steps so flow around sculptures is alive immediately
        for (int w = 0; w < 24; w++)
        {
            _simTime += StepDt;
            _frameIndex++;
            UpdateConstantBuffer(ctx, activeObj: 0, sandRamp: 0f);
            StepFluid();
            StepContours();
        }
    }

    private void StepFluid()
    {
        UnbindAllCompute();

        ref Volume3D sandCurr = ref (_sandIsA ? ref _sandVolA : ref _sandVolB);

        // 1. Advect + Vorticity Confinement: VelCurr -> VelNext
        {
            ref Volume3D velIn = ref (_velIsA ? ref _velA : ref _velB);
            ref Volume3D velOut = ref (_velIsA ? ref _velB : ref _velA);

            ID3D11ShaderResourceView** srvs = stackalloc ID3D11ShaderResourceView*[3]
            {
                _solidSdf.Srv.Handle, sandCurr.Srv.Handle, velIn.Srv.Handle
            };
            ID3D11UnorderedAccessView* uav = velOut.Uav.Handle;

            _context.CSSetShader(_fluidAdvectVortCs, (ID3D11ClassInstance**)null, 0);
            _context.CSSetShaderResources(0, 3, srvs);
            _context.CSSetUnorderedAccessViews(0, 1, &uav, (uint*)null);
            _context.Dispatch(GX / 8, GY / 8, GZ / 8);
            UnbindAllCompute();
            _velIsA = !_velIsA;
        }

        // 2. Divergence + Pressure Warm-Start: VelCurr, PresCurr -> Div, PresNext
        {
            ref Volume3D velCurr = ref (_velIsA ? ref _velA : ref _velB);
            ref Volume3D presIn = ref (_presIsA ? ref _presA : ref _presB);
            ref Volume3D presOut = ref (_presIsA ? ref _presB : ref _presA);

            ID3D11ShaderResourceView** srvs = stackalloc ID3D11ShaderResourceView*[5]
            {
                _solidSdf.Srv.Handle, sandCurr.Srv.Handle, velCurr.Srv.Handle, null, presIn.Srv.Handle
            };
            ID3D11UnorderedAccessView** uavs = stackalloc ID3D11UnorderedAccessView*[3]
            {
                null, _div.Uav.Handle, presOut.Uav.Handle
            };

            _context.CSSetShader(_fluidDivCs, (ID3D11ClassInstance**)null, 0);
            _context.CSSetShaderResources(0, 5, srvs);
            _context.CSSetUnorderedAccessViews(0, 3, uavs, (uint*)null);
            _context.Dispatch(GX / 8, GY / 8, GZ / 8);
            UnbindAllCompute();
            _presIsA = !_presIsA;
        }

        // 3. Pressure Jacobi iterations
        _context.CSSetShader(_fluidJacobiCs, (ID3D11ClassInstance**)null, 0);
        ID3D11ShaderResourceView** jSrvs = stackalloc ID3D11ShaderResourceView*[5];
        ID3D11UnorderedAccessView** jUavs = stackalloc ID3D11UnorderedAccessView*[3] { null, null, null };
        for (int it = 0; it < JacobiIters; it++)
        {
            ref Volume3D presIn = ref (_presIsA ? ref _presA : ref _presB);
            ref Volume3D presOut = ref (_presIsA ? ref _presB : ref _presA);

            jSrvs[0] = _solidSdf.Srv.Handle;
            jSrvs[1] = sandCurr.Srv.Handle;
            jSrvs[2] = null;
            jSrvs[3] = _div.Srv.Handle;
            jSrvs[4] = presIn.Srv.Handle;
            jUavs[2] = presOut.Uav.Handle;

            _context.CSSetShaderResources(0, 5, jSrvs);
            _context.CSSetUnorderedAccessViews(0, 3, jUavs, (uint*)null);
            _context.Dispatch(GX / 8, GY / 8, GZ / 8);
            UnbindAllCompute();
            _presIsA = !_presIsA;
        }

        // 4. Pressure Gradient Projection: VelCurr, PresCurr -> VelNext
        {
            ref Volume3D velIn = ref (_velIsA ? ref _velA : ref _velB);
            ref Volume3D velOut = ref (_velIsA ? ref _velB : ref _velA);
            ref Volume3D presCurr = ref (_presIsA ? ref _presA : ref _presB);

            ID3D11ShaderResourceView** srvs = stackalloc ID3D11ShaderResourceView*[5]
            {
                _solidSdf.Srv.Handle, sandCurr.Srv.Handle, velIn.Srv.Handle, null, presCurr.Srv.Handle
            };
            ID3D11UnorderedAccessView* uav = velOut.Uav.Handle;

            _context.CSSetShader(_fluidProjectCs, (ID3D11ClassInstance**)null, 0);
            _context.CSSetShaderResources(0, 5, srvs);
            _context.CSSetUnorderedAccessViews(0, 1, &uav, (uint*)null);
            _context.Dispatch(GX / 8, GY / 8, GZ / 8);
            UnbindAllCompute();
            _velIsA = !_velIsA;
        }
    }

    private void StepContours()
    {
        ref Volume3D velCurr = ref (_velIsA ? ref _velA : ref _velB);
        ID3D11ShaderResourceView** srvs = stackalloc ID3D11ShaderResourceView*[6]
        {
            _solidSdf.Srv.Handle, null, velCurr.Srv.Handle, null, null, _sandSdfSmooth.Srv.Handle
        };
        ID3D11UnorderedAccessView* uav = _contourUav.Handle;

        _context.CSSetShader(_contourStepCs, (ID3D11ClassInstance**)null, 0);
        _context.CSSetShaderResources(0, 6, srvs);
        _context.CSSetUnorderedAccessViews(0, 1, &uav, (uint*)null);
        _context.Dispatch((ContourCount + 63) / 64, 1, 1);
        UnbindAllCompute();
    }

    private void StepGrainsAndSand()
    {
        ref Volume3D velCurr = ref (_velIsA ? ref _velA : ref _velB);

        // 1. Airborne sand advection, saltation, atomic deposition & high-wind surface scouring
        {
            ref Volume3D sandCurr = ref (_sandIsA ? ref _sandVolA : ref _sandVolB);
            ID3D11ShaderResourceView** srvs = stackalloc ID3D11ShaderResourceView*[6]
            {
                _solidSdf.Srv.Handle, sandCurr.Srv.Handle, velCurr.Srv.Handle, null, null, _sandSdfSmooth.Srv.Handle
            };
            ID3D11UnorderedAccessView** uavs = stackalloc ID3D11UnorderedAccessView*[6]
            {
                _grainUav.Handle, _depositGrid.Uav.Handle, null, null, null, _erodeGrid.Uav.Handle
            };

            _context.CSSetShader(_grainStepCs, (ID3D11ClassInstance**)null, 0);
            _context.CSSetShaderResources(0, 6, srvs);
            _context.CSSetUnorderedAccessViews(0, 6, uavs, (uint*)null);
            _context.Dispatch((GrainCount + 255) / 256, 1, 1);
            UnbindAllCompute();
        }

        // 2. Compute isotropic 8-neighbor repose slump & avalanche fluxes on current sand
        {
            ref Volume3D sandCurr = ref (_sandIsA ? ref _sandVolA : ref _sandVolB);
            ID3D11ShaderResourceView** srvs = stackalloc ID3D11ShaderResourceView*[2]
            {
                _solidSdf.Srv.Handle, sandCurr.Srv.Handle
            };
            ID3D11UnorderedAccessView** uavs = stackalloc ID3D11UnorderedAccessView*[4]
            {
                null, null, _fluxCard.Uav.Handle, _fluxDiag.Uav.Handle
            };

            _context.CSSetShader(_sandSlumpFluxCs, (ID3D11ClassInstance**)null, 0);
            _context.CSSetShaderResources(0, 2, srvs);
            _context.CSSetUnorderedAccessViews(0, 4, uavs, (uint*)null);
            _context.Dispatch(GX / 8, GY / 8, GZ / 8);
            UnbindAllCompute();
        }

        // 3. Apply lateral avalanche fluxes strictly conserving mass
        {
            ref Volume3D sandIn = ref (_sandIsA ? ref _sandVolA : ref _sandVolB);
            ref Volume3D sandOut = ref (_sandIsA ? ref _sandVolB : ref _sandVolA);

            ID3D11ShaderResourceView** srvs = stackalloc ID3D11ShaderResourceView*[8]
            {
                _solidSdf.Srv.Handle, sandIn.Srv.Handle, null, null, null, null,
                _fluxCard.Srv.Handle, _fluxDiag.Srv.Handle
            };
            ID3D11UnorderedAccessView* uav = sandOut.Uav.Handle;

            _context.CSSetShader(_sandApplyFluxCs, (ID3D11ClassInstance**)null, 0);
            _context.CSSetShaderResources(0, 8, srvs);
            _context.CSSetUnorderedAccessViews(0, 1, &uav, (uint*)null);
            _context.Dispatch(GX / 8, GY / 8, GZ / 8);
            UnbindAllCompute();
            _sandIsA = !_sandIsA;
        }

        // 4. Column pack: integrate particle deposits & scoured ejections + drop overhang avalanches onto ledges
        {
            ref Volume3D sandIn = ref (_sandIsA ? ref _sandVolA : ref _sandVolB);
            ref Volume3D sandOut = ref (_sandIsA ? ref _sandVolB : ref _sandVolA);

            ID3D11ShaderResourceView** srvs = stackalloc ID3D11ShaderResourceView*[3]
            {
                _solidSdf.Srv.Handle, sandIn.Srv.Handle, velCurr.Srv.Handle
            };
            ID3D11UnorderedAccessView** uavs = stackalloc ID3D11UnorderedAccessView*[6]
            {
                sandOut.Uav.Handle, _depositGrid.Uav.Handle, null, null, null, _erodeGrid.Uav.Handle
            };

            _context.CSSetShader(_sandColumnPackCs, (ID3D11ClassInstance**)null, 0);
            _context.CSSetShaderResources(0, 3, srvs);
            _context.CSSetUnorderedAccessViews(0, 6, uavs, (uint*)null);
            _context.Dispatch(GX / 16, 1, GZ / 16);
            UnbindAllCompute();
            _sandIsA = !_sandIsA;
        }

        // 5. Reconstruct continuous sub-voxel Sand SDF + 3x3x3 velvet smoothing pass
        {
            ref Volume3D sandCurr = ref (_sandIsA ? ref _sandVolA : ref _sandVolB);
            ID3D11ShaderResourceView** srvs = stackalloc ID3D11ShaderResourceView*[2]
            {
                _solidSdf.Srv.Handle, sandCurr.Srv.Handle
            };
            ID3D11UnorderedAccessView** uavs = stackalloc ID3D11UnorderedAccessView*[5]
            {
                null, null, null, null, _sandSdfRaw.Uav.Handle
            };

            _context.CSSetShader(_sandBuildSdfCs, (ID3D11ClassInstance**)null, 0);
            _context.CSSetShaderResources(0, 2, srvs);
            _context.CSSetUnorderedAccessViews(0, 5, uavs, (uint*)null);
            _context.Dispatch(GX / 16, 1, GZ / 16);
            UnbindAllCompute();

            ID3D11ShaderResourceView* rawSrv = _sandSdfRaw.Srv.Handle;
            uavs[4] = _sandSdfSmooth.Uav.Handle;
            _context.CSSetShader(_sandSmoothSdfCs, (ID3D11ClassInstance**)null, 0);
            _context.CSSetShaderResources(0, 1, &rawSrv);
            _context.CSSetUnorderedAccessViews(0, 5, uavs, (uint*)null);
            _context.Dispatch(GX / 8, GY / 8, GZ / 8);
            UnbindAllCompute();
        }
    }

    private void RenderScene3D(GpuContext ctx)
    {
        SetViewport(ctx.Width, ctx.Height);
        UnbindAllPixelSrvs();

        float* black = stackalloc float[4] { 0f, 0f, 0f, 1f };
        float* farDist = stackalloc float[4] { 1e6f, 1e6f, 1e6f, 1e6f };
        _context.ClearRenderTargetView(_sceneRtv, black);
        _context.ClearRenderTargetView(_meshDistRtv, farDist);
        _context.ClearDepthStencilView(_depthDsv, (uint)ClearFlag.Depth, 1.0f, 0);

        ref Volume3D sandCurr = ref (_sandIsA ? ref _sandVolA : ref _sandVolB);
        ref Volume3D velCurr = ref (_velIsA ? ref _velA : ref _velB);

        // 1. Hardware rasterize 3D sculptures & Platonic solids (writes Scene HDR + linear RayDist + Depth)
        {
            ID3D11RenderTargetView** rtvs = stackalloc ID3D11RenderTargetView*[2]
            {
                _sceneRtv.Handle, _meshDistRtv.Handle
            };
            _context.OMSetRenderTargets(2, rtvs, _depthDsv);
            _context.OMSetDepthStencilState(_depthWrite, 0);
            _context.OMSetBlendState((ID3D11BlendState*)null, (float*)null, 0xffffffff);
            _context.RSSetState(_rasterNoCull);

            ID3D11ShaderResourceView** psSrvs = stackalloc ID3D11ShaderResourceView*[6]
            {
                _solidSdf.Srv.Handle, sandCurr.Srv.Handle, velCurr.Srv.Handle, null, null, _sandSdfSmooth.Srv.Handle
            };
            _context.PSSetShaderResources(0, 6, psSrvs);

            _context.IASetInputLayout(_meshLayout);
            _context.IASetPrimitiveTopology(D3DPrimitiveTopology.D3D11PrimitiveTopologyTrianglelist);
            _context.VSSetShader(_meshVs, (ID3D11ClassInstance**)null, 0);
            _context.PSSetShader(_meshPs, (ID3D11ClassInstance**)null, 0);

            float sandRamp = SmoothSandEntryRamp();
            uint stride = (uint)sizeof(GpuMeshVertex);
            uint offset = 0;

            for (int i = 0; i < _scene.Placed.Count; i++)
            {
                UpdateConstantBuffer(ctx, activeObj: (uint)i, sandRamp: sandRamp);
                var inst = _scene.Placed[i];
                ID3D11Buffer* vb = inst.Model.VertexBuffer.Handle;
                _context.IASetVertexBuffers(0, 1, &vb, &stride, &offset);
                _context.IASetIndexBuffer(inst.Model.IndexBuffer, Format.FormatR32Uint, 0);
                _context.DrawIndexed((uint)inst.Model.IndexCount, 0, 0);
            }

            // 1b. Dynamic kinetic witnesses (Wind-Chime + Banner Staff in batch A, Cloth Banner in batch B)
            if (HasChime || HasBanner)
            {
                _dynVerts.Clear();
                _dynIndices.Clear();

                if (HasChime)
                    _chime.AppendMesh(_dynVerts, _dynIndices);
                if (HasBanner)
                    _banner.AppendStaffMesh(_dynVerts, _dynIndices);

                int hardwareIndexCount = _dynIndices.Count;

                if (HasBanner)
                    _banner.AppendClothMesh(_dynVerts, _dynIndices);

                int totalDynIndices = _dynIndices.Count;

                if (_dynVerts.Count > 0 && _dynVerts.Count <= MaxDynVerts && totalDynIndices <= MaxDynIndices)
                {
                    var vSpan = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_dynVerts);
                    var iSpan = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_dynIndices);

                    MappedSubresource mv = default;
                    SilkMarshal.ThrowHResult(_context.Map((ID3D11Resource*)_dynVb.Handle, 0, Map.WriteDiscard, 0, &mv));
                    vSpan.CopyTo(new Span<GpuMeshVertex>(mv.PData, vSpan.Length));
                    _context.Unmap((ID3D11Resource*)_dynVb.Handle, 0);

                    MappedSubresource mi = default;
                    SilkMarshal.ThrowHResult(_context.Map((ID3D11Resource*)_dynIb.Handle, 0, Map.WriteDiscard, 0, &mi));
                    iSpan.CopyTo(new Span<uint>(mi.PData, iSpan.Length));
                    _context.Unmap((ID3D11Resource*)_dynIb.Handle, 0);

                    ID3D11Buffer* dvb = _dynVb.Handle;
                    _context.IASetVertexBuffers(0, 1, &dvb, &stride, &offset);
                    _context.IASetIndexBuffer(_dynIb, Format.FormatR32Uint, 0);

                    if (hardwareIndexCount > 0)
                    {
                        UpdateConstantBuffer(ctx, activeObj: 6u, sandRamp: sandRamp);
                        _context.DrawIndexed((uint)hardwareIndexCount, 0, 0);
                    }

                    int clothIndexCount = totalDynIndices - hardwareIndexCount;
                    if (clothIndexCount > 0)
                    {
                        uint clothObjId = _banner.Style == BannerStyle.Vexillum ? 7u : 8u;
                        UpdateConstantBuffer(ctx, activeObj: clothObjId, sandRamp: sandRamp);
                        _context.DrawIndexed((uint)clothIndexCount, (uint)hardwareIndexCount, 0);
                    }
                }
            }
        }

        // 2. Raymarch 3D volumetric sand drifts (depth-composited against MeshDistTex & writing SV_Depth!)
        {
            ID3D11RenderTargetView* sceneRtv = _sceneRtv.Handle;
            _context.OMSetRenderTargets(1, &sceneRtv, _depthDsv);
            _context.OMSetDepthStencilState(_depthWrite, 0);
            _context.OMSetBlendState((ID3D11BlendState*)null, (float*)null, 0xffffffff);
            _context.RSSetState(_rasterNoCull);

            ID3D11ShaderResourceView** psSrvs = stackalloc ID3D11ShaderResourceView*[9]
            {
                _solidSdf.Srv.Handle, sandCurr.Srv.Handle, velCurr.Srv.Handle,
                null, null, _sandSdfSmooth.Srv.Handle, null, null, _meshDistSrv.Handle
            };
            _context.PSSetShaderResources(0, 9, psSrvs);

            _context.IASetInputLayout((ID3D11InputLayout*)null);
            _context.IASetPrimitiveTopology(D3DPrimitiveTopology.D3D11PrimitiveTopologyTrianglelist);
            _context.VSSetShader(_fullscreenVs, (ID3D11ClassInstance**)null, 0);
            _context.PSSetShader(_sandRayPs, (ID3D11ClassInstance**)null, 0);
            _context.Draw(3, 0);
        }

        // 3. Forward depth-tested passes: Vitrine wireframe, Wind contour ribbons, and Airborne sand grains
        {
            ID3D11RenderTargetView* sceneRtv = _sceneRtv.Handle;
            _context.OMSetRenderTargets(1, &sceneRtv, _depthDsv);
            _context.OMSetDepthStencilState(_depthReadOnly, 0);
            _context.OMSetBlendState(_alphaBlend, (float*)null, 0xffffffff);
            _context.RSSetState(_rasterNoCull);
            _context.IASetInputLayout((ID3D11InputLayout*)null);
            _context.IASetPrimitiveTopology(D3DPrimitiveTopology.D3D11PrimitiveTopologyTrianglelist);

            // 3a. Bounding box 12 medium-gray hairlines
            _context.VSSetShader(_boxVs, (ID3D11ClassInstance**)null, 0);
            _context.PSSetShader(_boxPs, (ID3D11ClassInstance**)null, 0);
            _context.Draw(12 * 6, 0);

            // 3b. Sparse wind contour ribbons
            if (_contourAmt > 0.01f)
            {
                ID3D11ShaderResourceView* cSrv = _contourSrv.Handle;
                _context.VSSetShaderResources(10, 1, &cSrv);
                _context.VSSetShader(_contourVs, (ID3D11ClassInstance**)null, 0);
                _context.PSSetShader(_contourPs, (ID3D11ClassInstance**)null, 0);
                _context.Draw(ContourCount * (ContourLen - 1) * 6, 0);
            }

            // 3c. Airborne sand grains (shadowed against SolidSdf(t0) + SandSdfRead(t5), GrainsSRV(t9))
            ID3D11ShaderResourceView** vsSrvs = stackalloc ID3D11ShaderResourceView*[10]
            {
                _solidSdf.Srv.Handle, null, null, null, null, _sandSdfSmooth.Srv.Handle,
                null, null, null, _grainSrv.Handle
            };
            _context.VSSetShaderResources(0, 10, vsSrvs);
            _context.VSSetShader(_grainVs, (ID3D11ClassInstance**)null, 0);
            _context.PSSetShader(_grainPs, (ID3D11ClassLinkage**)null == null ? (ID3D11ClassInstance**)null : null, 0);
            _context.Draw(GrainCount * 6, 0);

            ID3D11ShaderResourceView** nullVs = stackalloc ID3D11ShaderResourceView*[11]
            {
                null, null, null, null, null, null, null, null, null, null, null
            };
            _context.VSSetShaderResources(0, 11, nullVs);
        }

        UnbindAllPixelSrvs();
    }

    private void RenderPostProcess(GpuContext ctx)
    {
        _context.OMSetDepthStencilState(_depthDisabled, 0);
        _context.OMSetBlendState((ID3D11BlendState*)null, (float*)null, 0xffffffff);
        _context.IASetInputLayout((ID3D11InputLayout*)null);
        _context.IASetPrimitiveTopology(D3DPrimitiveTopology.D3D11PrimitiveTopologyTrianglelist);
        _context.VSSetShader(_fullscreenVs, (ID3D11ClassInstance**)null, 0);

        // Bright pass + separable bloom at half res
        SetViewport(_bloomW, _bloomH);
        DrawFullscreenPass(_bloomRtvA, _brightPs, _sceneSrv.Handle, null);
        DrawFullscreenPass(_bloomRtvB, _blurHPs, _bloomSrvA.Handle, null);
        DrawFullscreenPass(_bloomRtvA, _blurVPs, _bloomSrvB.Handle, null);

        // Filmic tonemap to swapchain backbuffer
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

    private void UpdateConstantBuffer(GpuContext ctx, uint activeObj, float sandRamp)
    {
        Vector3 target = new(0.0f, 0.44f, 0.0f);
        float cp = MathF.Cos(_camPitch), sp = MathF.Sin(_camPitch);
        float cy = MathF.Cos(_camYaw), sy = MathF.Sin(_camYaw);
        Vector3 camPos = target + new Vector3(cp * sy, sp, -cp * cy) * _camDist;

        float aspect = (float)Math.Max(1, ctx.Width) / Math.Max(1, ctx.Height);
        BuildCameraMatrices(camPos, target, Vector3.UnitY, 36f * MathF.PI / 180f, aspect, 0.15f, 20.0f,
            out Matrix4x4 viewProj, out Matrix4x4 invViewProj);

        // Dramatic architectural studio key light (high upwind-front-left)
        Vector3 keyLight = Vector3.Normalize(new Vector3(-0.48f, 0.82f, -0.32f));

        var p = new SimParams
        {
            ViewProj = viewProj,
            InvViewProj = invViewProj,
            Resolution = new Vector2(ctx.Width, ctx.Height),
            Time = (float)_simTime,
            Dt = StepDt,
            CameraPos = camPos,
            Exposure = _exposure,
            WindDir = _curWeather.WindDir,
            WindSpeed = _curWeather.EffectiveWindSpeed,
            KeyLightDir = keyLight,
            Turbulence = _curWeather.Turbulence,
            PlacedCount = (uint)_scene.Placed.Count,
            ActiveObj = activeObj,
            Palette = (uint)_palette,
            Reading = (uint)_reading,
            SandRate = _sandRate * sandRamp * _curWeather.ExternalSandMult,
            ContourAmount = _contourAmt,
            ReposeStaticTan = MathF.Tan(36.5f * MathF.PI / 180f),
            ReposeDynamicTan = MathF.Tan(31.0f * MathF.PI / 180f),
            VorticityConf = _curWeather.VorticityScale,
            BloomStrength = 0.18f,
            BloomThreshold = 1.05f,
            Seed = _seed * 1.37f,
            FrameIndex = _frameIndex,
            GrainCount = GrainCount,
            ContourCount = ContourCount,
            ContourLen = ContourLen,
            GustJet0 = _curWeather.GustJet0,
            GustJet1 = _curWeather.GustJet1,
            SandPlume0 = _curWeather.SandPlume0,
            SandPlume1 = _curWeather.SandPlume1,
            WeatherExtra = new Vector4(
                _curWeather.ScourIntensity,
                _windSpeed,
                _prevailingRippleDir.X,
                _prevailingRippleDir.Y),
        };

        PlacedObjectGpu* dst = &p.Obj0;
        for (int i = 0; i < LeewardScene.MaxPlaced; i++)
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
        *(SimParams*)mapped.PData = p;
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
        // Left-handed row-vector View * Projection mapping view z in [zn, zf] to NDC z in [0, 1]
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
            xScale, 0f,     0f,       0f,
            0f,     yScale, 0f,       0f,
            0f,     0f,     q,        1f,
            0f,     0f,     -q * zn,  0f);

        viewProj = view * proj;
        if (!Matrix4x4.Invert(viewProj, out invViewProj))
            invViewProj = Matrix4x4.Identity;
    }

    private void SetViewport(int w, int h)
    {
        var vp = new Viewport(0, 0, w, h, 0f, 1f);
        _context.RSSetViewports(1, &vp);
    }

    private void UnbindAllCompute()
    {
        ID3D11UnorderedAccessView** nullUavs = stackalloc ID3D11UnorderedAccessView*[6] { null, null, null, null, null, null };
        ID3D11ShaderResourceView** nullSrvs = stackalloc ID3D11ShaderResourceView*[8] { null, null, null, null, null, null, null, null };
        _context.CSSetUnorderedAccessViews(0, 6, nullUavs, (uint*)null);
        _context.CSSetShaderResources(0, 8, nullSrvs);
    }

    private void UnbindAllPixelSrvs()
    {
        ID3D11ShaderResourceView** nullSrvs = stackalloc ID3D11ShaderResourceView*[9] { null, null, null, null, null, null, null, null, null };
        _context.PSSetShaderResources(0, 9, nullSrvs);
    }

    private void DisposeSizedResources()
    {
        _sceneSrv.Dispose(); _sceneSrv = default;
        _sceneRtv.Dispose(); _sceneRtv = default;
        _sceneTex.Dispose(); _sceneTex = default;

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

        _solidSdf.Dispose();
        _velA.Dispose(); _velB.Dispose();
        _div.Dispose();
        _presA.Dispose(); _presB.Dispose();
        _sandVolA.Dispose(); _sandVolB.Dispose();
        _depositGrid.Dispose(); _erodeGrid.Dispose();
        _fluxCard.Dispose(); _fluxDiag.Dispose();
        _sandSdfRaw.Dispose(); _sandSdfSmooth.Dispose();

        _grainSrv.Dispose(); _grainUav.Dispose(); _grainBuf.Dispose();
        _contourSrv.Dispose(); _contourUav.Dispose(); _contourBuf.Dispose();
        _probePtsSrv.Dispose(); _probePtsBuf.Dispose();
        _probeVelUav.Dispose(); _probeVelBuf.Dispose();
        _probeStageA.Dispose(); _probeStageB.Dispose();
        _dynVb.Dispose(); _dynIb.Dispose();

        _cb.Dispose();
        _linearClamp.Dispose();
        _rasterSolid.Dispose();
        _rasterNoCull.Dispose();
        _depthWrite.Dispose();
        _depthReadOnly.Dispose();
        _depthDisabled.Dispose();
        _alphaBlend.Dispose();
        _meshLayout.Dispose();

        _bakeSolidSdfCs.Dispose();
        _fluidInitCs.Dispose();
        _fluidAdvectVortCs.Dispose();
        _fluidDivCs.Dispose();
        _fluidJacobiCs.Dispose();
        _fluidProjectCs.Dispose();
        _contourInitCs.Dispose();
        _contourStepCs.Dispose();
        _grainInitCs.Dispose();
        _grainStepCs.Dispose();
        _sandClearCs.Dispose();
        _sandColumnPackCs.Dispose();
        _sandSlumpFluxCs.Dispose();
        _sandApplyFluxCs.Dispose();
        _sandBuildSdfCs.Dispose();
        _sandSmoothSdfCs.Dispose();
        _sampleWindProbesCs.Dispose();

        _meshVs.Dispose(); _meshPs.Dispose();
        _fullscreenVs.Dispose(); _sandRayPs.Dispose();
        _grainVs.Dispose(); _grainPs.Dispose();
        _contourVs.Dispose(); _contourPs.Dispose();
        _boxVs.Dispose(); _boxPs.Dispose();
        _brightPs.Dispose(); _blurHPs.Dispose(); _blurVPs.Dispose(); _tonemapPs.Dispose();

        _scene.Dispose();
    }
}
