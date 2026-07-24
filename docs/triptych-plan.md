# Kallista — Next Triptych

*A planning document written while the curator is away. Three new exhibits, chosen to
open new mathematical territory (synchronization, hyperbolic geometry, self-organized
criticality) while rhyming with the existing gallery. They form a deliberate meditative
arc.*

## The arc

> **Chorus** (listen / come into phase) → **Circle Limit** (see / contemplate the infinite) → **Mandala** (settle / accept dissolution)

Three verbs — *entrain, behold, release*. Each exhibit draws on a different pillar
(music, art history, contemplative practice) grounded in a different branch of
mathematics (nonlinear dynamics, non-Euclidean geometry, discrete probability /
statistical mechanics). Each reuses proven gallery tech but introduces mathematics
found nowhere else in the collection.

Existing pieces (avoid duplicating): FlowField, GpuFlowField, GpuFlowWorlds (vector-field
transport); GpuLenia (continuous CA); GpuPenrose (Euclidean aperiodic tiling);
GpuPhysarum, GpuPhysarumWorlds (agent transport networks); GpuTiling (periodic tiling).

---

## Exhibit I — "Chorus" (Kuramoto synchronization field)

**Essence:** a sky of oscillators, each with its own natural pitch, discovering a shared
rhythm. Incoherence condenses into rolling waves of synchrony; spiral cores and *chimera
states* (coexisting order and chaos) drift and breathe.

**Pillars:** music (entrainment, a chorus finding its key; overtone drones) · meditation
(coherence, breath, cardiac/neural synchrony) · nonlinear dynamics.

**Mathematics.** A 2-D field of phase oscillators theta(x,t) in [0, 2pi). The classic
Kuramoto model with a coupling kernel K:

    d(theta_i)/dt = omega_i + sum_j K(|i-j|) * sin(theta_j - theta_i)

- `omega_i` — intrinsic frequency, drawn from a distribution g(omega) (Lorentzian/Gaussian).
- Local coupling -> travelling phase waves & spiral defects. **Nonlocal** coupling
  (a ring/annular kernel, exactly the shape Lenia already convolves with) -> **chimera
  states**: a region locks while its neighbours remain incoherent. This is the headline
  phenomenon (Kuramoto & Battogtokh 2002; Abrams & Strogatz 2004).
- Order parameter (local coherence) r*e^{i psi} = <e^{i theta}> over the kernel; `r`
  in [0,1] measures how synchronized a neighbourhood is -> drives brightness/desaturation.

**Literature:** Y. Kuramoto, *Chemical Oscillations, Waves, and Turbulence* (1984);
S. Strogatz, *Sync* (2003) and "From Kuramoto to Crawford" (Physica D, 2000); Abrams &
Strogatz, "Chimera states for coupled oscillators" (PRL 2004); Winfree, *The Geometry of
Biological Time*. Panaggio & Abrams review (2015) for chimera taxonomy.

**GPU approach (reuses Lenia tech almost wholesale):**
- Field = single-channel phase texture (R16F or R32F), ping-pong, toroidal wrap sampler.
- A second static texture holds `omega_i` (seeded from noise -> chosen distribution).
- Step shader: convolve `e^{i theta}` (two accumulators for cos & sin) with the coupling
  kernel to get the local mean field r,psi; integrate `theta += dt*(omega + K*r*sin(psi-theta))`.
  This is the Ott–Antonsen-friendly mean-field form and is cheaper than the pairwise sum.
- Colorize: hue = theta (a true color wheel; phase is periodic so hue must wrap — HSV),
  value/saturation = local coherence r. Reuse the existing bright-pass + bloom + tonemap.
- Reuse the ring-kernel convolution loop and the cbuffer scaffold from GpuLenia.

**Control surface (Options / Sliders):**
- Options: *Coupling* {Local, Ring, Wide} (kernel shape) · *Spread* preset for g(omega)
  {Choir, Unison, Discord} · *Color* {Phase wheel, Ember, Aurora, Ink}.
- Sliders: Coupling strength K, Frequency spread (width of g), Kernel radius, Step dt,
  Speed, Exposure.
- Pointer: stamp a phase "tuning fork" — set a disc of cells to a common phase and watch
  synchrony radiate.

**Risks / how the capture harness helps:** chimera states live in a narrow parameter
band (need nonlocal kernel + intermediate K + right spread). Use `--capture` sweeps over
K and spread; score each frame by the *variance of local coherence r* (chimeras = high
spatial variance of r: some regions r~1, others r~0). Automate a small sweep and eyeball
the montage.

