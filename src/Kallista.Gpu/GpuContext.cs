using System.Text;
using Silk.NET.Core.Native;
using Silk.NET.Direct3D.Compilers;
using Silk.NET.Direct3D11;

namespace Kallista.Gpu;

/// <summary>
/// Holds the live Direct3D 11 device, immediate context, shader compiler and the
/// current backbuffer render target. Handed to every <see cref="IGpuSketch"/> so it
/// can create its own GPU-resident buffers, textures and shaders and draw into the
/// swapchain. Exhibits own their resources; this type just carries the shared device.
/// </summary>
public sealed unsafe class GpuContext
{
    private const uint OptimizationLevel3 = 1 << 15; // D3DCOMPILE_OPTIMIZATION_LEVEL3

    public required D3D11 D3D { get; init; }
    public required D3DCompiler Compiler { get; init; }

    public ComPtr<ID3D11Device> Device;
    public ComPtr<ID3D11DeviceContext> Context;

    /// <summary>The swapchain backbuffer render target. Exhibits present their final image here.</summary>
    public ComPtr<ID3D11RenderTargetView> BackbufferRtv;

    public int Width { get; internal set; }
    public int Height { get; internal set; }

    /// <summary>Compile an HLSL source string to shader bytecode, throwing with the compiler log on error.</summary>
    public byte[] Compile(string hlsl, string entryPoint, string target, string name = "kallista")
    {
        byte[] src = Encoding.ASCII.GetBytes(hlsl);
        byte[] entry = Encoding.ASCII.GetBytes(entryPoint + "\0");
        byte[] profile = Encoding.ASCII.GetBytes(target + "\0");
        byte[] srcName = Encoding.ASCII.GetBytes(name + "\0");

        ComPtr<ID3D10Blob> code = default;
        ComPtr<ID3D10Blob> errors = default;

        int hr;
        fixed (byte* pSrc = src)
        fixed (byte* pEntry = entry)
        fixed (byte* pProfile = profile)
        fixed (byte* pName = srcName)
        {
            hr = Compiler.Compile(
                pSrc, (nuint)src.Length, pName,
                null, null,
                pEntry, pProfile,
                OptimizationLevel3, 0,
                code.GetAddressOf(), errors.GetAddressOf());
        }

        if (HResult.IndicatesFailure(hr))
        {
            string message = "HLSL compilation failed.";
            if (errors.Handle is not null)
            {
                message = Encoding.ASCII.GetString(
                    (byte*)errors.GetBufferPointer(), (int)errors.GetBufferSize());
                errors.Dispose();
            }
            throw new InvalidOperationException($"[{name}:{entryPoint}] {message}");
        }

        errors.Dispose();
        var bytecode = new ReadOnlySpan<byte>(code.GetBufferPointer(), (int)code.GetBufferSize()).ToArray();
        code.Dispose();
        return bytecode;
    }
}
