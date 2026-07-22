using Kallista.Canvas;

namespace Kallista.Gpu;

/// <summary>
/// A fully GPU-resident generative artwork. The simulation state and the rendered
/// image both live in GPU memory; the host only drives the frame clock and presents.
/// </summary>
public interface IGpuSketch : IDisposable
{
    /// <summary>Human-readable title shown in the window caption.</summary>
    string Title { get; }

    /// <summary>Create GPU buffers, textures and shaders. Called once when the device is ready.</summary>
    void Initialize(GpuContext ctx);

    /// <summary>Rebuild size-dependent resources (e.g. accumulation textures) after a resize.</summary>
    void Resize(GpuContext ctx);

    /// <summary>Advance the simulation (compute) and render one frame into the backbuffer.</summary>
    void Render(GpuContext ctx, FrameInfo frame);
}