---

## Exhibit II — "Circle Limit" (hyperbolic tiling of the Poincaré disk)

**Essence:** an infinite regular tiling {p, q} of the hyperbolic plane, drawn in the
Poincaré disk, drifting endlessly inward under a slow hyperbolic isometry — a bottomless
zoom that never repeats and never ends.

**Pillars:** abstract art history (M. C. Escher's *Circle Limit* I–IV; his 1954
correspondence with the geometer H. S. M. Coxeter) · geometry (hyperbolic tessellation,
triangle groups) · meditation (the infinite regress toward the boundary at infinity).

**Mathematics.** The Poincaré disk model of the hyperbolic plane H^2. A regular {p, q}
tiling (p-gons, q around each vertex) exists precisely when

    1/p + 1/q < 1/2      (hyperbolic regime; = is Euclidean, > is spherical)

Rendering per-pixel by **folding into the fundamental triangle** of the (2, p, q) reflection
(Coxeter) group: reflect the sample point across the three mirror geodesics repeatedly
until it lands in the fundamental domain; the number/parity of reflections and the
barycentric position give tile identity and interior coordinates -> color + edge.
Geodesics in the disk are circular arcs meeting the unit circle at right angles;
reflections are circle inversions. Endless drift = compose a hyperbolic translation
(a Möbius map z -> (z + a)/(1 + conj(a) z), |a|<1) that slides the tiling toward the
boundary; because H^2 is homogeneous the motion is seamless and infinite.

**Literature:** H. S. M. Coxeter, "Crystal symmetry and its generalizations" & the
Circle-Limit analyses; Coxeter, *Introduction to Geometry*; Douglas Dunham's papers on
computer-generated hyperbolic art ("Creating Repeating Hyperbolic Patterns"); Thurston,
*Three-Dimensional Geometry and Topology*; Needham, *Visual Complex Analysis* (Möbius maps,
inversive geometry). Escher/Coxeter story: Coxeter, "The Non-Euclidean Symmetry of Escher's
Picture *Circle Limit III*" (Leonardo, 1979).

**GPU approach (new: a pure pixel-shader, no simulation state):**
- Single fullscreen pixel shader; no ping-pong. State is just time -> the drift Möbius map.
- Precompute the three mirror geodesics of the (2,p,q) fundamental triangle (two are
  diameters through the origin at angle pi/p; one is the circle orthogonal to the unit
  circle at hyperbolic distance set by q). Fold via iterated inversion (a bounded loop,
  ~30–60 reflections — analogous to the reflection-fold trick in kaleidoscopic fractals).
- Color by (reflection parity, tile ring index = hyperbolic distance from origin,
  in-tile coords). Anti-alias edges by hyperbolic distance to nearest mirror (fwidth).
- Vignette + gentle bloom on the boundary circle where tiles crowd to infinity.

**Control surface:**
- Options: *Tiling* {5,4} {7,3} {8,3} {6,4} {4,5} (a menu of {p,q}) · *Motif* {Solid,
  Lattice, Petals, Escher-fish silhouette} · *Color* {Coxeter, Lagoon, Woodcut, Nacre}.
- Sliders: Drift speed, Drift direction, Zoom (hyperbolic radius offset), Edge thickness,
  Exposure.
- Pointer: grab and drag the plane (a hyperbolic translation toward the cursor) — you can
  "swim" through H^2.

**Risks / capture:** reflection-fold convergence near the boundary (points at large
hyperbolic radius need many reflections). Cap the loop and fade to the ideal boundary.
Use `--capture` to verify each {p,q} preset tessellates cleanly (no seams, correct vertex
valence) at several drift phases. Pairs beautifully with Penrose: two "impossible"
tilings — aperiodic-Euclidean vs regular-hyperbolic.

---

## Exhibit III — "Mandala" (Abelian sandpile / self-organized criticality)

**Essence:** grains fall one place, a single point, and topple outward in cascading
avalanches; from pure counting emerges a vast fourfold fractal mandala. Then — in the
Tibetan manner — it is swept away and begun again.

**Pillars:** mathematics (self-organized criticality; the abelian sandpile group) ·
meditation (the Tibetan sand mandala: made grain by grain over days, then deliberately
dissolved — impermanence, non-attachment).

