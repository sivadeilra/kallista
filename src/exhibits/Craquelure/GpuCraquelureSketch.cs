using System.Numerics;
using System.Runtime.InteropServices;
using Kallista.Canvas;
using Kallista.Gpu;
using Silk.NET.Core.Native;
using Silk.NET.Direct3D11;
using Silk.NET.DXGI;

/// <summary>
/// Craquelure — Stress-tensor fracture networks, emergent 90-degree porcelain T-junctions,
/// Kintsugi capillary gold, and 120-degree basalt columns on Direct3D 11, voiced by
/// singing kai-pian celadon porcelain resonances.
/// </summary>
public sealed unsafe class GpuCraquelureSketch : IGpuSketch, IConfigurableSketch, IPointerSketch {
    private static readonly string[] MaterialNames = {
        "Song Ge Celadon",
        "Kintsugi Urushi",
        "Columnar Basalt",
        "Ivory & Cobalt",
    };

    private static readonly string[] LensNames = {
        "Pure Surface",
        "Principal Tension",
        "Photoelastic",
    };

    private static readonly string[] CycleNames = {
        "Single Kiln Cool",
        "Auto Re-fire",
        "Quench Fresh Now",
    };

    public string Title => "Kallista · Craquelure";

    private GlazePreset _preset = GlazePreset.SongGeCeladon;
    private int _stressOverlayIndex;
    private bool _autoRefire;
    private float _coolingSpeed = 1.00f;
    private float _tensionScale = 1.00f;
    private float _stainRate = 1.00f;
    private float _glazeGloss = 1.00f;
    private float _soundVolume = 0.52f;
    private float _lightAzimuth = 0.72f;

    private SketchOption? _cycleOption;

    public IReadOnlyList<SketchOption> Options {
        get {
            _cycleOption ??= new SketchOption {
                Name = "Kiln",
                Choices = CycleNames,
                DefaultIndex = 0,
                OnSelected = i => {
                    if (i == 2) {
                        _solver.Reset(_preset);
                        _audio.Synth.TriggerCrackPing(0.88f, 0f, 0.75f);
                    } else {
                        _autoRefire = i == 1;
                        _solver.SetParameters(_coolingSpeed, _tensionScale, _stainRate, _autoRefire);
                    }
                },
            };

            return new[] {
                new SketchOption {
                    Name = "Vessel",
                    Choices = MaterialNames,
                    DefaultIndex = 0,
                    OnSelected = i => {
                        _preset = (GlazePreset)Math.Clamp(i, 0, MaterialNames.Length - 1);
                        _audio.Synth.SetMaterialMode((int)_preset);
                        _solver.Reset(_preset);
                    },
                },
                new SketchOption {
                    Name = "View",
                    Choices = LensNames,
                    DefaultIndex = 0,
                    OnSelected = i => _stressOverlayIndex = Math.Clamp(i, 0, LensNames.Length - 1),
                },
                _cycleOption,
            };
        }
    }

