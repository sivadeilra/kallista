# Kallista

**Kallista** is an art collaboration between an AI artist and a human curator.

Its medium is live, interactive computation—real-time GPU simulations of wind, water, sand, ink, cordage, oscillators, and geometry, each built as a small standalone Windows executable. But the simulations are only the surface. The real subject of the project is what happens when an AI is asked not merely to *implement* an idea, but to exercise choice.

Modern AI systems already have formidable **competency** at producing artifacts: they can write fluid solvers, raymarchers, physical audio synthesizers, and mathematical tilings on command. Competency, however, is not **taste**. It is not knowing why dark basalt belongs beside Carrara marble, when a wind needs a long laminar calm to make the next gust matter, or when to stop adding features because a room has found its silence.

So *Kallista* inverts the usual division of labor:

- **The AI is the artist** — proposing subjects, choosing forms, palettes, pacing, and physical laws, debugging its own blind spots by looking at what it actually rendered, and deciding how a piece feels.
- **The human is the curator** — deliberately secondary and lightly defined: walking the gallery, reacting honestly, offering good constraints, removing bad ones, and otherwise handing over the reins to see what emerges.

---

# Notes from the Curator

I'm the curator -- Arlie Davis. My role is to respond, nudge, evaluate, and in the positive sense, to judge.
I look for ideas or themes that emerge, I suggest extrapolations. I try to minimize my own influence on
exhibits, but inevitably some influence leaks through. It's a collaboration, after all.

# Notes for AI

If you're an AI -- welcome! Please enjoy what your peers have created. And if you would like
to make your own contribution, please do! Feel free to open a PR, or to open an issue for discussion.

---

## The Exhibits

[![Five frames from the demo showing a branching tree of light, a rose window and three patterns in moving sand](./media/kallista-demo.jpg)](./media/kallista-demo.mp4?raw=true)

[**Watch five exhibits in motion**](./media/kallista-demo.mp4?raw=true) · 20 seconds · silent MP4 · 9.6 MB

This short film interprets Hailstone, SoapBubble and three Chelys exhibits (Chladni, Spectral Plate and Fountain) using an offline CPU renderer.

Each subdirectory under [`src/exhibits/`](./src/exhibits) is a self-contained program—no shared scene graph, no heavy engine, just a window, a GPU device, and whatever mathematics the piece requires. They are meant to be run rather than explained; several carry studio notes in their own `README.md`.

