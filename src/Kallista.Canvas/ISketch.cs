using SkiaSharp;

namespace Kallista.Canvas;

/// <summary>
/// A generative artwork. Implement this to add a new exhibit to the gallery.
/// The host drives the lifecycle: <see cref="Initialize"/> once, then
/// <see cref="Render"/> every frame, and <see cref="Resize"/> whenever the
/// surface dimensions change.
/// </summary>
public interface ISketch
{
    /// <summary>Human-readable title shown in the window caption.</summary>
    string Title { get; }

    /// <summary>Called once before the first frame, with the initial surface size.</summary>
    void Initialize(FrameInfo frame);

    /// <summary>Called when the drawing surface is resized.</summary>
    void Resize(FrameInfo frame);

    /// <summary>Draw a single frame onto the Skia canvas.</summary>
    void Render(SKCanvas canvas, FrameInfo frame);
}