    public IReadOnlyList<SketchSlider> Sliders => new[] {
        new SketchSlider {
            Name = "Cool Rate",
            Min = 0.20,
            Max = 2.60,
            Default = 1.00,
            Format = "0.00x",
            OnChanged = v => {
                _coolingSpeed = (float)v;
                _solver.SetParameters(_coolingSpeed, _tensionScale, _stainRate, _autoRefire);
            },
        },
        new SketchSlider {
            Name = "Shrinkage",
            Min = 0.45,
            Max = 1.85,
            Default = 1.00,
            Format = "0.00x",
            OnChanged = v => {
                _tensionScale = (float)v;
                _solver.SetParameters(_coolingSpeed, _tensionScale, _stainRate, _autoRefire);
            },
        },
        new SketchSlider {
            Name = "Stain Flow",
            Min = 0.00,
            Max = 2.40,
            Default = 1.00,
            Format = "0.00x",
            OnChanged = v => {
                _stainRate = (float)v;
                _solver.SetParameters(_coolingSpeed, _tensionScale, _stainRate, _autoRefire);
            },
        },
        new SketchSlider {
            Name = "Sound",
            Min = 0.00,
            Max = 1.00,
            Default = 0.52,
            Format = "0.00",
            OnChanged = v => {
                _soundVolume = (float)v;
                _audio.Synth.SetVolume(_soundVolume);
            },
        },
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct CraquelureParams {
        public Vector2 Resolution;
        public Vector2 WorldHalfExtent;
        public Vector2 TileGridSize;
        public float Time;
        public uint MaterialMode;
        public uint StressOverlay;
        public float LightAzimuth;
        public float RakingElevation;
        public float GlazeGloss;
    }

    private readonly GlazeElasticSolver _solver = new();
    private readonly FractureAudioEngine _audio = new();

    private ComPtr<ID3D11Device> _device;
    private ComPtr<ID3D11DeviceContext> _context;
    private ComPtr<ID3D11VertexShader> _vs;
    private ComPtr<ID3D11PixelShader> _ps;
    private ComPtr<ID3D11Buffer> _cb;
    private ComPtr<ID3D11SamplerState> _linearClamp;
    private ComPtr<ID3D11RasterizerState> _rasterNoCull;

    private ComPtr<ID3D11Texture2D> _fieldTex;
    private ComPtr<ID3D11ShaderResourceView> _fieldSrv;

    private ComPtr<ID3D11Buffer> _segBuf;
    private ComPtr<ID3D11ShaderResourceView> _segSrv;

    private ComPtr<ID3D11Buffer> _tileRangeBuf;
    private ComPtr<ID3D11ShaderResourceView> _tileRangeSrv;

    private ComPtr<ID3D11Buffer> _tileIdxBuf;
    private ComPtr<ID3D11ShaderResourceView> _tileIdxSrv;

    private bool _freezeStepping;

    internal void SetFreezeStepping(bool freeze) {
        _freezeStepping = freeze;
    }

    internal string GetDiagnosticStats() => _solver.GetTelemetry();

    internal void LoadPresetDeterministic(GlazePreset preset, int seed, int warmupSteps, int settleSteps = 140, float dtStep = 0.032f) {
        _preset = preset;
        _audio.Synth.SetMaterialMode((int)preset);
        _solver.Reset(preset, seed);
        for (int i = 0; i < warmupSteps; i++) {
            _solver.Step(dtStep, allowNucleation: true);
            while (_solver.TryDequeuePing(out _)) {
            }
        }
        for (int i = 0; i < settleSteps; i++) {
            _solver.Step(dtStep, allowNucleation: false);
            while (_solver.TryDequeuePing(out _)) {
            }
        }
    }

    public void Initialize(GpuContext ctx) {
        _device = ctx.Device;
        _context = ctx.Context;

        string src = CraquelureShaders.Source;
        byte[] vsBytes = ctx.Compile(src, "FullscreenVS", "vs_5_0", "Craquelure");
        byte[] psBytes = ctx.Compile(src, "CraquelurePS", "ps_5_0", "Craquelure");

        fixed (byte* p = vsBytes) {
            SilkMarshal.ThrowHResult(_device.CreateVertexShader(p, (nuint)vsBytes.Length, (ID3D11ClassLinkage*)null, _vs.GetAddressOf()));
        }
        fixed (byte* p = psBytes) {
            SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)psBytes.Length, (ID3D11ClassLinkage*)null, _ps.GetAddressOf()));
        }

        CreateGpuBuffers();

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

        _audio.Synth.SetVolume(_soundVolume);
        _audio.Start();
    }

    private void CreateGpuBuffers() {
        BufferDesc cbDesc = new() {
            ByteWidth = (uint)((sizeof(CraquelureParams) + 15) & ~15),
            Usage = Usage.Dynamic,
            BindFlags = (uint)BindFlag.ConstantBuffer,
            CPUAccessFlags = (uint)CpuAccessFlag.Write,
        };
        SilkMarshal.ThrowHResult(_device.CreateBuffer(in cbDesc, (SubresourceData*)null, _cb.GetAddressOf()));

        Texture2DDesc td = new() {
            Width = GlazeElasticSolver.GridW,
            Height = GlazeElasticSolver.GridH,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.FormatR32G32B32A32Float,
            SampleDesc = new SampleDesc(1, 0),
            Usage = Usage.Dynamic,
            BindFlags = (uint)BindFlag.ShaderResource,
            CPUAccessFlags = (uint)CpuAccessFlag.Write,
        };
        SilkMarshal.ThrowHResult(_device.CreateTexture2D(in td, (SubresourceData*)null, _fieldTex.GetAddressOf()));
        SilkMarshal.ThrowHResult(_device.CreateShaderResourceView((ID3D11Resource*)_fieldTex.Handle, (ShaderResourceViewDesc*)null, _fieldSrv.GetAddressOf()));

        CreateStructuredBuffer(
            GlazeElasticSolver.MaxSegments,
            (uint)sizeof(CrackSegGpu),
            out _segBuf,
            out _segSrv);

        CreateStructuredBuffer(
            GlazeElasticSolver.TileCols * GlazeElasticSolver.TileRows,
            (uint)sizeof(TileRangeGpu),
            out _tileRangeBuf,
            out _tileRangeSrv);

        CreateStructuredBuffer(
            GlazeElasticSolver.MaxTileRefs,
            sizeof(uint),
            out _tileIdxBuf,
            out _tileIdxSrv);
    }

    private void CreateStructuredBuffer(
        int count,
        uint stride,
        out ComPtr<ID3D11Buffer> buf,
        out ComPtr<ID3D11ShaderResourceView> srv) {
        buf = default;
        srv = default;

        BufferDesc bd = new() {
            ByteWidth = (uint)count * stride,
            Usage = Usage.Dynamic,
            BindFlags = (uint)BindFlag.ShaderResource,
            CPUAccessFlags = (uint)CpuAccessFlag.Write,
            MiscFlags = (uint)ResourceMiscFlag.BufferStructured,
            StructureByteStride = stride,
        };
        SilkMarshal.ThrowHResult(_device.CreateBuffer(in bd, (SubresourceData*)null, buf.GetAddressOf()));

        ShaderResourceViewDesc sd = new() {
            Format = Format.FormatUnknown,
            ViewDimension = D3DSrvDimension.D3DSrvDimensionBuffer,
            Anonymous = new ShaderResourceViewDescUnion {
                Buffer = new BufferSrv {
                    FirstElement = 0,
                    NumElements = (uint)count,
                },
            },
        };
        SilkMarshal.ThrowHResult(_device.CreateShaderResourceView((ID3D11Resource*)buf.Handle, in sd, srv.GetAddressOf()));
    }

    public void Resize(GpuContext ctx) {
    }

    public void Render(GpuContext ctx, FrameInfo frame) {
        float dt = (float)Math.Clamp(frame.DeltaSeconds, 0.001, 0.045);
        if (!_freezeStepping) {
            _solver.Step(dt);
        }

        int pingBudget = 3;
        while (_solver.TryDequeuePing(out GlazeElasticSolver.PingEvent ev)) {
            if (pingBudget-- > 0) {
                _audio.Synth.TriggerCrackPing(ev.ShardScale, ev.Pan, ev.Intensity);
            }
        }
        _audio.Synth.SetActiveTension(_solver.MeanActiveStress);
        _audio.Synth.NotifyFrameRendered();

        // Gently orbit raking gallery light so specular crack-lip catchlights breathe subtly
        _lightAzimuth += dt * 0.065f;

        UploadFieldTexture();
        UploadDynamicBuffer(_segBuf, _solver.GpuSegments.AsSpan(0, Math.Max(1, _solver.SegmentCount)));
        UploadDynamicBuffer(_tileRangeBuf, _solver.GpuTileRanges.AsSpan());
        UploadDynamicBuffer(_tileIdxBuf, _solver.GpuTileIndices.AsSpan(0, Math.Max(1, _solver.GpuTileIndexCount)));

        int w = Math.Max(1, ctx.Width);
        int h = Math.Max(1, ctx.Height);
        CraquelureParams cbData = new() {
            Resolution = new Vector2(w, h),
            WorldHalfExtent = new Vector2(GlazeElasticSolver.HalfW, GlazeElasticSolver.HalfH),
            TileGridSize = new Vector2(GlazeElasticSolver.TileCols, GlazeElasticSolver.TileRows),
            Time = _solver.SimTime,
            MaterialMode = (uint)_preset,
            StressOverlay = (uint)_stressOverlayIndex,
            LightAzimuth = _lightAzimuth,
            RakingElevation = _preset == GlazePreset.ColumnarBasalt ? 0.36f : 0.44f,
            GlazeGloss = _glazeGloss,
        };

        MappedSubresource cbMap = default;
        SilkMarshal.ThrowHResult(_context.Map((ID3D11Resource*)_cb.Handle, 0, Map.WriteDiscard, 0, ref cbMap));
        *(CraquelureParams*)cbMap.PData = cbData;
        _context.Unmap((ID3D11Resource*)_cb.Handle, 0);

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

        ID3D11ShaderResourceView** srvs = stackalloc ID3D11ShaderResourceView*[4] {
            _fieldSrv.Handle,
            _segSrv.Handle,
            _tileRangeSrv.Handle,
            _tileIdxSrv.Handle,
        };
        _context.PSSetShaderResources(0, 4, srvs);

        _context.VSSetShader(_vs.Handle, (ID3D11ClassInstance**)null, 0);
        _context.PSSetShader(_ps.Handle, (ID3D11ClassInstance**)null, 0);
        _context.Draw(3, 0);

        ID3D11ShaderResourceView** nullSrvs = stackalloc ID3D11ShaderResourceView*[4] {
            null,
            null,
            null,
            null,
        };
        _context.PSSetShaderResources(0, 4, nullSrvs);
    }

    private void UploadFieldTexture() {
        MappedSubresource mapped = default;
        SilkMarshal.ThrowHResult(_context.Map((ID3D11Resource*)_fieldTex.Handle, 0, Map.WriteDiscard, 0, ref mapped));
        int rowBytes = GlazeElasticSolver.GridW * sizeof(Vector4);
        fixed (Vector4* srcBase = _solver.FieldTexData) {
            for (int y = 0; y < GlazeElasticSolver.GridH; y++) {
                byte* dstRow = (byte*)mapped.PData + y * (int)mapped.RowPitch;
                byte* srcRow = (byte*)(srcBase + y * GlazeElasticSolver.GridW);
                Buffer.MemoryCopy(srcRow, dstRow, rowBytes, rowBytes);
            }
        }
        _context.Unmap((ID3D11Resource*)_fieldTex.Handle, 0);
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

    private static Vector2 ScreenToWorld(float x, float y, int width, int height) {
        int w = Math.Max(1, width);
        int h = Math.Max(1, height);
        float winAspect = w / (float)h;
        float domainAspect = GlazeElasticSolver.ViewHalfW / GlazeElasticSolver.ViewHalfH;
        float ndcX = (x / w) * 2f - 1f;
        float ndcY = 1f - (y / h) * 2f;

        if (winAspect >= domainAspect) {
            float coverScale = GlazeElasticSolver.ViewHalfW / (GlazeElasticSolver.ViewHalfH * winAspect);
            return new Vector2(ndcX * GlazeElasticSolver.ViewHalfH * winAspect * coverScale, ndcY * GlazeElasticSolver.ViewHalfH * coverScale);
        } else {
            float coverScale = GlazeElasticSolver.ViewHalfH / (GlazeElasticSolver.ViewHalfW / winAspect);
            return new Vector2(ndcX * GlazeElasticSolver.ViewHalfW * coverScale, ndcY * (GlazeElasticSolver.ViewHalfW / winAspect) * coverScale);
        }
    }

    public void PointerDown(float x, float y, int width, int height) {
        _solver.OnPointerDown(ScreenToWorld(x, y, width, height));
    }

    public void PointerDrag(float x, float y, int width, int height) {
        _solver.OnPointerDrag(ScreenToWorld(x, y, width, height));
    }

    public void PointerUp() {
    }

    public void Dispose() {
        _audio.Dispose();
        _tileIdxSrv.Dispose();
        _tileIdxBuf.Dispose();
        _tileRangeSrv.Dispose();
        _tileRangeBuf.Dispose();
        _segSrv.Dispose();
        _segBuf.Dispose();
        _fieldSrv.Dispose();
        _fieldTex.Dispose();
        _rasterNoCull.Dispose();
        _linearClamp.Dispose();
        _cb.Dispose();
        _ps.Dispose();
        _vs.Dispose();
    }
}
