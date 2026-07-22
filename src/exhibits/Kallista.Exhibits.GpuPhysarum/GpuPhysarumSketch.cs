using System.Numerics;
using Kallista.Canvas;
using Kallista.Gpu;
using Silk.NET.Core.Native;
using Silk.NET.Direct3D11;
using Silk.NET.DXGI;

namespace Kallista.Exhibits.GpuPhysarum;

/// <summary>
/// Physarum: a slime-mold transport network that builds itself. Millions of
/// agents each follow one rule — sniff the chemoattractant trail just ahead
/// (left/centre/right), steer toward the strongest, step forward, and deposit a
/// little trail of their own. The trail texture is diffused and decayed every
/// frame; out of that feedback loop, living networks emerge, reinforce, and
/// prune. No external field tells them anything — the structure is entirely
/// self-organized. Rendered through the gallery's HDR bloom/tonemap.
/// </summary>
public sealed unsafe class GpuPhysarumSketch : IGpuSketch, IConfigurableSketch
{
    private const int MaxAgents = 4_000_000;
    private const int ThreadGroupSize = 256;
    private const float Deg = MathF.PI / 180f;

    private static readonly string[] ColorModeNames = { "Amber", "Ice", "Spectrum", "Viridian" };

    public string Title => "Kallista · Physarum";

    // Live-tunable parameters (sliders).
    private int _activeCount = 1_500_000;
    private float _sensorAngle = 22.5f * Deg;
    private float _sensorDist = 9f;
    private float _turnAngle = 30f * Deg;
    private float _step = 1.0f;
    private float _decay = 4.0f;
    private float _deposit = 1.0f;
    private float _exposure = 1.0f;
    private int _colorMode;

    private readonly Random _rng = new();

    private ComPtr<ID3D11Device> _device;
    private ComPtr<ID3D11DeviceContext> _context;

    private ComPtr<ID3D11ComputeShader> _agentCs;
    private ComPtr<ID3D11VertexShader> _fullscreenVs;
    private ComPtr<ID3D11VertexShader> _splatVs;
    private ComPtr<ID3D11PixelShader> _diffusePs;
    private ComPtr<ID3D11PixelShader> _splatPs;
    private ComPtr<ID3D11PixelShader> _colorizePs;
    private ComPtr<ID3D11PixelShader> _brightPs;
    private ComPtr<ID3D11PixelShader> _blurHPs;
    private ComPtr<ID3D11PixelShader> _blurVPs;
    private ComPtr<ID3D11PixelShader> _tonemapPs;

    private ComPtr<ID3D11Buffer> _agentBuffer;
    private ComPtr<ID3D11UnorderedAccessView> _agentUav;
    private ComPtr<ID3D11ShaderResourceView> _agentSrv;
    private ComPtr<ID3D11Buffer> _cb;

    private ComPtr<ID3D11BlendState> _additiveBlend;
    private ComPtr<ID3D11SamplerState> _sampler;

    // Trail (single-channel chemoattractant), ping-pong.
    private ComPtr<ID3D11Texture2D> _trailTexA;
    private ComPtr<ID3D11RenderTargetView> _trailRtvA;
    private ComPtr<ID3D11ShaderResourceView> _trailSrvA;
    private ComPtr<ID3D11Texture2D> _trailTexB;
    private ComPtr<ID3D11RenderTargetView> _trailRtvB;
    private ComPtr<ID3D11ShaderResourceView> _trailSrvB;
    private bool _readIsA = true;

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
    private bool _clearTrails = true;

    public IReadOnlyList<SketchOption> Options => new[]
    {
        new SketchOption
        {
            Name = "Color",
            Choices = ColorModeNames,
            DefaultIndex = 0,
            OnSelected = i => _colorMode = i,
        },
    };

