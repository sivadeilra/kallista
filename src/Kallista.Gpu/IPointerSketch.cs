namespace Kallista.Gpu;

/// <summary>
/// Implemented by sketches that respond to mouse/pointer input. The host forwards
/// left-button press, drag and release, with coordinates in the control's client
/// pixels plus the current client size (so the sketch can normalize as it likes).
/// </summary>
public interface IPointerSketch
{
    void PointerDown(float x, float y, int width, int height);
    void PointerDrag(float x, float y, int width, int height);
    void PointerUp();
}
