using System.Numerics;
using System.Runtime.InteropServices;
using Kallista.Canvas;
using Kallista.Gpu;
using Silk.NET.Core.Native;
using Silk.NET.Direct3D11;
using Silk.NET.DXGI;

/// <summary>
/// Caustic — Refractive catastrophe optics, Cauchy chromatic dispersion, and Fresnel
/// reflections on Direct3D 11, voiced by a Benjamin Franklin glass armonica.
/// </summary>
public sealed unsafe class GpuCausticSketch : IGpuSketch, IConfigurableSketch, IPointerSketch {
    private const int RayCount = 24_576;
    private const int MaxBounces = 24;
    private const int ThreadGroupSize = 256;

    private static readonly string[] SceneNames = {
        "Newton's Experimentum",
        "Catastrophe Bench",
        "Descartes' Raindrop",
        "Teacup Nephroid",
        "Whispering Gallery",
    };

    private static readonly string[] LightNames = {
        "Scene Default",
        "Collimated Slit",
        "Parallel Sheet",
        "Point Lantern",
        "Twin Shafts",
    };

    private static readonly string[] GlassOutlineNames = {
        "Subtle Crystal",
        "Pure Light Only",
        "Bright Contours",
    };

    public string Title => "Kallista · Caustic";

    private int _sceneIndex;
    private int _glassOutlineIndex;
    private float _dispersionScale = 1.00f;
    private float _radiance = 1.00f;
    private float _driftSpeed = 1.00f;
    private float _soundVolume = 0.50f;

    public IReadOnlyList<SketchOption> Options => new[] {
        new SketchOption {
            Name = "Bench",
            Choices = SceneNames,
            DefaultIndex = 0,
            OnSelected = i => {
                _sceneIndex = Math.Clamp(i, 0, SceneNames.Length - 1);
                _bench.LoadScene(_sceneIndex);
                _resetHistory = true;
                _audio.Synth.TriggerGlassGlint(_sceneIndex, 0f, 0.65f);
            },
        },
        new SketchOption {
            Name = "Source",
            Choices = LightNames,
            DefaultIndex = 0,
            OnSelected = i => {
                _bench.SetLightModeOverride(Math.Clamp(i, 0, LightNames.Length - 1));
                _resetHistory = true;
            },
        },
        new SketchOption {
            Name = "Glass",
            Choices = GlassOutlineNames,
            DefaultIndex = 0,
            OnSelected = i => _glassOutlineIndex = Math.Clamp(i, 0, GlassOutlineNames.Length - 1),
        },
    };