    public IReadOnlyList<SketchSlider> Sliders => new[]
    {
        new SketchSlider { Name = "Agents", Min = 50_000, Max = MaxAgents, Default = 1_500_000, Steps = 200, Format = "#,0", OnChanged = v => _activeCount = (int)v },
        new SketchSlider { Name = "Sensor\u00b0", Min = 1, Max = 60, Default = 22.5, Format = "0.0", OnChanged = v => _sensorAngle = (float)v * Deg },
        new SketchSlider { Name = "Dist", Min = 1, Max = 30, Default = 9, Format = "0.0", OnChanged = v => _sensorDist = (float)v },
        new SketchSlider { Name = "Turn\u00b0", Min = 1, Max = 90, Default = 30, Format = "0.0", OnChanged = v => _turnAngle = (float)v * Deg },
        new SketchSlider { Name = "Speed", Min = 0.2, Max = 4, Default = 1.0, Format = "0.00", OnChanged = v => _step = (float)v },
        new SketchSlider { Name = "Decay", Min = 0.5, Max = 15, Default = 4.0, Format = "0.0", OnChanged = v => _decay = (float)v },
        new SketchSlider { Name = "Deposit", Min = 0.1, Max = 3, Default = 1.0, Format = "0.00", OnChanged = v => _deposit = (float)v },
        new SketchSlider { Name = "Exposure", Min = 0.2, Max = 3, Default = 1.0, Format = "0.00", OnChanged = v => _exposure = (float)v },
    };

    private struct SimParams
    {
        public Vector2 Res;
        public float Time;
        public float Dt;
        public uint AgentCount;
        public float SensorAngle;
        public float SensorDist;
        public float TurnAngle;
        public float StepSize;
        public float DecayRate;
        public float DepositAmount;
        public float Exposure;
        public float BloomStrength;
        public float BloomThreshold;
        public uint ColorMode;
        public float TrailGain;
    }

    private struct Agent
    {
        public Vector2 Pos;
        public float Heading;
        public float Pad;
    }

    public void Initialize(GpuContext ctx)
    {
        _device = ctx.Device;
        _context = ctx.Context;

        CompileShaders(ctx);
        CreateAgentBuffer(ctx);
        CreateConstantBuffer();
        CreateStates();
        CreateSizedResources(ctx);
    }

