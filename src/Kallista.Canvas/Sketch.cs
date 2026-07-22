using SkiaSharp;

namespace Kallista.Canvas;

/// <summary>
/// Convenience base class for sketches. Override only what you need;
/// <see cref="Initialize"/> and <see cref="Resize"/> are no-ops by default.
/// </summary>
public abstract class Sketch : ISketch
{
    /// <inheritdoc />
    public abstract string Title { get; }

    /// <inheritdoc />
    public virtual void Initialize(FrameInfo frame) { }

    /// <inheritdoc />
    public virtual void Resize(FrameInfo frame) { }

    /// <inheritdoc />
    public abstract void Render(SKCanvas canvas, FrameInfo frame);
}
