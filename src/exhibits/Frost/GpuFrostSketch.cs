using System.Numerics;
using System.Runtime.InteropServices;
using Kallista.Canvas;
using Kallista.Gpu;
using Silk.NET.Core.Native;
using Silk.NET.Direct3D11;
using Silk.NET.DXGI;

/// <summary>
/// Frost — Ukichiro Nakaya's dendritic snow crystals ("letters sent from heaven") and
/// polycrystalline windowpane hoarfrost on Direct3D 11 compute shaders, rendered under
/// dark-field Rheinberg / Bentley / birefringent macro-optics and voiced by crystalline
/// celesta harmonics.
/// </summary>
public sealed unsafe class GpuFrostSketch : IGpuSketch, IConfigurableSketch, IPointerSketch {
    private const int HexSize = 768;
    private const int PaneW = WindowpaneFrostField.Width;
    private const int PaneH = WindowpaneFrostField.Height;

    private static readonly string[] HabitNames = {
        "Nakaya's Sky Letter",
        "Stellar Fern Dendrite",
        "Hexagonal Prism Plate",
        "Twelve-Rayed Twin",
        "Windowpane Hoarfrost",
    };

    private static readonly string[] LightingNames = {
        "Rheinberg Sapphire",
        "Bentley 1902 Silver",
        "Arctic Birefringence",
        "Moonlit Windowpane",
    };

    private static readonly string[] ChamberNames = {
        "Hold Crystal",
        "Auto New Fall",
        "Nucleate Fresh Now",
    };

    public string Title => "Kallista · Frost";

    private int _habitIndex;
    private int _lightingIndex;
    private bool _autoCycle;
    private float _growthSpeed = 1.00f;
    private float _supersaturationBias = 1.00f;
    private float _facetBias = 1.00f;
    private float _soundVolume = 0.50f;

    public IReadOnlyList<SketchOption> Options => new[] {
        new SketchOption {
            Name = "Habit",
            Choices = HabitNames,
            DefaultIndex = 0,
            OnSelected = i => {
                _habitIndex = Math.Clamp(i, 0, HabitNames.Length - 1);
                _needsReset = true;
                _audio.Synth.TriggerCrystalChime(0.25f, 0f, 0.72f);
            },
        },
        new SketchOption {
            Name = "Optics",
            Choices = LightingNames,
            DefaultIndex = 0,
            OnSelected = i => _lightingIndex = Math.Clamp(i, 0, LightingNames.Length - 1),
        },
        new SketchOption {
            Name = "Cloud",
            Choices = ChamberNames,
            DefaultIndex = 0,
            OnSelected = i => {
                if (i == 2) {
                    _needsReset = true;
                    _audio.Synth.TriggerCrystalChime(0.20f, 0f, 0.80f);
                } else {
                    _autoCycle = i == 1;
                }
            },
        },
    };