    private void CompileShaders(GpuContext ctx)
    {
        byte[] cs = ctx.Compile(ShaderSource, "AgentCS", "cs_5_0");
        byte[] fsVs = ctx.Compile(ShaderSource, "FullscreenVS", "vs_5_0");
        byte[] splatVs = ctx.Compile(ShaderSource, "SplatVS", "vs_5_0");
        byte[] diffusePs = ctx.Compile(ShaderSource, "DiffusePS", "ps_5_0");
        byte[] splatPs = ctx.Compile(ShaderSource, "SplatPS", "ps_5_0");
        byte[] colorizePs = ctx.Compile(ShaderSource, "ColorizePS", "ps_5_0");
        byte[] brightPs = ctx.Compile(ShaderSource, "BrightPS", "ps_5_0");
        byte[] blurHPs = ctx.Compile(ShaderSource, "BlurHPS", "ps_5_0");
        byte[] blurVPs = ctx.Compile(ShaderSource, "BlurVPS", "ps_5_0");
        byte[] tmPs = ctx.Compile(ShaderSource, "TonemapPS", "ps_5_0");

        fixed (byte* p = cs)
            SilkMarshal.ThrowHResult(_device.CreateComputeShader(p, (nuint)cs.Length, (ID3D11ClassLinkage*)null, _agentCs.GetAddressOf()));
        fixed (byte* p = fsVs)
            SilkMarshal.ThrowHResult(_device.CreateVertexShader(p, (nuint)fsVs.Length, (ID3D11ClassLinkage*)null, _fullscreenVs.GetAddressOf()));
        fixed (byte* p = splatVs)
            SilkMarshal.ThrowHResult(_device.CreateVertexShader(p, (nuint)splatVs.Length, (ID3D11ClassLinkage*)null, _splatVs.GetAddressOf()));
        fixed (byte* p = diffusePs)
            SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)diffusePs.Length, (ID3D11ClassLinkage*)null, _diffusePs.GetAddressOf()));
        fixed (byte* p = splatPs)
            SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)splatPs.Length, (ID3D11ClassLinkage*)null, _splatPs.GetAddressOf()));
        fixed (byte* p = colorizePs)
            SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)colorizePs.Length, (ID3D11ClassLinkage*)null, _colorizePs.GetAddressOf()));
        fixed (byte* p = brightPs)
            SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)brightPs.Length, (ID3D11ClassLinkage*)null, _brightPs.GetAddressOf()));
        fixed (byte* p = blurHPs)
            SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)blurHPs.Length, (ID3D11ClassLinkage*)null, _blurHPs.GetAddressOf()));
        fixed (byte* p = blurVPs)
            SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)blurVPs.Length, (ID3D11ClassLinkage*)null, _blurVPs.GetAddressOf()));
        fixed (byte* p = tmPs)
            SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)tmPs.Length, (ID3D11ClassLinkage*)null, _tonemapPs.GetAddressOf()));
    }

    private void CreateAgentBuffer(GpuContext ctx)
    {
        _agentSrv.Dispose(); _agentSrv = default;
        _agentUav.Dispose(); _agentUav = default;
        _agentBuffer.Dispose(); _agentBuffer = default;

        int w = Math.Max(1, ctx.Width);
        int h = Math.Max(1, ctx.Height);
        var agents = new Agent[MaxAgents];
        for (int i = 0; i < MaxAgents; i++)
        {
            agents[i] = new Agent
            {
                Pos = new Vector2((float)(_rng.NextDouble() * w), (float)(_rng.NextDouble() * h)),
                Heading = (float)(_rng.NextDouble() * Math.Tau),
                Pad = 0,
            };
        }

        var desc = new BufferDesc
        {
            ByteWidth = (uint)(MaxAgents * sizeof(Agent)),
            Usage = Usage.Default,
            BindFlags = (uint)(BindFlag.ShaderResource | BindFlag.UnorderedAccess),
            MiscFlags = (uint)ResourceMiscFlag.BufferStructured,
            StructureByteStride = (uint)sizeof(Agent),
        };
        fixed (Agent* pData = agents)
        {
            var init = new SubresourceData { PSysMem = pData };
            SilkMarshal.ThrowHResult(_device.CreateBuffer(&desc, &init, _agentBuffer.GetAddressOf()));
        }

        var uav = new UnorderedAccessViewDesc { Format = Format.FormatUnknown, ViewDimension = UavDimension.Buffer };
        uav.Anonymous.Buffer = new BufferUav { FirstElement = 0, NumElements = MaxAgents, Flags = 0 };
        SilkMarshal.ThrowHResult(_device.CreateUnorderedAccessView((ID3D11Resource*)_agentBuffer.Handle, &uav, _agentUav.GetAddressOf()));

        var srv = new ShaderResourceViewDesc { Format = Format.FormatUnknown, ViewDimension = D3DSrvDimension.D3D11SrvDimensionBuffer };
        srv.Anonymous.Buffer = new BufferSrv { FirstElement = 0, NumElements = MaxAgents };
        SilkMarshal.ThrowHResult(_device.CreateShaderResourceView((ID3D11Resource*)_agentBuffer.Handle, &srv, _agentSrv.GetAddressOf()));
    }

    private void CreateConstantBuffer()
    {
        var desc = new BufferDesc
        {
            ByteWidth = (uint)sizeof(SimParams),
            Usage = Usage.Dynamic,
            BindFlags = (uint)BindFlag.ConstantBuffer,
            CPUAccessFlags = (uint)CpuAccessFlag.Write,
        };
        SilkMarshal.ThrowHResult(_device.CreateBuffer(&desc, (SubresourceData*)null, _cb.GetAddressOf()));
    }

    private void CreateStates()
    {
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

        var samp = new SamplerDesc
        {
            Filter = Filter.MinMagMipLinear,
            AddressU = TextureAddressMode.Wrap,
            AddressV = TextureAddressMode.Wrap,
            AddressW = TextureAddressMode.Wrap,
            ComparisonFunc = ComparisonFunc.Never,
            MaxLOD = float.MaxValue,
        };
        SilkMarshal.ThrowHResult(_device.CreateSamplerState(&samp, _sampler.GetAddressOf()));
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
        _trailSrvA.Dispose(); _trailRtvA.Dispose(); _trailTexA.Dispose();
        _trailSrvA = default; _trailRtvA = default; _trailTexA = default;
        _trailSrvB.Dispose(); _trailRtvB.Dispose(); _trailTexB.Dispose();
        _trailSrvB = default; _trailRtvB = default; _trailTexB = default;
        _screenSrv.Dispose(); _screenRtv.Dispose(); _screenTex.Dispose();
        _screenSrv = default; _screenRtv = default; _screenTex = default;
        _bloomSrvA.Dispose(); _bloomRtvA.Dispose(); _bloomTexA.Dispose();
        _bloomSrvA = default; _bloomRtvA = default; _bloomTexA = default;
        _bloomSrvB.Dispose(); _bloomRtvB.Dispose(); _bloomTexB.Dispose();
        _bloomSrvB = default; _bloomRtvB = default; _bloomTexB = default;

        _trailTexA = CreateTarget(ctx.Width, ctx.Height, Format.FormatR16Float, out _trailRtvA, out _trailSrvA);
        _trailTexB = CreateTarget(ctx.Width, ctx.Height, Format.FormatR16Float, out _trailRtvB, out _trailSrvB);
        _readIsA = true;
        _clearTrails = true;

        _screenTex = CreateTarget(ctx.Width, ctx.Height, Format.FormatR16G16B16A16Float, out _screenRtv, out _screenSrv);

        _bloomWidth = Math.Max(1, (ctx.Width + 1) / 2);
        _bloomHeight = Math.Max(1, (ctx.Height + 1) / 2);
        _bloomTexA = CreateTarget(_bloomWidth, _bloomHeight, Format.FormatR16G16B16A16Float, out _bloomRtvA, out _bloomSrvA);
        _bloomTexB = CreateTarget(_bloomWidth, _bloomHeight, Format.FormatR16G16B16A16Float, out _bloomRtvB, out _bloomSrvB);
    }

    public void Render(GpuContext ctx, FrameInfo frame)
    {
        if (_clearTrails)
        {
            float* black = stackalloc float[4] { 0, 0, 0, 0 };
            _context.ClearRenderTargetView(_trailRtvA, black);
            _context.ClearRenderTargetView(_trailRtvB, black);
            _clearTrails = false;
        }

        UpdateConstants(ctx, frame);

        ID3D11Buffer* cb = _cb.Handle;
        _context.CSSetConstantBuffers(0, 1, &cb);
        _context.VSSetConstantBuffers(0, 1, &cb);
        _context.PSSetConstantBuffers(0, 1, &cb);

        ID3D11ShaderResourceView* trailRead = _readIsA ? _trailSrvA.Handle : _trailSrvB.Handle;
        ID3D11RenderTargetView* trailWriteRtv = _readIsA ? _trailRtvB.Handle : _trailRtvA.Handle;
        ID3D11ShaderResourceView* trailWriteSrv = _readIsA ? _trailSrvB.Handle : _trailSrvA.Handle;

        StepAgents(trailRead);

        SetViewport(ctx.Width, ctx.Height);
        DiffuseDecay(trailWriteRtv, trailRead);
        Deposit(trailWriteRtv);

        Colorize(trailWriteSrv);
        Bloom();
        SetViewport(ctx.Width, ctx.Height);
        Composite(ctx);

        _readIsA = !_readIsA;
    }

    private void UpdateConstants(GpuContext ctx, FrameInfo frame)
    {
        var sp = new SimParams
        {
            Res = new Vector2(ctx.Width, ctx.Height),
            Time = (float)frame.TotalSeconds,
            Dt = (float)Math.Clamp(frame.DeltaSeconds, 0, 1.0 / 20),
            AgentCount = (uint)_activeCount,
            SensorAngle = _sensorAngle,
            SensorDist = _sensorDist,
            TurnAngle = _turnAngle,
            StepSize = _step,
            DecayRate = _decay,
            DepositAmount = _deposit,
            Exposure = _exposure,
            BloomStrength = 0.9f,
            BloomThreshold = 0.5f,
            ColorMode = (uint)_colorMode,
            TrailGain = 0.12f,
        };
        MappedSubresource mapped = default;
        SilkMarshal.ThrowHResult(_context.Map((ID3D11Resource*)_cb.Handle, 0, Map.WriteDiscard, 0, ref mapped));
        *(SimParams*)mapped.PData = sp;
        _context.Unmap((ID3D11Resource*)_cb.Handle, 0);
    }

    private void SetViewport(int w, int h)
    {
        var vp = new Viewport(0, 0, w, h, 0, 1);
        _context.RSSetViewports(1, &vp);
    }

    private void StepAgents(ID3D11ShaderResourceView* trailRead)
    {
        ID3D11UnorderedAccessView* uav = _agentUav.Handle;
        ID3D11SamplerState* samp = _sampler.Handle;
        _context.CSSetShader(_agentCs, (ID3D11ClassInstance**)null, 0);
        _context.CSSetShaderResources(0, 1, &trailRead);
        _context.CSSetSamplers(0, 1, &samp);
        _context.CSSetUnorderedAccessViews(0, 1, &uav, (uint*)null);
        _context.Dispatch((uint)((_activeCount + ThreadGroupSize - 1) / ThreadGroupSize), 1, 1);

        ID3D11UnorderedAccessView* nullUav = null;
        ID3D11ShaderResourceView* nullSrv = null;
        _context.CSSetUnorderedAccessViews(0, 1, &nullUav, (uint*)null);
        _context.CSSetShaderResources(0, 1, &nullSrv);
        _context.CSSetShader((ID3D11ComputeShader*)null, (ID3D11ClassInstance**)null, 0);
    }

    private void DiffuseDecay(ID3D11RenderTargetView* target, ID3D11ShaderResourceView* source)
    {
        _context.OMSetBlendState((ID3D11BlendState*)null, (float*)null, 0xffffffff);
        _context.IASetInputLayout((ID3D11InputLayout*)null);
        _context.IASetPrimitiveTopology(D3DPrimitiveTopology.D3DPrimitiveTopologyTrianglelist);
        _context.VSSetShader(_fullscreenVs, (ID3D11ClassInstance**)null, 0);
        ID3D11SamplerState* samp = _sampler.Handle;
        _context.PSSetSamplers(0, 1, &samp);
        FullscreenPass(_diffusePs, target, source);
    }

    private void Deposit(ID3D11RenderTargetView* target)
    {
        _context.OMSetRenderTargets(1, &target, (ID3D11DepthStencilView*)null);
        _context.OMSetBlendState(_additiveBlend, (float*)null, 0xffffffff);
        _context.IASetPrimitiveTopology(D3DPrimitiveTopology.D3DPrimitiveTopologyPointlist);
        _context.VSSetShader(_splatVs, (ID3D11ClassInstance**)null, 0);
        _context.PSSetShader(_splatPs, (ID3D11ClassInstance**)null, 0);

        ID3D11ShaderResourceView* srv = _agentSrv.Handle;
        _context.VSSetShaderResources(0, 1, &srv);
        _context.Draw((uint)_activeCount, 0);

        ID3D11ShaderResourceView* nullSrv = null;
        _context.VSSetShaderResources(0, 1, &nullSrv);
    }

    private void Colorize(ID3D11ShaderResourceView* trailSource)
    {
        _context.OMSetBlendState((ID3D11BlendState*)null, (float*)null, 0xffffffff);
        _context.IASetPrimitiveTopology(D3DPrimitiveTopology.D3DPrimitiveTopologyTrianglelist);
        _context.VSSetShader(_fullscreenVs, (ID3D11ClassInstance**)null, 0);
        ID3D11SamplerState* samp = _sampler.Handle;
        _context.PSSetSamplers(0, 1, &samp);
        FullscreenPass(_colorizePs, _screenRtv.Handle, trailSource);
    }

    private void Bloom()
    {
        SetViewport(_bloomWidth, _bloomHeight);
        _context.IASetPrimitiveTopology(D3DPrimitiveTopology.D3DPrimitiveTopologyTrianglelist);
        _context.OMSetBlendState((ID3D11BlendState*)null, (float*)null, 0xffffffff);
        _context.VSSetShader(_fullscreenVs, (ID3D11ClassInstance**)null, 0);
        ID3D11SamplerState* samp = _sampler.Handle;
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
        _context.OMSetBlendState((ID3D11BlendState*)null, (float*)null, 0xffffffff);
        _context.IASetPrimitiveTopology(D3DPrimitiveTopology.D3DPrimitiveTopologyTrianglelist);
        _context.VSSetShader(_fullscreenVs, (ID3D11ClassInstance**)null, 0);
        _context.PSSetShader(_tonemapPs, (ID3D11ClassInstance**)null, 0);

        ID3D11ShaderResourceView* screen = _screenSrv.Handle;
        ID3D11ShaderResourceView* bloom = _bloomSrvA.Handle;
        ID3D11SamplerState* samp = _sampler.Handle;
        _context.PSSetShaderResources(0, 1, &screen);
        _context.PSSetShaderResources(1, 1, &bloom);
        _context.PSSetSamplers(0, 1, &samp);
        _context.Draw(3, 0);

        ID3D11ShaderResourceView* nullSrv = null;
        _context.PSSetShaderResources(0, 1, &nullSrv);
        _context.PSSetShaderResources(1, 1, &nullSrv);
    }

    public void Dispose()
    {
        _bloomSrvB.Dispose(); _bloomRtvB.Dispose(); _bloomTexB.Dispose();
        _bloomSrvA.Dispose(); _bloomRtvA.Dispose(); _bloomTexA.Dispose();
        _screenSrv.Dispose(); _screenRtv.Dispose(); _screenTex.Dispose();
        _trailSrvB.Dispose(); _trailRtvB.Dispose(); _trailTexB.Dispose();
        _trailSrvA.Dispose(); _trailRtvA.Dispose(); _trailTexA.Dispose();
        _sampler.Dispose();
        _additiveBlend.Dispose();
        _cb.Dispose();
        _agentSrv.Dispose();
        _agentUav.Dispose();
        _agentBuffer.Dispose();
        _tonemapPs.Dispose();
        _blurVPs.Dispose();
        _blurHPs.Dispose();
        _brightPs.Dispose();
        _colorizePs.Dispose();
        _splatPs.Dispose();
        _diffusePs.Dispose();
        _splatVs.Dispose();
        _fullscreenVs.Dispose();
        _agentCs.Dispose();
    }

    private const string ShaderSource = """
        cbuffer CB : register(b0)
        {
            float2 Res;
            float Time;
            float Dt;
            uint AgentCount;
            float SensorAngle;
            float SensorDist;
            float TurnAngle;
            float StepSize;
            float DecayRate;
            float DepositAmount;
            float Exposure;
            float BloomStrength;
            float BloomThreshold;
            uint ColorMode;
            float TrailGain;
        };

        struct Agent { float2 pos; float heading; float _p; };

        RWStructuredBuffer<Agent> AgentsRW : register(u0);
        StructuredBuffer<Agent> Agents : register(t0);
        Texture2D Tex0 : register(t0);
        Texture2D Tex1 : register(t1);
        SamplerState Samp : register(s0);

        float hashU(uint n)
        {
            n = (n << 13) ^ n;
            n = n * (n * n * 15731u + 789221u) + 1376312589u;
            return (n & 0x7fffffffu) / 2147483647.0;
        }

        float senseAt(float2 pos, float heading, float offset)
        {
            float a = heading + offset;
            float2 sp = pos + float2(cos(a), sin(a)) * SensorDist;
            return Tex0.SampleLevel(Samp, sp / Res, 0).r;
        }

        [numthreads(256, 1, 1)]
        void AgentCS(uint3 tid : SV_DispatchThreadID)
        {
            uint i = tid.x;
            if (i >= AgentCount) return;

            Agent a = AgentsRW[i];
            float dtn = Dt * 60.0;   // normalize to a per-60fps step

            float f = senseAt(a.pos, a.heading, 0.0);
            float l = senseAt(a.pos, a.heading, SensorAngle);
            float r = senseAt(a.pos, a.heading, -SensorAngle);

            float turn = TurnAngle * dtn;
            float rnd = hashU(i * 2654435761u + (uint)(Time * 240.0));

            if (f > l && f > r)
            {
                // keep heading
            }
            else if (f < l && f < r)
            {
                a.heading += (rnd < 0.5 ? turn : -turn); // dead ahead is worst -> random turn
            }
            else if (l > r)
            {
                a.heading += turn;
            }
            else if (r > l)
            {
                a.heading -= turn;
            }

            a.pos += float2(cos(a.heading), sin(a.heading)) * StepSize * dtn;
            a.pos -= floor(a.pos / Res) * Res;   // wrap toroidally

            AgentsRW[i] = a;
        }

        struct FSOut { float4 pos : SV_Position; float2 uv : TEXCOORD0; };

        FSOut FullscreenVS(uint vid : SV_VertexID)
        {
            FSOut o;
            o.uv = float2((vid << 1) & 2, vid & 2);
            o.pos = float4(o.uv * float2(2, -2) + float2(-1, 1), 0, 1);
            return o;
        }

        // Diffuse (3x3 box) + exponential decay.
        float4 DiffusePS(FSOut i) : SV_Target
        {
            float2 t = 1.0 / Res;
            float sum = 0.0;
            [unroll] for (int dy = -1; dy <= 1; dy++)
                [unroll] for (int dx = -1; dx <= 1; dx++)
                    sum += Tex0.SampleLevel(Samp, i.uv + float2(dx, dy) * t, 0).r;
            float diffused = sum / 9.0;
            float decay = exp(-DecayRate * Dt);
            return float4(diffused * decay, 0, 0, 1);
        }

        // Deposit: each agent adds chemoattractant at its position.
        struct SplatOut { float4 pos : SV_Position; float amt : COLOR0; };

        SplatOut SplatVS(uint vid : SV_VertexID)
        {
            Agent a = Agents[vid];
            float2 uv = a.pos / Res;
            SplatOut o;
            o.pos = float4(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0, 0, 1);
            o.amt = DepositAmount;
            return o;
        }

        float4 SplatPS(SplatOut i) : SV_Target { return float4(i.amt, 0, 0, 1); }

        float3 hsv2rgb(float3 c)
        {
            float3 rgb = clamp(abs(fmod(c.x * 6.0 + float3(0, 4, 2), 6.0) - 3.0) - 1.0, 0.0, 1.0);
            rgb = rgb * rgb * (3.0 - 2.0 * rgb);
            return c.z * lerp(float3(1, 1, 1), rgb, c.y);
        }

        float3 palette(uint mode, float t)
        {
            if (mode == 0) // Amber
                return lerp(float3(0.02, 0.008, 0.03),
                            lerp(float3(0.9, 0.28, 0.05), float3(1.0, 0.95, 0.75), smoothstep(0.55, 1.0, t)),
                            smoothstep(0.0, 0.55, t));
            if (mode == 1) // Ice
                return lerp(float3(0.01, 0.02, 0.05),
                            lerp(float3(0.10, 0.45, 0.95), float3(0.85, 0.95, 1.0), smoothstep(0.55, 1.0, t)),
                            smoothstep(0.0, 0.55, t));
            if (mode == 2) // Spectrum
                return hsv2rgb(float3(frac(0.62 + t * 0.6), 0.8, saturate(t * 1.2)));
            // Viridian
            return lerp(float3(0.01, 0.03, 0.03),
                        lerp(float3(0.05, 0.6, 0.45), float3(0.85, 1.0, 0.7), smoothstep(0.55, 1.0, t)),
                        smoothstep(0.0, 0.55, t));
        }

        float4 ColorizePS(FSOut i) : SV_Target
        {
            float raw = Tex0.SampleLevel(Samp, i.uv, 0).r;
            float t = saturate(raw * TrailGain);
            float3 col = palette(ColorMode, t);
            return float4(col * (0.35 + 1.8 * t), 1.0);   // HDR headroom for bloom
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
            float vig = smoothstep(0.95, 0.35, length(q));
            mapped *= lerp(0.82, 1.0, vig);
            return float4(mapped, 1.0);
        }
        """;
}