**Mathematics.** Grid of integer heights z(x,y). A site with z >= 4 *topples*: z -= 4 and
each of the 4 neighbours += 1 (grains leave the boundary). Stabilizing a large pile of N
grains at the origin yields a striking self-similar fractal with quadrant and diagonal
structure. Key facts:
- **Abelian property (Dhar 1990):** the final stable configuration is independent of the
  order of topplings — so *all* unstable sites can topple in parallel. Perfect for GPU.
- The recurrent configurations form a group (the *sandpile group*); its identity element
  is itself a famous, intricate image.
- Scaling limit: the large-N sandpile converges to a fractal described by an Apollonian /
  PDE structure (Pegden & Smart, "Convergence of the Abelian sandpile", Duke 2013;
  Levine, Pegden, Smart on the fractal patterns).
- Origin of the field: Bak, Tang, Wiesenfeld, "Self-organized criticality" (PRL 1987) —
  avalanche sizes follow a power law (1/f noise, criticality without tuning).

**Literature:** Bak–Tang–Wiesenfeld (1987); Deepak Dhar, "Self-organized critical state of
sandpile automaton models" (PRL 1990) & the abelian structure; Levine & Propp, "What is a
sandpile?" (Notices AMS, 2010) — the best gentle entry; Pegden & Smart (2013) for the
fractal limit; Bak, *How Nature Works* (1996).

**GPU approach (new: integer, deterministic, massively-parallel CA):**
- Field = integer heights (R32_UINT texture, ping-pong). Genuinely different from Lenia's
  continuous float field.
- Step shader (parallel topple): new_z = z - 4*(z>=4) + [sum over 4 neighbours of
  (neighbour>=4)]. Abelian property guarantees this parallel update reaches the same stable
  state. Iterate many steps per frame (hundreds) until the *global unstable count* -> 0.
- Two modes: (a) **Rain** — add a grain at the centre every K frames and keep stabilizing
  (true SOC; watch power-law avalanches ripple), colouring by *avalanche activity* so
  cascades glow; (b) **Reveal** — drop a large N at once, stabilize, and slowly colour the
  final mandala by height {0,1,2,3} with a chosen palette; then the "sweep": a dissolve
  back to emptiness on a long breathing cycle.
- Height 0..3 maps to four palette stops; edges between height domains are the mandala's
  filigree. Add a soft glow (bloom) only on active topplings in Rain mode.

**Control surface:**
- Options: *Mode* {Rain, Reveal} · *Lattice* {Square (von Neumann), Diagonal (8-nbr
  variant), Hex-ish} · *Color* {Sand, Lapis, Copperplate, Ash} · *Sweep* {Off, Breathe}.
- Sliders: Drop rate (Rain) / Total N (Reveal), Topple steps per frame, Reveal speed,
  Sweep period, Exposure.
- Pointer: pour grains under the cursor (add height) — build your own mandala seed.

**Risks / capture:** convergence cost (a big pile needs many thousands of topple
sub-steps); budget steps-per-frame and show the growth as it stabilizes (that IS the art).
Integer texture readback for the harness: sum the "still unstable" count to know when it
settled. `--capture` at increasing N to confirm the fractal sharpens and the fourfold
symmetry is exact.

---

## Cross-cutting engineering notes

- All three follow the established exhibit pattern: `IGpuSketch (+ IConfigurableSketch,
  IPointerSketch)`, `GpuContext.Compile`, WinExe csproj (`net10.0-windows`, unsafe,
  PerMonitorV2), add to `Kallista.slnx`, reuse `GpuSketchForm`.
- **cbuffer 16-byte alignment** is the known landmine — every new params struct must pad
  float4/float2 onto register boundaries (see repo memory).
- Reuse the **`--capture` headless harness** (built for Lenia) as the validation loop for
  every tuning decision; generalize it if convenient (a `--capture <preset>` per exhibit).
- Chorus reuses Lenia's ring-kernel convolution + bloom stack almost verbatim -> build it
  first (lowest risk, highest tech reuse). Circle Limit is a self-contained pixel shader
  (no sim state) -> second. Mandala needs an integer/UINT ping-pong path -> third, most
  novel plumbing.

## Suggested build order

1. **Chorus** — closest to existing tech; validates the phase-field + coherence readout.
2. **Circle Limit** — new math, but stateless; fastest to a beautiful result once the
   fold is right.
3. **Mandala** — most novel GPU plumbing (integer CA), and the emotional close of the arc.

*Curator's call welcome on all of it — but this is the direction I'd love to take the room.*
