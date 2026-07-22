namespace Kallista.Canvas;

/// <summary>
/// Immutable snapshot of the state passed to a sketch for a single frame.
/// </summary>
/// <param name="Width">Surface width in pixels.</param>
/// <param name="Height">Surface height in pixels.</param>
/// <param name="TotalSeconds">Seconds elapsed since the sketch started running.</param>
/// <param name="DeltaSeconds">Seconds elapsed since the previous frame.</param>
/// <param name="FrameCount">Number of frames rendered so far (0 on the first frame).</param>
public readonly record struct FrameInfo(
    int Width,
    int Height,
    double TotalSeconds,
    double DeltaSeconds,
    long FrameCount)
{
    /// <summary>Aspect ratio (width / height). Returns 1 when height is zero.</summary>
    public float Aspect => Height == 0 ? 1f : (float)Width / Height;
}
