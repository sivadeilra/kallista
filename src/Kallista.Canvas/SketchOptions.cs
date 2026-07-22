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
/// Implemented by sketches that expose runtime-selectable options. A hosting
/// window can discover these and build UI (dropdowns) for them automatically.
/// </summary>
public interface IConfigurableSketch
{
    IReadOnlyList<SketchOption> Options { get; }
}
