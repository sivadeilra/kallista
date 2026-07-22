namespace Kallista.Canvas;

/// <summary>
/// A named, selectable choice list that a sketch exposes for live tweaking
/// (e.g. a color-mapping mode). The host renders one dropdown per option.
/// </summary>
public sealed class SketchOption
{
    public required string Name { get; init; }
    public required IReadOnlyList<string> Choices { get; init; }
    public int DefaultIndex { get; init; }

    /// <summary>Invoked with the newly-selected index whenever the choice changes.</summary>
    public required Action<int> OnSelected { get; init; }
}

/// <summary>
/// A named, continuous numeric control that a sketch exposes for live tweaking.
/// The host renders one slider per entry.
/// </summary>
public sealed class SketchSlider
{
    public required string Name { get; init; }
    public required double Min { get; init; }
    public required double Max { get; init; }
    public required double Default { get; init; }

    /// <summary>Invoked with the new value whenever the slider moves.</summary>
    public required Action<double> OnChanged { get; init; }

    /// <summary>Number of discrete steps the slider snaps to across [Min, Max].</summary>
    public int Steps { get; init; } = 200;

    /// <summary>Numeric format for the value shown next to the slider.</summary>
    public string Format { get; init; } = "0.###";
}

/// <summary>
/// Implemented by sketches that expose runtime-selectable options. A hosting
/// window can discover these and build UI (dropdowns and sliders) automatically.
/// </summary>
public interface IConfigurableSketch
{
    IReadOnlyList<SketchOption> Options { get; }

    /// <summary>Continuous numeric controls. Empty by default.</summary>
    IReadOnlyList<SketchSlider> Sliders => Array.Empty<SketchSlider>();
}