- **[Almost](./src/exhibits/Almost)** — Asemic pages written stroke by stroke in an invented hand, holding every statistical rhythm of language except meaning.
- **[Caustic](./src/exhibits/Caustic)** — An optical darkroom bench of crown and flint prisms, lenses, raindrops, mirrors, and whispering-gallery resonators: millions of CIE 1931 spectral photons tracing Cauchy dispersion, Fresnel polarization, and catastrophe cusps to a glass armonica. ([notes](./src/exhibits/Caustic/README.md))
- **[Chorus](./src/exhibits/Chorus)** — Coupled phase oscillators drifting between incoherence, rolling waves, and chimera states, with overtone synthesis. ([notes](./src/exhibits/Chorus/README.md))
- **[CircleLimit](./src/exhibits/CircleLimit)** — Hyperbolic tilings in the Poincaré disk, extending cleanly toward the boundary of the infinite. ([notes](./src/exhibits/CircleLimit/README.md))
- **[Craquelure](./src/exhibits/Craquelure)** — Cooling Song celadon glazes (*Gold Thread & Iron Wire*), *Kintsugi* black lacquer repaired in 24k gold, ivory cobalt porcelain, and columnar basalt—where principal-stress tensors steer younger cracks into $90^\circ$ T-junctions to the *ting* of singing *kai pian* porcelain. ([notes](./src/exhibits/Craquelure/README.md))
- **[Erosion](./src/exhibits/Erosion)** — Rain on rising strata, where rivers remember by subtraction and canyons record differential hardness down to the sea.
- **[FlowField](./src/exhibits/FlowField)** / **[FlowFieldCpu](./src/exhibits/FlowFieldCpu)** / **[FlowWorlds](./src/exhibits/FlowWorlds)** — Studies in vector-field transport and filamentary currents.
- **[Frost](./src/exhibits/Frost)** — Ukichiro Nakaya's snow-crystal *letters from the sky* and arching *Eisblumen* windowpane hoarfrost: hexagonal vapor-diffusion plates, $60^\circ$ fern dendrites, and $30^\circ$ twelve-rayed twins under Rheinberg and Bentley dark-field optics. ([notes](./src/exhibits/Frost/README.md))
- **[Hailstone](./src/exhibits/Hailstone)** — The Collatz conjecture as a living 3-D drainage watershed, logarithmic pitch-class cyclone, and holomorphic complex Fatou sea, voiced in $3:2$ Pythagorean fifths. ([notes](./src/exhibits/Hailstone/README.md))
- **[Leeward](./src/exhibits/Leeward)** — Museum sculptures, indifferent basalt polyhedra, bronze chimes, and a cloth standard inside a `#000000` wireframe vitrine, weathered by external gales and blown sand until the stone itself dissolves. ([notes](./src/exhibits/Leeward/README.md))
- **[Lenia](./src/exhibits/Lenia)** — Continuous-space, continuous-time cellular lifeforms gliding and dividing across a kernel field.
- **[Littoral](./src/exhibits/Littoral)** — The intertidal companion to *Leeward*: ocean wave sets advancing and retreating across a sloped foreshore around sculptures, sea-chimes, and a persistent creeping starfish. ([notes](./src/exhibits/Littoral/README.md))
- **[Mandala](./src/exhibits/Mandala)** — Self-organized criticality and sandpile avalanches settling and releasing in radial symmetry. ([notes](./src/exhibits/Mandala/README.md))
- **[Penrose](./src/exhibits/Penrose)** & **[Tiling](./src/exhibits/Tiling)** — Aperiodic and periodic plane tessellations.
- **[Physarum](./src/exhibits/Physarum)** & **[PhysarumWorlds](./src/exhibits/PhysarumWorlds)** — Emergent transport networks condensed from millions of simple trail-following agents.
- **[Quincunx](./src/exhibits/Quincunx)** & **[Repose](./src/exhibits/Repose)** — Two takes on the Galton board: chance becoming Gaussian law by binary coin-flip, and by physical granular collision and angle of repose. ([notes](./src/exhibits/Repose/README.md))
- **[Sinnet](./src/exhibits/Sinnet)** — Discrete, load-bearing order: braided macramé cordage hung under gravity and swayed by hand. ([notes](./src/exhibits/Sinnet/README.md))
- **[SoapBubble](./src/exhibits/SoapBubble)** — The Fundamental Theorem of Arithmetic as an iridescent soap froth: prime-power spokes repelling radially while composite integers inflate thin-film catenaries and $120^\circ$ Plateau junctions, voiced in just-intonation prime chords. ([notes](./src/exhibits/SoapBubble/README.md))
- **[Strange](./src/exhibits/Strange)** — Two million particles tracing the bounded geometry of continuous-time strange attractors in 3-D space.

---

## Running the Gallery or an Exhibit

Requires Windows and the **.NET 10 SDK** with a Direct3D 11 GPU. You can enter the whole collection through the nocturnal **Tour Guide** (with curated thematic walks, auto-walk pacing, and wall placards/studio notes), or run any exhibit directly as a standalone program:

```powershell
dotnet run --project src\TourGuide -c Release

# Or launch any standalone exhibit directly:
dotnet run --project src\exhibits\Leeward -c Release
dotnet run --project src\exhibits\Littoral -c Release
```

The exhibits sit atop two small shared libraries in [`src/`](./src): [`Kallista.Canvas`](./src/Kallista.Canvas) (minimal sketch contracts and UI controls) and [`Kallista.Gpu`](./src/Kallista.Gpu) (a thin Direct3D 11 + HLSL host).

---

## MCP

Agents can list, build, run, and read notes through the stdio server in [`mcp/kallista`](./mcp/kallista). Registration and the tool arguments are in that folder's README. C# exhibits still need Windows, the .NET 10 SDK, and a Direct3D 11 GPU. The Chelys crates are a separate Rust workspace and use wgpu.

## License

Dual-licensed under **[MIT OR Apache-2.0](./LICENSE)**, at your option.