    public IReadOnlyList<SketchSlider> Sliders => new[] {
        new SketchSlider {
            Name = "Vapor",
            Min = 0.65,
            Max = 1.35,
            Default = 1.00,
            Format = "0.00x",
            OnChanged = v => _supersaturationBias = (float)v,
        },
        new SketchSlider {
            Name = "Faceting",
            Min = 0.35,
            Max = 2.20,
            Default = 1.00,
            Format = "0.00x",
            OnChanged = v => _facetBias = (float)v,
        },
        new SketchSlider {
            Name = "Growth",
            Min = 0.20,
            Max = 2.50,
            Default = 1.00,
            Format = "0.00x",
            OnChanged = v => _growthSpeed = (float)v,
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
    private struct FrostParams {
        public Vector2 Resolution;
        public uint HexW;
        public uint HexH;
        public uint PaneW;
        public uint PaneH;
        public uint SimMode;
        public uint LightPalette;

        public float Beta;
        public float Gamma;
        public float TerraceHeight;
        public float FacetBarrier;

        public float CameraZoom;
        public float LightAzimuth;
        public uint StepSerial;
        public uint BrushMode;

        public Vector2 BrushUv;
        public float BrushRadius;
        public float BrushAngle;
        public float TwinSign;
        public Vector3 Pad0;
    }

    private struct PendingSeed {
        public uint Mode;
        public Vector2 Uv;
        public float Radius;
        public float Angle;
    }

    private readonly FrostAudioEngine _audio = new();
    private readonly WindowpaneFrostField _hoarfrost = new();
    private readonly Queue<PendingSeed> _brushQueue = new();
    private Random _rng = new(1936);

    private bool _needsReset = true;
    private bool _freezeGrowth;
    private int _hexParity;
    private int _twinParity;
    private int _totalSteps;
    private uint _stepSerial;
    private float _lightAzimuth = 0.58f;
    private float _cameraZoom = 90f;
    private float _holdTimer;
    private float _breathEnergy;
    private int _seedSerial = 1936;

    // D3D11 resources
    private ComPtr<ID3D11Device> _device;
    private ComPtr<ID3D11DeviceContext> _context;

    private ComPtr<ID3D11ComputeShader> _initHexCs;
    private ComPtr<ID3D11ComputeShader> _stepHexCs;
    private ComPtr<ID3D11ComputeShader> _initPaneCs;
    private ComPtr<ID3D11ComputeShader> _stampPaneCs;
    private ComPtr<ID3D11ComputeShader> _paneFluxCs;
    private ComPtr<ID3D11ComputeShader> _stepPaneCs;
    private ComPtr<ID3D11VertexShader> _fullscreenVs;
    private ComPtr<ID3D11PixelShader> _renderPs;

    private ComPtr<ID3D11Buffer> _cb;
    private ComPtr<ID3D11SamplerState> _linearClamp;
    private ComPtr<ID3D11RasterizerState> _rasterNoCull;

    private ComPtr<ID3D11Texture2D> _hexTex0;
    private ComPtr<ID3D11UnorderedAccessView> _hexUav0;
    private ComPtr<ID3D11ShaderResourceView> _hexSrv0;

    private ComPtr<ID3D11Texture2D> _hexTex1;
    private ComPtr<ID3D11UnorderedAccessView> _hexUav1;
    private ComPtr<ID3D11ShaderResourceView> _hexSrv1;

    private ComPtr<ID3D11Texture2D> _twinHexTex0;
    private ComPtr<ID3D11UnorderedAccessView> _twinHexUav0;
    private ComPtr<ID3D11ShaderResourceView> _twinHexSrv0;

    private ComPtr<ID3D11Texture2D> _twinHexTex1;
    private ComPtr<ID3D11UnorderedAccessView> _twinHexUav1;
    private ComPtr<ID3D11ShaderResourceView> _twinHexSrv1;

    private ComPtr<ID3D11Texture2D> _paneDynamicTex;
    private ComPtr<ID3D11ShaderResourceView> _paneDynamicSrv;

    internal void PrepareCapturePreset(int habitIdx, int lightIdx, int stepsToRun, int seed = 1936) {
        _habitIndex = Math.Clamp(habitIdx, 0, HabitNames.Length - 1);
        _lightingIndex = Math.Clamp(lightIdx, 0, LightingNames.Length - 1);
        _seedSerial = seed;
        _freezeGrowth = false;
        ResetSimulation();
        AdvanceSimulationSteps(stepsToRun);
        // Settle camera zoom straight to target framing for crisp still capture!
        _cameraZoom = ComputeTargetCameraZoom();
        _freezeGrowth = true;
    }

    public void Initialize(GpuContext ctx) {
        _device = ctx.Device;
        _context = ctx.Context;

        CompileShaders(ctx);
        CreateBuffersAndTextures();

        _audio.Synth.SetVolume(_soundVolume);
        _audio.Start();
    }

    private void CompileShaders(GpuContext ctx) {
        string src = FrostShaders.Source;
        byte[] ih = ctx.Compile(src, "InitHexCS", "cs_5_0", "Frost");
        byte[] sh = ctx.Compile(src, "StepHexCS", "cs_5_0", "Frost");
        byte[] ip = ctx.Compile(src, "InitPaneCS", "cs_5_0", "Frost");
        byte[] sp = ctx.Compile(src, "StampPaneBrushCS", "cs_5_0", "Frost");
        byte[] pf = ctx.Compile(src, "PaneFluxCS", "cs_5_0", "Frost");
        byte[] stp = ctx.Compile(src, "StepPaneCS", "cs_5_0", "Frost");
        byte[] vs = ctx.Compile(src, "FullscreenVS", "vs_5_0", "Frost");
        byte[] ps = ctx.Compile(src, "FrostRenderPS", "ps_5_0", "Frost");

        fixed (byte* p = ih) SilkMarshal.ThrowHResult(_device.CreateComputeShader(p, (nuint)ih.Length, (ID3D11ClassLinkage*)null, _initHexCs.GetAddressOf()));
        fixed (byte* p = sh) SilkMarshal.ThrowHResult(_device.CreateComputeShader(p, (nuint)sh.Length, (ID3D11ClassLinkage*)null, _stepHexCs.GetAddressOf()));
        fixed (byte* p = ip) SilkMarshal.ThrowHResult(_device.CreateComputeShader(p, (nuint)ip.Length, (ID3D11ClassLinkage*)null, _initPaneCs.GetAddressOf()));
        fixed (byte* p = sp) SilkMarshal.ThrowHResult(_device.CreateComputeShader(p, (nuint)sp.Length, (ID3D11ClassLinkage*)null, _stampPaneCs.GetAddressOf()));
        fixed (byte* p = pf) SilkMarshal.ThrowHResult(_device.CreateComputeShader(p, (nuint)pf.Length, (ID3D11ClassLinkage*)null, _paneFluxCs.GetAddressOf()));
        fixed (byte* p = stp) SilkMarshal.ThrowHResult(_device.CreateComputeShader(p, (nuint)stp.Length, (ID3D11ClassLinkage*)null, _stepPaneCs.GetAddressOf()));
        fixed (byte* p = vs) SilkMarshal.ThrowHResult(_device.CreateVertexShader(p, (nuint)vs.Length, (ID3D11ClassLinkage*)null, _fullscreenVs.GetAddressOf()));
        fixed (byte* p = ps) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)ps.Length, (ID3D11ClassLinkage*)null, _renderPs.GetAddressOf()));
    }

    private void CreateBuffersAndTextures() {
        BufferDesc cbDesc = new() {
            ByteWidth = (uint)((sizeof(FrostParams) + 15) & ~15),
            Usage = Usage.Dynamic,
            BindFlags = (uint)BindFlag.ConstantBuffer,
            CPUAccessFlags = (uint)CpuAccessFlag.Write,
        };
        SilkMarshal.ThrowHResult(_device.CreateBuffer(in cbDesc, (SubresourceData*)null, _cb.GetAddressOf()));

        SamplerDesc sd = new() {
            Filter = Filter.MinMagMipLinear,
            AddressU = TextureAddressMode.Clamp,
            AddressV = TextureAddressMode.Clamp,
            AddressW = TextureAddressMode.Clamp,
            MaxLOD = float.MaxValue,
        };
        SilkMarshal.ThrowHResult(_device.CreateSamplerState(in sd, _linearClamp.GetAddressOf()));

        RasterizerDesc rd = new() {
            FillMode = FillMode.Solid,
            CullMode = CullMode.None,
            DepthClipEnable = true,
        };
        SilkMarshal.ThrowHResult(_device.CreateRasterizerState(in rd, _rasterNoCull.GetAddressOf()));

        CreateRwTexture(HexSize, HexSize, Format.FormatR32G32B32A32Float, out _hexTex0, out _hexUav0, out _hexSrv0);
        CreateRwTexture(HexSize, HexSize, Format.FormatR32G32B32A32Float, out _hexTex1, out _hexUav1, out _hexSrv1);
        CreateRwTexture(HexSize, HexSize, Format.FormatR32G32B32A32Float, out _twinHexTex0, out _twinHexUav0, out _twinHexSrv0);
        CreateRwTexture(HexSize, HexSize, Format.FormatR32G32B32A32Float, out _twinHexTex1, out _twinHexUav1, out _twinHexSrv1);

        Texture2DDesc pd = new() {
            Width = PaneW,
            Height = PaneH,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.FormatR32G32B32A32Float,
            SampleDesc = new SampleDesc(1, 0),
            Usage = Usage.Dynamic,
            BindFlags = (uint)BindFlag.ShaderResource,
            CPUAccessFlags = (uint)CpuAccessFlag.Write,
        };
        SilkMarshal.ThrowHResult(_device.CreateTexture2D(in pd, (SubresourceData*)null, _paneDynamicTex.GetAddressOf()));
        SilkMarshal.ThrowHResult(_device.CreateShaderResourceView((ID3D11Resource*)_paneDynamicTex.Handle, (ShaderResourceViewDesc*)null, _paneDynamicSrv.GetAddressOf()));
    }

    private void CreateRwTexture(
        int width,
        int height,
        Format fmt,
        out ComPtr<ID3D11Texture2D> tex,
        out ComPtr<ID3D11UnorderedAccessView> uav,
        out ComPtr<ID3D11ShaderResourceView> srv) {
        tex = default;
        uav = default;
        srv = default;

        Texture2DDesc td = new() {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = fmt,
            SampleDesc = new SampleDesc(1, 0),
            Usage = Usage.Default,
            BindFlags = (uint)(BindFlag.UnorderedAccess | BindFlag.ShaderResource),
        };
        SilkMarshal.ThrowHResult(_device.CreateTexture2D(in td, (SubresourceData*)null, tex.GetAddressOf()));
        SilkMarshal.ThrowHResult(_device.CreateUnorderedAccessView((ID3D11Resource*)tex.Handle, (UnorderedAccessViewDesc*)null, uav.GetAddressOf()));
        SilkMarshal.ThrowHResult(_device.CreateShaderResourceView((ID3D11Resource*)tex.Handle, (ShaderResourceViewDesc*)null, srv.GetAddressOf()));
    }

    public void Resize(GpuContext ctx) {
    }

    private uint CurrentSimMode => _habitIndex switch {
        3 => 1u, // Twelve-Rayed Twin
        4 => 2u, // Windowpane Hoarfrost
        _ => 0u, // Solitary Hex Crystal
    };

    private int MaxStepsForCurrentHabit => _habitIndex switch {
        0 => 2250, // Nakaya's Sky Letter
        1 => 2150, // Stellar Fern Dendrite
        2 => 520,  // Hexagonal Prism Plate
        3 => 2100, // Twelve-Rayed Twin
        _ => 780,  // Windowpane Hoarfrost (Eisblumen sweeping border ferns)
    };

    private void EvaluateAtmosphericStratum(
        int step,
        bool isLowerTwin,
        out float beta,
        out float gamma,
        out float terraceH,
        out float facetBarrier,
        out float facetness) {
        switch (_habitIndex) {
            case 0: {
                // Nakaya's Sky Letter:
                //   I (0..420):   Compact glassy hexagonal prism core (~26 cells)
                //   II (420..1260): 6 slender 60-deg dendritic arms (~115 cells)
                //   III (1260..1620): Distinct sectored hexagonal paddles (~24 cells wide)
                //   IV (1620..2250): Delicate planar dendritic tips from paddle corners (~175 cells)!
                if (step < 420) {
                    beta = 0.52f;
                    gamma = 0.0055f;
                    terraceH = 1.52f;
                    facetBarrier = 0.48f;
                    facetness = 0.95f;
                } else if (step < 1260) {
                    beta = 0.73f;
                    gamma = 0.00014f;
                    terraceH = 0.78f;
                    facetBarrier = 0.0f;
                    facetness = 0.10f;
                } else if (step < 1620) {
                    beta = 0.54f;
                    gamma = 0.0062f;
                    terraceH = 1.34f;
                    facetBarrier = 0.44f;
                    facetness = 0.90f;
                } else {
                    beta = 0.72f;
                    gamma = 0.00012f;
                    terraceH = 0.90f;
                    facetBarrier = 0.0f;
                    facetness = 0.15f;
                }
                break;
            }

            case 1: {
                // Stellar Fern Dendrite (-15C supersaturated cloud)
                if (step < 150) {
                    beta = 0.50f;
                    gamma = 0.0048f;
                    terraceH = 1.32f;
                    facetBarrier = 0.36f;
                    facetness = 0.75f;
                } else {
                    beta = 0.76f;
                    gamma = 0.00010f;
                    terraceH = 0.82f;
                    facetBarrier = 0.0f;
                    facetness = 0.08f;
                }
                break;
            }

            case 2: {
                // Hexagonal Prism Plate: low ambient Beta (0.36) + high FacetBarrier (0.58) so face-zip
                // outruns corner nucleation by 3:1 -> 6 unbroken, continuous straight prism facets
                // and 4 nested facet-parallel translucent hexagonal step terraces!
                if (step < 130) {
                    beta = 0.36f;
                    gamma = 0.0085f;
                    terraceH = 0.82f;
                    facetBarrier = 0.58f;
                } else if (step < 260) {
                    beta = 0.36f;
                    gamma = 0.0085f;
                    terraceH = 1.18f;
                    facetBarrier = 0.58f;
                } else if (step < 390) {
                    beta = 0.36f;
                    gamma = 0.0085f;
                    terraceH = 1.54f;
                    facetBarrier = 0.58f;
                } else {
                    beta = 0.36f;
                    gamma = 0.0085f;
                    terraceH = 1.90f;
                    facetBarrier = 0.58f;
                }
                facetness = 0.98f;
                break;
            }

            case 3: {
                // Twelve-Rayed Twin: Upper crystal = slender fern dendrite; Lower 30-deg twin = shorter sectored star-plate!
                if (!isLowerTwin) {
                    if (step < 160) {
                        beta = 0.50f;
                        gamma = 0.0050f;
                        terraceH = 1.44f;
                        facetBarrier = 0.40f;
                        facetness = 0.80f;
                    } else {
                        beta = 0.74f;
                        gamma = 0.00012f;
                        terraceH = 0.92f;
                        facetBarrier = 0.0f;
                        facetness = 0.15f;
                    }
                } else {
                    if (step < 480) {
                        beta = 0.52f;
                        gamma = 0.0055f;
                        terraceH = 1.18f;
                        facetBarrier = 0.46f;
                        facetness = 0.88f;
                    } else if (step < 1420) {
                        beta = 0.69f;
                        gamma = 0.00024f;
                        terraceH = 0.76f;
                        facetBarrier = 0.0f;
                        facetness = 0.20f;
                    } else {
                        beta = 0.54f;
                        gamma = 0.0058f;
                        terraceH = 1.26f;
                        facetBarrier = 0.44f;
                        facetness = 0.85f;
                    }
                }
                break;
            }

            default: {
                beta = 0.64f;
                gamma = 0.0010f;
                terraceH = 1.00f;
                facetBarrier = 0.0f;
                facetness = 0.20f;
                break;
            }
        }

        beta = Math.Clamp(beta * _supersaturationBias, 0.34f, 0.84f);
        gamma = Math.Clamp(gamma * _facetBias, 0.00004f, 0.020f);
        facetBarrier = Math.Clamp(facetBarrier * _facetBias, 0.0f, 0.72f);
    }

    private float ComputeTargetCameraZoom() {
        float progress = Math.Clamp(_totalSteps / (float)MaxStepsForCurrentHabit, 0f, 1f);
        // Calibrated so every mature solitary crystal sits cleanly at ~70% of viewport height!
        float maxZoom = _habitIndex switch {
            0 => 274f, // Nakaya's Sky Letter -> ~70.5% H
            1 => 225f, // Stellar Fern Dendrite -> ~70.5% H
            2 => 415f, // Hexagonal Prism Plate -> ~70.5% H
            3 => 266f, // Twelve-Rayed Twin -> ~70.5% H
            _ => 250f,
        };
        return 62f + (maxZoom - 62f) * MathF.Pow(progress, 0.68f);
    }

    private void ResetSimulation() {
        _needsReset = false;
        _totalSteps = 0;
        _holdTimer = 0f;
        _hexParity = 0;
        _twinParity = 0;
        _brushQueue.Clear();
        int curSeed = _seedSerial++;
        _rng = new Random(curSeed);

        if (CurrentSimMode == 2u) {
            _hoarfrost.Reset(curSeed);
            return;
        }

        EvaluateAtmosphericStratum(0, false, out float b0, out float g0, out float th0, out float fb0, out _);
        UploadParams(1280, 800, b0, g0, th0, fb0, 0u, Vector2.Zero, 0f, 0f, 1.0f);

        uint initCount = 0;
        ID3D11UnorderedAccessView* nullUav = null;
        ID3D11Buffer* cbPtr = _cb.Handle;
        _context.CSSetConstantBuffers(0, 1, &cbPtr);

        ID3D11UnorderedAccessView* uav0 = _hexUav0.Handle;
        _context.CSSetUnorderedAccessViews(0, 1, &uav0, &initCount);
        _context.CSSetShader(_initHexCs.Handle, (ID3D11ClassInstance**)null, 0);
        _context.Dispatch((HexSize + 15) / 16, (HexSize + 15) / 16, 1);
        _context.CSSetUnorderedAccessViews(0, 1, &nullUav, &initCount);

        if (CurrentSimMode == 1u) {
            EvaluateAtmosphericStratum(0, true, out float bT, out float gT, out float thT, out float fbT, out _);
            UploadParams(1280, 800, bT, gT, thT, fbT, 0u, Vector2.Zero, 0f, 0f, -1.0f);
            ID3D11UnorderedAccessView* tUav0 = _twinHexUav0.Handle;
            _context.CSSetUnorderedAccessViews(0, 1, &tUav0, &initCount);
            _context.Dispatch((HexSize + 15) / 16, (HexSize + 15) / 16, 1);
            _context.CSSetUnorderedAccessViews(0, 1, &nullUav, &initCount);
        }

        _cameraZoom = 56f;
    }

    private void UploadHoarfrostTexture() {
        MappedSubresource mapped = default;
        SilkMarshal.ThrowHResult(_context.Map((ID3D11Resource*)_paneDynamicTex.Handle, 0, Map.WriteDiscard, 0, ref mapped));
        int rowBytes = PaneW * sizeof(Vector4);
        fixed (Vector4* srcBase = _hoarfrost.Pixels) {
            for (int y = 0; y < PaneH; y++) {
                byte* dstRow = (byte*)mapped.PData + y * (int)mapped.RowPitch;
                byte* srcRow = (byte*)(srcBase + y * PaneW);
                Buffer.MemoryCopy(srcRow, dstRow, rowBytes, rowBytes);
            }
        }
        _context.Unmap((ID3D11Resource*)_paneDynamicTex.Handle, 0);
    }

    private void AdvanceSimulationSteps(int count) {
        if (count <= 0) {
            return;
        }

        uint mode = CurrentSimMode;
        if (mode == 2u) {
            _hoarfrost.Step(count, _supersaturationBias);
            _totalSteps += count;
            return;
        }

        uint initCount = 0;
        ID3D11UnorderedAccessView* nullUav = null;
        ID3D11ShaderResourceView* nullSrv = null;
        ID3D11Buffer* cbPtr = _cb.Handle;
        _context.CSSetConstantBuffers(0, 1, &cbPtr);

        for (int s = 0; s < count; s++) {
            _stepSerial++;
            _totalSteps++;

            EvaluateAtmosphericStratum(_totalSteps, false, out float betaA, out float gammaA, out float thA, out float fbA, out _);
            UploadParams(1280, 800, betaA, gammaA, thA, fbA, 0u, Vector2.Zero, 0f, 0f, 1.0f);

            ID3D11ShaderResourceView* inSrvA = _hexParity == 0 ? _hexSrv0.Handle : _hexSrv1.Handle;
            ID3D11ShaderResourceView* twinSrvRead = _twinParity == 0 ? _twinHexSrv0.Handle : _twinHexSrv1.Handle;
            ID3D11UnorderedAccessView* outUavA = _hexParity == 0 ? _hexUav1.Handle : _hexUav0.Handle;
            _hexParity ^= 1;

            _context.CSSetShaderResources(0, 1, &inSrvA);
            if (mode == 1u) {
                _context.CSSetShaderResources(2, 1, &twinSrvRead);
            }
            _context.CSSetUnorderedAccessViews(0, 1, &outUavA, &initCount);
            _context.CSSetShader(_stepHexCs.Handle, (ID3D11ClassInstance**)null, 0);
            _context.Dispatch((HexSize + 15) / 16, (HexSize + 15) / 16, 1);

            _context.CSSetUnorderedAccessViews(0, 1, &nullUav, &initCount);
            _context.CSSetShaderResources(0, 1, &nullSrv);
            _context.CSSetShaderResources(2, 1, &nullSrv);

            if (mode == 1u && _totalSteps >= 55) {
                EvaluateAtmosphericStratum(_totalSteps, true, out float betaB, out float gammaB, out float thB, out float fbB, out _);
                UploadParams(1280, 800, betaB, gammaB, thB, fbB, 0u, Vector2.Zero, 0f, 0f, -1.0f);

                ID3D11ShaderResourceView* inSrvB = _twinParity == 0 ? _twinHexSrv0.Handle : _twinHexSrv1.Handle;
                ID3D11ShaderResourceView* mainSrvRead = _hexParity == 0 ? _hexSrv0.Handle : _hexSrv1.Handle;
                ID3D11UnorderedAccessView* outUavB = _twinParity == 0 ? _twinHexUav1.Handle : _twinHexUav0.Handle;
                _twinParity ^= 1;

                _context.CSSetShaderResources(0, 1, &inSrvB);
                _context.CSSetShaderResources(2, 1, &mainSrvRead);
                _context.CSSetUnorderedAccessViews(0, 1, &outUavB, &initCount);
                _context.Dispatch((HexSize + 15) / 16, (HexSize + 15) / 16, 1);

                _context.CSSetUnorderedAccessViews(0, 1, &nullUav, &initCount);
                _context.CSSetShaderResources(0, 1, &nullSrv);
                _context.CSSetShaderResources(2, 1, &nullSrv);
            }
        }
    }

    public void Render(GpuContext ctx, FrameInfo frame) {
        if (_needsReset) {
            ResetSimulation();
        }

        float dt = (float)Math.Clamp(frame.DeltaSeconds, 0.001, 0.05);
        _breathEnergy *= MathF.Exp(-dt * 3.5f);
        _lightAzimuth += dt * 0.075f;

        // Process any interactive seed plantings or warm-breath plumes
        while (_brushQueue.TryDequeue(out PendingSeed bs)) {
            if (CurrentSimMode == 2u) {
                if (bs.Mode == 2u) {
                    _hoarfrost.PlantInteractiveBurst(bs.Uv);
                } else {
                    _hoarfrost.ApplyWarmBreath(bs.Uv, bs.Radius);
                }
                _totalSteps = Math.Min(_totalSteps, MaxStepsForCurrentHabit - 320);
            } else if (bs.Mode == 1u) {
                EvaluateAtmosphericStratum(_totalSteps, false, out float b, out float g, out float th, out float fb, out _);
                UploadParams(ctx.Width, ctx.Height, b, g, th, fb, 1u, bs.Uv, bs.Radius, 0f, 1.0f);
                uint initCount = 0;
                ID3D11ShaderResourceView* inSrv = _hexParity == 0 ? _hexSrv0.Handle : _hexSrv1.Handle;
                ID3D11UnorderedAccessView* outUav = _hexParity == 0 ? _hexUav1.Handle : _hexUav0.Handle;
                _hexParity ^= 1;
                _context.CSSetShaderResources(0, 1, &inSrv);
                _context.CSSetUnorderedAccessViews(0, 1, &outUav, &initCount);
                _context.CSSetShader(_stepHexCs.Handle, (ID3D11ClassInstance**)null, 0);
                _context.Dispatch((HexSize + 15) / 16, (HexSize + 15) / 16, 1);
                ID3D11UnorderedAccessView* nullUav = null;
                ID3D11ShaderResourceView* nullSrv = null;
                _context.CSSetUnorderedAccessViews(0, 1, &nullUav, &initCount);
                _context.CSSetShaderResources(0, 1, &nullSrv);
                _totalSteps = Math.Min(_totalSteps, MaxStepsForCurrentHabit - 320);
            }
        }

        int maxSteps = MaxStepsForCurrentHabit;
        bool activelyGrowing = !_freezeGrowth
            && (CurrentSimMode == 2u ? (_hoarfrost.ActiveTipCount > 0 && _totalSteps < maxSteps) : (_totalSteps < maxSteps));
        if (activelyGrowing) {
            int baseRate = CurrentSimMode == 2u ? 3 : 4;
            int stepsThisFrame = Math.Clamp((int)MathF.Round(baseRate * _growthSpeed), 1, 14);
            stepsThisFrame = Math.Min(stepsThisFrame, maxSteps - _totalSteps);
            AdvanceSimulationSteps(stepsThisFrame);
        } else if (!_freezeGrowth && _autoCycle) {
            _holdTimer += dt;
            if (_holdTimer > 12.0f) {
                _needsReset = true;
            }
        }

        if (CurrentSimMode == 2u) {
            UploadHoarfrostTexture();
        }

        float targetZoom = ComputeTargetCameraZoom();
        _cameraZoom += (targetZoom - _cameraZoom) * (1f - MathF.Exp(-dt * 3.2f));

        EvaluateAtmosphericStratum(_totalSteps, false, out float curBeta, out float curGamma, out float curTerrace, out float curFb, out float facetness);
        float growthAct = activelyGrowing
            ? Math.Clamp(1.0f - (_totalSteps / (float)maxSteps) * 0.45f, 0.15f, 1.0f)
            : 0.0f;
        _audio.Synth.UpdateGrowthState(growthAct, facetness, _breathEnergy);
        _audio.Synth.NotifyFrameRendered();

        int w = Math.Max(1, ctx.Width);
        int h = Math.Max(1, ctx.Height);
        UploadParams(w, h, curBeta, curGamma, curTerrace, curFb, 0u, Vector2.Zero, 0f, 0f, 1.0f);

        ID3D11RenderTargetView* backRtv = ctx.BackbufferRtv.Handle;
        _context.OMSetRenderTargets(1, &backRtv, (ID3D11DepthStencilView*)null);

        Viewport vp = new(0, 0, w, h, 0f, 1f);
        _context.RSSetViewports(1, in vp);
        _context.RSSetState(_rasterNoCull.Handle);
        _context.IASetPrimitiveTopology(D3DPrimitiveTopology.D3DPrimitiveTopologyTrianglelist);

        ID3D11Buffer* cbPtr = _cb.Handle;
        _context.VSSetConstantBuffers(0, 1, &cbPtr);
        _context.PSSetConstantBuffers(0, 1, &cbPtr);

        ID3D11SamplerState* samp = _linearClamp.Handle;
        _context.PSSetSamplers(0, 1, &samp);

        ID3D11ShaderResourceView* activeSrv = CurrentSimMode == 2u
            ? _paneDynamicSrv.Handle
            : (_hexParity == 0 ? _hexSrv0.Handle : _hexSrv1.Handle);
        ID3D11ShaderResourceView* twinSrv = _twinParity == 0 ? _twinHexSrv0.Handle : _twinHexSrv1.Handle;
        _context.PSSetShaderResources(0, 1, &activeSrv);
        if (CurrentSimMode == 1u) {
            _context.PSSetShaderResources(2, 1, &twinSrv);
        }

        _context.VSSetShader(_fullscreenVs.Handle, (ID3D11ClassInstance**)null, 0);
        _context.PSSetShader(_renderPs.Handle, (ID3D11ClassInstance**)null, 0);
        _context.Draw(3, 0);

        ID3D11ShaderResourceView* nullSrvOut = null;
        _context.PSSetShaderResources(0, 1, &nullSrvOut);
        _context.PSSetShaderResources(2, 1, &nullSrvOut);
    }

    private void UploadParams(
        int width,
        int height,
        float beta,
        float gamma,
        float terraceH,
        float facetBarrier,
        uint brushMode,
        Vector2 brushUv,
        float brushRadius,
        float brushAngle,
        float twinSign) {
        FrostParams p = new() {
            Resolution = new Vector2(Math.Max(1, width), Math.Max(1, height)),
            HexW = HexSize,
            HexH = HexSize,
            PaneW = PaneW,
            PaneH = PaneH,
            SimMode = CurrentSimMode,
            LightPalette = (uint)_lightingIndex,
            Beta = beta,
            Gamma = gamma,
            TerraceHeight = terraceH,
            FacetBarrier = facetBarrier,
            CameraZoom = _cameraZoom,
            LightAzimuth = _lightAzimuth,
            StepSerial = _stepSerial,
            BrushMode = brushMode,
            BrushUv = brushUv,
            BrushRadius = brushRadius,
            BrushAngle = brushAngle,
            TwinSign = twinSign,
            Pad0 = Vector3.Zero,
        };

        MappedSubresource mapped = default;
        SilkMarshal.ThrowHResult(_context.Map((ID3D11Resource*)_cb.Handle, 0, Map.WriteDiscard, 0, ref mapped));
        *(FrostParams*)mapped.PData = p;
        _context.Unmap((ID3D11Resource*)_cb.Handle, 0);
    }

    public void PointerDown(float x, float y, int width, int height) {
        int w = Math.Max(1, width);
        int h = Math.Max(1, height);
        float pan = Math.Clamp((x / w) * 2f - 1f, -0.8f, 0.8f);

        if (CurrentSimMode == 2u) {
            Vector2 uv = ScreenToPaneUv(x, y, w, h);
            float ang = (float)(_rng.NextDouble() * Math.PI * 2.0);
            _brushQueue.Enqueue(new PendingSeed {
                Mode = 2u,
                Uv = uv,
                Radius = 0.016f,
                Angle = ang,
            });
            _audio.Synth.TriggerCrystalChime(0.35f, pan, 0.85f);
        } else {
            Vector2 hexNorm = ScreenToHexNorm(x, y, w, h);
            _brushQueue.Enqueue(new PendingSeed {
                Mode = 1u,
                Uv = hexNorm,
                Radius = 0.14f,
                Angle = 0f,
            });
            _breathEnergy = 0.65f;
            _audio.Synth.TriggerCrystalChime(Math.Clamp(hexNorm.Length(), 0.15f, 0.95f), pan, 0.68f);
        }
    }

    public void PointerDrag(float x, float y, int width, int height) {
        int w = Math.Max(1, width);
        int h = Math.Max(1, height);
        _breathEnergy = 0.90f;

        if (CurrentSimMode == 2u) {
            Vector2 uv = ScreenToPaneUv(x, y, w, h);
            _brushQueue.Enqueue(new PendingSeed {
                Mode = 1u,
                Uv = uv,
                Radius = 0.068f,
                Angle = 0f,
            });
        } else {
            Vector2 hexNorm = ScreenToHexNorm(x, y, w, h);
            _brushQueue.Enqueue(new PendingSeed {
                Mode = 1u,
                Uv = hexNorm,
                Radius = 0.13f,
                Angle = 0f,
            });
        }
    }

    public void PointerUp() {
    }

    private static Vector2 ScreenToPaneUv(float x, float y, int w, int h) {
        float winAspect = w / (float)h;
        float paneAspect = PaneW / (float)PaneH;
        float ux = x / w;
        float uy = y / h;
        if (winAspect > paneAspect) {
            uy = (uy - 0.5f) * (paneAspect / winAspect) + 0.5f;
        } else {
            ux = (ux - 0.5f) * (winAspect / paneAspect) + 0.5f;
        }
        return new Vector2(Math.Clamp(ux, 0.02f, 0.98f), Math.Clamp(uy, 0.02f, 0.98f));
    }

    private Vector2 ScreenToHexNorm(float x, float y, int w, int h) {
        float winAspect = w / (float)h;
        float ndcX = (x / w) * 2f - 1f;
        float ndcY = 1f - (y / h) * 2f;
        float maxR = (HexSize / 2) - 6;
        return new Vector2(ndcX * winAspect * _cameraZoom / maxR, ndcY * _cameraZoom / maxR);
    }

    public void Dispose() {
        _audio.Dispose();

        _paneDynamicSrv.Dispose();
        _paneDynamicTex.Dispose();

        _twinHexSrv1.Dispose();
        _twinHexUav1.Dispose();
        _twinHexTex1.Dispose();

        _twinHexSrv0.Dispose();
        _twinHexUav0.Dispose();
        _twinHexTex0.Dispose();

        _hexSrv1.Dispose();
        _hexUav1.Dispose();
        _hexTex1.Dispose();

        _hexSrv0.Dispose();
        _hexUav0.Dispose();
        _hexTex0.Dispose();

        _rasterNoCull.Dispose();
        _linearClamp.Dispose();
        _cb.Dispose();

        _renderPs.Dispose();
        _fullscreenVs.Dispose();
        _stepPaneCs.Dispose();
        _paneFluxCs.Dispose();
        _stampPaneCs.Dispose();
        _initPaneCs.Dispose();
        _stepHexCs.Dispose();
        _initHexCs.Dispose();
    }
}