    public IReadOnlyList<SketchSlider> Sliders => new[] {
        new SketchSlider {
            Name = "Disperse",
            Min = 0.00,
            Max = 2.50,
            Default = 1.00,
            Format = "0.00x",
            OnChanged = v => {
                _dispersionScale = (float)v;
                _resetHistory = false;
            },
        },
        new SketchSlider {
            Name = "Radiance",
            Min = 0.30,
            Max = 2.40,
            Default = 1.00,
            Format = "0.00",
            OnChanged = v => _radiance = (float)v,
        },
        new SketchSlider {
            Name = "Drift",
            Min = 0.00,
            Max = 2.50,
            Default = 1.00,
            Format = "0.00x",
            OnChanged = v => _driftSpeed = (float)v,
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
    private struct CausticParams {
        public Vector2 WorldHalfExtent;
        public Vector2 Resolution;
        public Vector2 BeamOrigin;
        public float BeamAngle;
        public float BeamHalfWidth;
        public float BeamSpread;
        public uint LightMode;
        public uint ElementCount;
        public uint RayCount;
        public uint FrameIndex;
        public float Radiance;
        public float TemporalBlend;
        public float Exposure;
        public float BloomStrength;
        public float GlassVisibility;
        public Vector2 Pad;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RaySegGpu {
        public Vector4 P0P1;
        public Vector4 ColorWidth;
    }

    private readonly OpticalBench _bench = new();
    private readonly CausticAudioEngine _audio = new();
    private readonly OpticElementGpu[] _elementsCpu = new OpticElementGpu[OpticalBench.MaxElements];

    private uint _frameCounter;
    private bool _resetHistory = true;
    private int _accumParity;
    private int _lastW = 1280;
    private int _lastH = 800;
    private float _rubEnergy;

    // D3D11 resources
    private ComPtr<ID3D11Device> _device;
    private ComPtr<ID3D11DeviceContext> _context;

    private ComPtr<ID3D11ComputeShader> _traceCs;
    private ComPtr<ID3D11VertexShader> _beamVs;
    private ComPtr<ID3D11PixelShader> _beamPs;
    private ComPtr<ID3D11VertexShader> _fullscreenVs;
    private ComPtr<ID3D11PixelShader> _temporalPs;
    private ComPtr<ID3D11PixelShader> _glassOverlayPs;
    private ComPtr<ID3D11PixelShader> _brightPs;
    private ComPtr<ID3D11PixelShader> _blurHPs;
    private ComPtr<ID3D11PixelShader> _blurVPs;
    private ComPtr<ID3D11PixelShader> _tonemapPs;

    private ComPtr<ID3D11Buffer> _cb;
    private ComPtr<ID3D11Buffer> _elemBuf;
    private ComPtr<ID3D11ShaderResourceView> _elemSrv;
    private ComPtr<ID3D11Buffer> _raySegBuf;
    private ComPtr<ID3D11UnorderedAccessView> _raySegUav;
    private ComPtr<ID3D11ShaderResourceView> _raySegSrv;

    private ComPtr<ID3D11BlendState> _additiveBlend;
    private ComPtr<ID3D11RasterizerState> _rasterNoCull;
    private ComPtr<ID3D11SamplerState> _linearClamp;

    private ComPtr<ID3D11Texture2D> _instantTex;
    private ComPtr<ID3D11RenderTargetView> _instantRtv;
    private ComPtr<ID3D11ShaderResourceView> _instantSrv;

    private ComPtr<ID3D11Texture2D> _accumTex0;
    private ComPtr<ID3D11RenderTargetView> _accumRtv0;
    private ComPtr<ID3D11ShaderResourceView> _accumSrv0;

    private ComPtr<ID3D11Texture2D> _accumTex1;
    private ComPtr<ID3D11RenderTargetView> _accumRtv1;
    private ComPtr<ID3D11ShaderResourceView> _accumSrv1;

    private ComPtr<ID3D11Texture2D> _sceneHdrTex;
    private ComPtr<ID3D11RenderTargetView> _sceneHdrRtv;
    private ComPtr<ID3D11ShaderResourceView> _sceneHdrSrv;

    private ComPtr<ID3D11Texture2D> _bloomTexA;
    private ComPtr<ID3D11RenderTargetView> _bloomRtvA;
    private ComPtr<ID3D11ShaderResourceView> _bloomSrvA;

    private ComPtr<ID3D11Texture2D> _bloomTexB;
    private ComPtr<ID3D11RenderTargetView> _bloomRtvB;
    private ComPtr<ID3D11ShaderResourceView> _bloomSrvB;
    private int _bloomW;
    private int _bloomH;

    internal void SetDriftForCapture(float drift) {
        _driftSpeed = drift;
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
        string src = CausticShaders.Source;
        byte[] tCs = ctx.Compile(src, "TraceRaysCS", "cs_5_0", "Caustic");
        byte[] bVs = ctx.Compile(src, "BeamVS", "vs_5_0", "Caustic");
        byte[] bPs = ctx.Compile(src, "BeamPS", "ps_5_0", "Caustic");
        byte[] fVs = ctx.Compile(src, "FullscreenVS", "vs_5_0", "Caustic");
        byte[] aPs = ctx.Compile(src, "TemporalAccumPS", "ps_5_0", "Caustic");
        byte[] gPs = ctx.Compile(src, "GlassOverlayPS", "ps_5_0", "Caustic");
        byte[] brPs = ctx.Compile(src, "BrightPS", "ps_5_0", "Caustic");
        byte[] bhPs = ctx.Compile(src, "BlurHPS", "ps_5_0", "Caustic");
        byte[] bvPs = ctx.Compile(src, "BlurVPS", "ps_5_0", "Caustic");
        byte[] tmPs = ctx.Compile(src, "TonemapPS", "ps_5_0", "Caustic");

        fixed (byte* p = tCs) SilkMarshal.ThrowHResult(_device.CreateComputeShader(p, (nuint)tCs.Length, (ID3D11ClassLinkage*)null, _traceCs.GetAddressOf()));
        fixed (byte* p = bVs) SilkMarshal.ThrowHResult(_device.CreateVertexShader(p, (nuint)bVs.Length, (ID3D11ClassLinkage*)null, _beamVs.GetAddressOf()));
        fixed (byte* p = bPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)bPs.Length, (ID3D11ClassLinkage*)null, _beamPs.GetAddressOf()));
        fixed (byte* p = fVs) SilkMarshal.ThrowHResult(_device.CreateVertexShader(p, (nuint)fVs.Length, (ID3D11ClassLinkage*)null, _fullscreenVs.GetAddressOf()));
        fixed (byte* p = aPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)aPs.Length, (ID3D11ClassLinkage*)null, _temporalPs.GetAddressOf()));
        fixed (byte* p = gPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)gPs.Length, (ID3D11ClassLinkage*)null, _glassOverlayPs.GetAddressOf()));
        fixed (byte* p = brPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)brPs.Length, (ID3D11ClassLinkage*)null, _brightPs.GetAddressOf()));
        fixed (byte* p = bhPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)bhPs.Length, (ID3D11ClassLinkage*)null, _blurHPs.GetAddressOf()));
        fixed (byte* p = bvPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)bvPs.Length, (ID3D11ClassLinkage*)null, _blurVPs.GetAddressOf()));
        fixed (byte* p = tmPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)tmPs.Length, (ID3D11ClassLinkage*)null, _tonemapPs.GetAddressOf()));
    }

    private void CreateBuffers() {
        BufferDesc cbDesc = new() {
            ByteWidth = (uint)((sizeof(CausticParams) + 15) & ~15),
            Usage = Usage.Dynamic,
            BindFlags = (uint)BindFlag.ConstantBuffer,
            CPUAccessFlags = (uint)CpuAccessFlag.Write,
        };
        SilkMarshal.ThrowHResult(_device.CreateBuffer(in cbDesc, (SubresourceData*)null, _cb.GetAddressOf()));

        BufferDesc eDesc = new() {
            ByteWidth = (uint)(OpticalBench.MaxElements * sizeof(OpticElementGpu)),
            Usage = Usage.Dynamic,
            BindFlags = (uint)BindFlag.ShaderResource,
            CPUAccessFlags = (uint)CpuAccessFlag.Write,
            MiscFlags = (uint)ResourceMiscFlag.BufferStructured,
            StructureByteStride = (uint)sizeof(OpticElementGpu),
        };
        SilkMarshal.ThrowHResult(_device.CreateBuffer(in eDesc, (SubresourceData*)null, _elemBuf.GetAddressOf()));

        ShaderResourceViewDesc eSrvDesc = new() {
            Format = Format.FormatUnknown,
            ViewDimension = D3DSrvDimension.D3DSrvDimensionBuffer,
            Anonymous = new ShaderResourceViewDescUnion {
                Buffer = new BufferSrv {
                    FirstElement = 0,
                    NumElements = OpticalBench.MaxElements,
                },
            },
        };
        SilkMarshal.ThrowHResult(_device.CreateShaderResourceView((ID3D11Resource*)_elemBuf.Handle, in eSrvDesc, _elemSrv.GetAddressOf()));

        uint totalSegs = RayCount * MaxBounces;
        BufferDesc rDesc = new() {
            ByteWidth = totalSegs * (uint)sizeof(RaySegGpu),
            Usage = Usage.Default,
            BindFlags = (uint)(BindFlag.ShaderResource | BindFlag.UnorderedAccess),
            MiscFlags = (uint)ResourceMiscFlag.BufferStructured,
            StructureByteStride = (uint)sizeof(RaySegGpu),
        };
        SilkMarshal.ThrowHResult(_device.CreateBuffer(in rDesc, (SubresourceData*)null, _raySegBuf.GetAddressOf()));

        ShaderResourceViewDesc rSrvDesc = new() {
            Format = Format.FormatUnknown,
            ViewDimension = D3DSrvDimension.D3DSrvDimensionBuffer,
            Anonymous = new ShaderResourceViewDescUnion {
                Buffer = new BufferSrv {
                    FirstElement = 0,
                    NumElements = totalSegs,
                },
            },
        };
        SilkMarshal.ThrowHResult(_device.CreateShaderResourceView((ID3D11Resource*)_raySegBuf.Handle, in rSrvDesc, _raySegSrv.GetAddressOf()));

        UnorderedAccessViewDesc rUavDesc = new() {
            Format = Format.FormatUnknown,
            ViewDimension = UavDimension.Buffer,
            Anonymous = new UnorderedAccessViewDescUnion {
                Buffer = new BufferUav {
                    FirstElement = 0,
                    NumElements = totalSegs,
                },
            },
        };
        SilkMarshal.ThrowHResult(_device.CreateUnorderedAccessView((ID3D11Resource*)_raySegBuf.Handle, in rUavDesc, _raySegUav.GetAddressOf()));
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
        _lastW = w;
        _lastH = h;
        _bloomW = Math.Max(1, w / 2);
        _bloomH = Math.Max(1, h / 2);

        CreateRenderTexture(w, h, out _instantTex, out _instantRtv, out _instantSrv);
        CreateRenderTexture(w, h, out _accumTex0, out _accumRtv0, out _accumSrv0);
        CreateRenderTexture(w, h, out _accumTex1, out _accumRtv1, out _accumSrv1);
        CreateRenderTexture(w, h, out _sceneHdrTex, out _sceneHdrRtv, out _sceneHdrSrv);
        CreateRenderTexture(_bloomW, _bloomH, out _bloomTexA, out _bloomRtvA, out _bloomSrvA);
        CreateRenderTexture(_bloomW, _bloomH, out _bloomTexB, out _bloomRtvB, out _bloomSrvB);

        _resetHistory = true;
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

    public void Render(GpuContext ctx, FrameInfo frame) {
        float dt = (float)Math.Clamp(frame.DeltaSeconds, 0.0005, 0.05);
        _bench.Step(dt, _driftSpeed);
        _bench.PackGpuElements(_dispersionScale, _elementsCpu);

        _rubEnergy *= MathF.Exp(-dt * 4.5f);
        _bench.ComputeAudioTelemetry(out float dispSpread, out float focalBright, out _);
        _audio.Synth.UpdateOptics(dispSpread * _dispersionScale, focalBright * _radiance, _rubEnergy);
        _audio.Synth.NotifyFrameRendered();

        int w = Math.Max(1, ctx.Width);
        int h = Math.Max(1, ctx.Height);
        _lastW = w;
        _lastH = h;
        float aspect = w / (float)h;
        Vector2 worldHalf = new Vector2(OpticalBench.BenchHalfHeight * aspect, OpticalBench.BenchHalfHeight);

        float temporalAlpha = _resetHistory
            ? 1.0f
            : Math.Clamp(0.045f + 0.82f * _bench.MotionFactor, 0.045f, 0.90f);
        _resetHistory = false;

        float glassVis = _glassOutlineIndex switch {
            1 => 0.0f,
            2 => 2.1f,
            _ => 1.0f,
        };

        _frameCounter++;
        CausticParams cbData = new() {
            WorldHalfExtent = worldHalf,
            Resolution = new Vector2(w, h),
            BeamOrigin = _bench.BeamOrigin,
            BeamAngle = _bench.BeamAngle,
            BeamHalfWidth = _bench.BeamHalfWidth,
            BeamSpread = _bench.BeamSpreadAngle,
            LightMode = (uint)_bench.EffectiveLightMode,
            ElementCount = (uint)_bench.ElementCount,
            RayCount = RayCount,
            FrameIndex = _frameCounter,
            Radiance = _radiance,
            TemporalBlend = temporalAlpha,
            Exposure = 1.05f,
            BloomStrength = 0.22f,
            GlassVisibility = glassVis,
            Pad = Vector2.Zero,
        };
        UploadConstantBuffer(in cbData);
        UploadElementsBuffer(_elementsCpu.AsSpan(0, _bench.ElementCount));

        ID3D11Buffer* cbPtr = _cb.Handle;
        _context.CSSetConstantBuffers(0, 1, &cbPtr);
        _context.VSSetConstantBuffers(0, 1, &cbPtr);
        _context.PSSetConstantBuffers(0, 1, &cbPtr);

        // 1. Trace 24,576 spectral rays x 6 bounces on GPU
        ID3D11ShaderResourceView* nullSrv = null;
        _context.VSSetShaderResources(3, 1, &nullSrv);

        ID3D11ShaderResourceView* elemSrv = _elemSrv.Handle;
        ID3D11UnorderedAccessView* rayUav = _raySegUav.Handle;
        uint initCount = 0;
        _context.CSSetShader(_traceCs.Handle, (ID3D11ClassInstance**)null, 0);
        _context.CSSetShaderResources(2, 1, &elemSrv);
        _context.CSSetUnorderedAccessViews(0, 1, &rayUav, &initCount);
        _context.Dispatch((RayCount + ThreadGroupSize - 1) / ThreadGroupSize, 1, 1);

        ID3D11UnorderedAccessView* nullUav = null;
        _context.CSSetUnorderedAccessViews(0, 1, &nullUav, &initCount);

        // 2. Rasterize spectral photon beams additively into _instantRtv
        float* black = stackalloc float[4] { 0f, 0f, 0f, 0f };
        _context.ClearRenderTargetView(_instantRtv.Handle, black);

        ID3D11RenderTargetView* instRtv = _instantRtv.Handle;
        _context.OMSetRenderTargets(1, &instRtv, (ID3D11DepthStencilView*)null);

        Viewport vp = new(0, 0, w, h, 0f, 1f);
        _context.RSSetViewports(1, in vp);
        _context.RSSetState(_rasterNoCull.Handle);

        float* blendFactor = stackalloc float[4] { 1f, 1f, 1f, 1f };
        _context.OMSetBlendState(_additiveBlend.Handle, blendFactor, 0xffffffff);
        _context.IASetPrimitiveTopology(D3DPrimitiveTopology.D3DPrimitiveTopologyTrianglelist);

        ID3D11ShaderResourceView* raySrv = _raySegSrv.Handle;
        _context.VSSetShaderResources(3, 1, &raySrv);
        _context.VSSetShader(_beamVs.Handle, (ID3D11ClassInstance**)null, 0);
        _context.PSSetShader(_beamPs.Handle, (ID3D11ClassInstance**)null, 0);
        _context.Draw(RayCount * MaxBounces * 6u, 0);
        _context.VSSetShaderResources(3, 1, &nullSrv);

        // 3. Temporal spectral integration: blend _instantSrv + prevAccum -> nextAccum
        _context.OMSetBlendState((ID3D11BlendState*)null, blendFactor, 0xffffffff);
        ID3D11SamplerState* samp = _linearClamp.Handle;
        _context.PSSetSamplers(0, 1, &samp);
        _context.VSSetShader(_fullscreenVs.Handle, (ID3D11ClassInstance**)null, 0);

        ComPtr<ID3D11ShaderResourceView> prevAccumSrv = _accumParity == 0 ? _accumSrv0 : _accumSrv1;
        ComPtr<ID3D11RenderTargetView> nextAccumRtv = _accumParity == 0 ? _accumRtv1 : _accumRtv0;
        _accumParity ^= 1;

        ID3D11RenderTargetView* accumRtvPtr = nextAccumRtv.Handle;
        _context.OMSetRenderTargets(1, &accumRtvPtr, (ID3D11DepthStencilView*)null);

        ID3D11ShaderResourceView** accumInputs = stackalloc ID3D11ShaderResourceView*[2] {
            _instantSrv.Handle,
            prevAccumSrv.Handle,
        };
        _context.PSSetShaderResources(0, 2, accumInputs);
        _context.PSSetShader(_temporalPs.Handle, (ID3D11ClassInstance**)null, 0);
        _context.Draw(3, 0);

        ID3D11ShaderResourceView** nullPair = stackalloc ID3D11ShaderResourceView*[2] {
            null,
            null,
        };
        _context.PSSetShaderResources(0, 2, nullPair);

        // 4. Copy accumulated light + composite crisp crystal silhouettes into _sceneHdrRtv
        _context.CopyResource((ID3D11Resource*)_sceneHdrTex.Handle, (ID3D11Resource*)(_accumParity == 1 ? _accumTex1.Handle : _accumTex0.Handle));
        if (glassVis > 0.001f) {
            ID3D11RenderTargetView* hdrRtv = _sceneHdrRtv.Handle;
            _context.OMSetRenderTargets(1, &hdrRtv, (ID3D11DepthStencilView*)null);
            _context.OMSetBlendState(_additiveBlend.Handle, blendFactor, 0xffffffff);
            _context.PSSetShaderResources(2, 1, &elemSrv);
            _context.PSSetShader(_glassOverlayPs.Handle, (ID3D11ClassInstance**)null, 0);
            _context.Draw(3, 0);
            _context.PSSetShaderResources(2, 1, &nullSrv);
            _context.OMSetBlendState((ID3D11BlendState*)null, blendFactor, 0xffffffff);
        }

        // 5. Separable HDR bloom + chroma-preserving filmic tonemap onto Backbuffer
        Viewport bloomVp = new(0, 0, _bloomW, _bloomH, 0f, 1f);
        _context.RSSetViewports(1, in bloomVp);

        ID3D11RenderTargetView* bRtvA = _bloomRtvA.Handle;
        _context.OMSetRenderTargets(1, &bRtvA, (ID3D11DepthStencilView*)null);
        ID3D11ShaderResourceView* hdrSrv = _sceneHdrSrv.Handle;
        _context.PSSetShaderResources(0, 1, &hdrSrv);
        _context.PSSetShader(_brightPs.Handle, (ID3D11ClassInstance**)null, 0);
        _context.Draw(3, 0);

        for (int pass = 0; pass < 2; pass++) {
            _context.PSSetShaderResources(0, 1, &nullSrv);
            ID3D11RenderTargetView* bRtvB = _bloomRtvB.Handle;
            _context.OMSetRenderTargets(1, &bRtvB, (ID3D11DepthStencilView*)null);
            ID3D11ShaderResourceView* bSrvA = _bloomSrvA.Handle;
            _context.PSSetShaderResources(0, 1, &bSrvA);
            _context.PSSetShader(_blurHPs.Handle, (ID3D11ClassInstance**)null, 0);
            _context.Draw(3, 0);

            _context.PSSetShaderResources(0, 1, &nullSrv);
            _context.OMSetRenderTargets(1, &bRtvA, (ID3D11DepthStencilView*)null);
            ID3D11ShaderResourceView* bSrvB = _bloomSrvB.Handle;
            _context.PSSetShaderResources(0, 1, &bSrvB);
            _context.PSSetShader(_blurVPs.Handle, (ID3D11ClassInstance**)null, 0);
            _context.Draw(3, 0);
        }

        _context.PSSetShaderResources(0, 1, &nullSrv);
        ID3D11RenderTargetView* backRtv = ctx.BackbufferRtv.Handle;
        _context.OMSetRenderTargets(1, &backRtv, (ID3D11DepthStencilView*)null);
        _context.RSSetViewports(1, in vp);

        ID3D11ShaderResourceView** tmInputs = stackalloc ID3D11ShaderResourceView*[2] {
            _sceneHdrSrv.Handle,
            _bloomSrvA.Handle,
        };
        _context.PSSetShaderResources(0, 2, tmInputs);
        _context.PSSetShader(_tonemapPs.Handle, (ID3D11ClassInstance**)null, 0);
        _context.Draw(3, 0);
        _context.PSSetShaderResources(0, 2, nullPair);
    }

    private void UploadConstantBuffer(in CausticParams data) {
        MappedSubresource mapped = default;
        SilkMarshal.ThrowHResult(_context.Map((ID3D11Resource*)_cb.Handle, 0, Map.WriteDiscard, 0, ref mapped));
        *(CausticParams*)mapped.PData = data;
        _context.Unmap((ID3D11Resource*)_cb.Handle, 0);
    }

    private void UploadElementsBuffer(ReadOnlySpan<OpticElementGpu> elems) {
        if (elems.IsEmpty) {
            return;
        }
        MappedSubresource mapped = default;
        SilkMarshal.ThrowHResult(_context.Map((ID3D11Resource*)_elemBuf.Handle, 0, Map.WriteDiscard, 0, ref mapped));
        elems.CopyTo(new Span<OpticElementGpu>(mapped.PData, elems.Length));
        _context.Unmap((ID3D11Resource*)_elemBuf.Handle, 0);
    }

    private Vector2 ScreenToWorld(float x, float y, int width, int height) {
        int w = Math.Max(1, width);
        int h = Math.Max(1, height);
        float aspect = w / (float)h;
        float ndcX = (x / w) * 2f - 1f;
        float ndcY = 1f - (y / h) * 2f;
        return new Vector2(ndcX * OpticalBench.BenchHalfHeight * aspect, ndcY * OpticalBench.BenchHalfHeight);
    }

    public void PointerDown(float x, float y, int width, int height) {
        _lastW = width;
        _lastH = height;
        Vector2 wp = ScreenToWorld(x, y, width, height);
        float glint = _bench.OnPointerDown(wp);
        if (glint > 0f) {
            float pan = Math.Clamp(wp.X / 7.5f, -0.75f, 0.75f);
            _audio.Synth.TriggerGlassGlint((int)(MathF.Abs(wp.X * 2f) + 1f), pan, glint);
            _rubEnergy = MathF.Max(_rubEnergy, 0.6f);
        }
    }

    public void PointerDrag(float x, float y, int width, int height) {
        Vector2 wp = ScreenToWorld(x, y, width, height);
        float delta = _bench.OnPointerDrag(wp);
        _rubEnergy = Math.Clamp(_rubEnergy + delta * 3.5f, 0f, 1.2f);
    }

    public void PointerUp() {
        _bench.OnPointerUp();
    }

    private void DisposeSizedResources() {
        _instantSrv.Dispose();
        _instantSrv = default;
        _instantRtv.Dispose();
        _instantRtv = default;
        _instantTex.Dispose();
        _instantTex = default;

        _accumSrv0.Dispose();
        _accumSrv0 = default;
        _accumRtv0.Dispose();
        _accumRtv0 = default;
        _accumTex0.Dispose();
        _accumTex0 = default;

        _accumSrv1.Dispose();
        _accumSrv1 = default;
        _accumRtv1.Dispose();
        _accumRtv1 = default;
        _accumTex1.Dispose();
        _accumTex1 = default;

        _sceneHdrSrv.Dispose();
        _sceneHdrSrv = default;
        _sceneHdrRtv.Dispose();
        _sceneHdrRtv = default;
        _sceneHdrTex.Dispose();
        _sceneHdrTex = default;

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

        _raySegSrv.Dispose();
        _raySegUav.Dispose();
        _raySegBuf.Dispose();
        _elemSrv.Dispose();
        _elemBuf.Dispose();
        _cb.Dispose();

        _linearClamp.Dispose();
        _rasterNoCull.Dispose();
        _additiveBlend.Dispose();

        _tonemapPs.Dispose();
        _blurVPs.Dispose();
        _blurHPs.Dispose();
        _brightPs.Dispose();
        _glassOverlayPs.Dispose();
        _temporalPs.Dispose();
        _fullscreenVs.Dispose();
        _beamPs.Dispose();
        _beamVs.Dispose();
        _traceCs.Dispose();
    }
}
